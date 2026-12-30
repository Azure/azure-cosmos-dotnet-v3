//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query.Pipeline
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.CosmosElements;
    using Microsoft.Azure.Cosmos.Pagination;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.Pagination;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class QuerySplitRefreshTests
    {
        [TestMethod]
        public async Task SplitWithStaleChildLookup_RefreshesAndRetries()
        {
            FeedRangeEpk left = new FeedRangeEpk(new Documents.Routing.Range<string>("", "A", true, false));
            FeedRangeEpk right = new FeedRangeEpk(new Documents.Routing.Range<string>("A", "FF", true, false));
            Mock<IFeedRangeProvider> provider = new Mock<IFeedRangeProvider>(MockBehavior.Strict);
            provider.SetupSequence(value => value.GetChildRangeAsync(
                    FeedRangeEpk.FullRange, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<FeedRangeEpk> { FeedRangeEpk.FullRange })
                .ReturnsAsync(new List<FeedRangeEpk> { left, right });
            provider.Setup(value => value.RefreshProviderAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            List<FeedRangeState<QueryState>> createdRanges = new List<FeedRangeState<QueryState>>();
            PartitionRangePageAsyncEnumerator<QueryPage, QueryState> Create(FeedRangeState<QueryState> state)
            {
                createdRanges.Add(state);
                bool parent = ((FeedRangeEpk)state.FeedRange).Range.Max == "FF" &&
                    ((FeedRangeEpk)state.FeedRange).Range.Min == "";
                return new SplitEnumerator(state, parent);
            }

            CrossPartitionRangePageAsyncEnumerator<QueryPage, QueryState> enumerator =
                new CrossPartitionRangePageAsyncEnumerator<QueryPage, QueryState>(
                    provider.Object,
                    Create,
                    comparer: null,
                    maxConcurrency: 0,
                    prefetchPolicy: PrefetchPolicy.PrefetchSinglePage,
                    state: new CrossFeedRangeState<QueryState>(new[]
                    {
                        new FeedRangeState<QueryState>(FeedRangeEpk.FullRange, null),
                    }));

            List<string> ids = new List<string>();
            int pages = 0;
            while (await enumerator.MoveNextAsync(NoOpTrace.Singleton, default))
            {
                Assert.IsTrue(++pages <= 5, "A stale lookup must not loop.");
                enumerator.Current.ThrowIfFailed();
                ids.AddRange(enumerator.Current.Result.Page.Documents.Select(document => ((CosmosString)document).Value.ToString()));
            }

            provider.Verify(value => value.RefreshProviderAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);
            provider.Verify(value => value.GetChildRangeAsync(
                FeedRangeEpk.FullRange, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            CollectionAssert.AreEquivalent(new[] { "before-split", "left", "right" }, ids);
            Assert.AreEqual(3, ids.Distinct().Count());
            Assert.AreEqual(3, createdRanges.Count);
            Assert.IsTrue(createdRanges.Skip(1).All(range => range.State != null),
                "Children must inherit the continuation after the parent's first page.");
        }

        private sealed class SplitEnumerator : PartitionRangePageAsyncEnumerator<QueryPage, QueryState>
        {
            private readonly bool parent;
            private int calls;

            public SplitEnumerator(FeedRangeState<QueryState> state, bool parent)
                : base(state)
            {
                this.parent = parent;
            }

            public override ValueTask DisposeAsync() => default;

            protected override Task<TryCatch<QueryPage>> GetNextPageAsync(ITrace trace, CancellationToken cancellationToken)
            {
                if (this.parent && this.calls++ != 0)
                {
                    return Task.FromResult(TryCatch<QueryPage>.FromException(
                        new CosmosException("split", HttpStatusCode.Gone, 1002, "activity", 0)));
                }

                string id = this.parent ? "before-split" :
                    (((FeedRangeEpk)this.FeedRangeState.FeedRange).Range.Min == "" ? "left" : "right");
                return Task.FromResult(TryCatch<QueryPage>.FromResult(new QueryPage(
                    documents: new CosmosElement[] { CosmosString.Create(id) },
                    requestCharge: 1,
                    activityId: "activity",
                    cosmosQueryExecutionInfo: default,
                    distributionPlanSpec: default,
                    disallowContinuationTokenMessage: default,
                    additionalHeaders: default,
                    state: this.parent ? new QueryState(CosmosString.Create("after-first-page")) : null,
                    streaming: default)));
            }
        }
    }
}
