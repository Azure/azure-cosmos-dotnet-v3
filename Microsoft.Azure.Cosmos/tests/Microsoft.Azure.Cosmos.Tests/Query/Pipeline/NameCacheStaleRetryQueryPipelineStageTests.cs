//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query.Pipeline
{
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.CosmosElements;
    using Microsoft.Azure.Cosmos.Query;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.ExecutionContext;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.Pagination;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class NameCacheStaleRetryQueryPipelineStageTests
    {
        [DataTestMethod]
        [DataRow(1000, 0)]
        [DataRow(1000, 1000)]
        [DataRow(1002, 0)]
        public async Task RetriesOnceOnNameCacheStale(int firstSubstatus, int replacementSubstatus)
        {
            const string Link = "dbs/db/colls/coll";
            Mock<CosmosQueryClient> client = new Mock<CosmosQueryClient>(MockBehavior.Strict);
            client.Setup(value => value.ForceRefreshCollectionCacheAsync(Link, It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            CosmosQueryContextCore context = new CosmosQueryContextCore(
                client.Object, ResourceType.Document, OperationType.Query, typeof(object), Link,
                Guid.NewGuid(), isContinuationExpected: true, allowNonValueAggregateQuery: true, useSystemPrefix: false);
            List<ScriptedStage> created = new List<ScriptedStage>();
            IQueryPipelineStage Create()
            {
                Assert.IsTrue(created.Count < 2, "Name-cache stale may only restart the pipeline once.");
                ScriptedStage stage = new ScriptedStage(created.Count == 0 ? firstSubstatus : replacementSubstatus);
                created.Add(stage);
                return stage;
            }

            await using (IQueryPipelineStage stage = new NameCacheStaleRetryQueryPipelineStage(context, Create))
            {
                Assert.IsTrue(await stage.MoveNextAsync(NoOpTrace.Singleton, default));
                bool retry = firstSubstatus == 1000;
                bool success = retry && replacementSubstatus == 0;
                Assert.AreEqual(success, stage.Current.Succeeded);
                Assert.AreEqual(retry ? 2 : 1, created.Count);
                client.Verify(value => value.ForceRefreshCollectionCacheAsync(Link, It.IsAny<CancellationToken>()),
                    retry ? Times.Once() : Times.Never());
                if (retry)
                {
                    Assert.IsTrue(created[0].Disposed, "The failed inner stage must be disposed before replacement.");
                }

                if (success)
                {
                    Assert.AreEqual("\"replacement\"", stage.Current.Result.Documents[0].ToString());
                    Assert.IsFalse(await stage.MoveNextAsync(NoOpTrace.Singleton, default));
                }
                else
                {
                    CosmosException error = (CosmosException)stage.Current.InnerMostException;
                    Assert.AreEqual(HttpStatusCode.Gone, error.StatusCode);
                    Assert.AreEqual(retry ? replacementSubstatus : firstSubstatus, error.SubStatusCode);
                }
            }
        }

        private sealed class ScriptedStage : IQueryPipelineStage
        {
            private readonly int substatus;
            private bool moved;

            public ScriptedStage(int substatus) => this.substatus = substatus;

            public bool Disposed { get; private set; }

            public TryCatch<QueryPage> Current { get; private set; }

            public ValueTask<bool> MoveNextAsync(ITrace trace, CancellationToken cancellationToken)
            {
                if (this.moved)
                {
                    return new ValueTask<bool>(false);
                }

                this.moved = true;
                this.Current = this.substatus == 0
                    ? TryCatch<QueryPage>.FromResult(new QueryPage(
                        new[] { CosmosString.Create("replacement") }, 1, "replacement", null, null, null, null, null, false))
                    : TryCatch<QueryPage>.FromException(new CosmosException("scripted", HttpStatusCode.Gone, this.substatus, "stale", 0));
                return new ValueTask<bool>(true);
            }

            public ValueTask DisposeAsync()
            {
                this.Disposed = true;
                return default;
            }
        }
    }
}
