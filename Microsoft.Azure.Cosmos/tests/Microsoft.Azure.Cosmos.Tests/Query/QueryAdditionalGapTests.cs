//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.CosmosElements;
    using Microsoft.Azure.Cosmos.Pagination;
    using Microsoft.Azure.Cosmos.Query;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.Exceptions;
    using Microsoft.Azure.Cosmos.Query.Core.ExecutionContext;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.CrossPartition.HybridSearch;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.CrossPartition.OrderBy;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.Pagination;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Query.Core.QueryPlan;
    using Microsoft.Azure.Cosmos.Tests.Pagination;
    using Microsoft.Azure.Cosmos.Tests.Query.Pipeline;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;

    [TestClass]
    public class QueryAdditionalGapTests
    {
        [TestMethod]
        public async Task OdeSplit_FallsBackAndReturnsEveryDocumentOnce()
        {
            TestInjections injections = new TestInjections(false, false, new TestInjections.ResponseStats());
            DocumentContainer container = null;
            int requests = 0;
            List<CosmosObject> inserted = Enumerable.Range(0, 100)
                .Select(id => CosmosObject.Parse($"{{\"id\":\"{id}\",\"pk\":{id}}}")).ToList();
            container = await FullPipelineTests.CreateDocumentContainerAsync(inserted, numSplits: 0,
                failureConfigs: new FlakyDocumentContainer.FailureConfigs(false, false, async () =>
                {
                    if (requests++ == 0)
                    {
                        Assert.AreEqual(TestInjections.PipelineType.OptimisticDirectExecution, injections.Stats.PipelineType);
                        await container.SplitAsync(FeedRangeEpk.FullRange, default);
                        await container.RefreshProviderAsync(NoOpTrace.Singleton, default);
                        return new CosmosException("injected first ODE split", HttpStatusCode.Gone, 1002, "split", 0);
                    }

                    Assert.AreNotEqual(TestInjections.PipelineType.OptimisticDirectExecution, injections.Stats.PipelineType);
                    return null;
                }));
            PartitionedQueryExecutionInfo plan = new PartitionedQueryExecutionInfo
            {
                QueryInfo = new QueryInfo(),
                QueryRanges = new List<Range<string>> { new Range<string>("", "FF", true, false) },
            };
            Mock<CosmosQueryClient> client = new Mock<CosmosQueryClient>(MockBehavior.Strict);
            client.Setup(value => value.BypassQueryParsing()).Returns(false);
            client.SetupGet(value => value.HybridSearchStatisticsCacheFactory).Returns(HybridSearchStatisticsCacheFactory.Create(null, 0));
            client.Setup(value => value.GetClientDisableOptimisticDirectExecutionAsync()).ReturnsAsync(false);
            client.Setup(value => value.GetCachedContainerQueryPropertiesAsync(
                    It.IsAny<string>(), It.IsAny<Cosmos.PartitionKey?>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerQueryProperties("rid", null, null, FullPipelineTests.partitionKeyDefinition,
                    null, Cosmos.GeospatialType.Geography, false, Array.Empty<ISecondaryIndexMetadata>()));
            client.Setup(value => value.GetTargetPartitionKeyRangesAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<Range<string>>>(), It.IsAny<bool>(), It.IsAny<ITrace>()))
                .Returns(async () => (await container.GetFeedRangesAsync(NoOpTrace.Singleton, default))
                    .Select((range, index) => new PartitionKeyRange
                    {
                        Id = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        MinInclusive = range.Range.Min,
                        MaxExclusive = range.Range.Max,
                    }).ToList());
            client.Setup(value => value.TryGetPartitionedQueryExecutionInfoAsync(
                    It.IsAny<SqlQuerySpec>(), It.IsAny<ResourceType>(), It.IsAny<PartitionKeyDefinition>(),
                    It.IsAny<Cosmos.VectorEmbeddingPolicy>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                    It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                    It.IsAny<Cosmos.GeospatialType>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(TryCatch<PartitionedQueryExecutionInfo>.FromResult(plan));
            CosmosQueryExecutionContextFactory.InputParameters input = CosmosQueryExecutionContextFactory.InputParameters.Create(
                new SqlQuerySpec("SELECT * FROM c"), initialUserContinuationToken: null, initialFeedRange: null,
                maxConcurrency: 1, maxItemCount: 7, maxBufferedItemCount: 7, partitionKey: null, properties: null,
                partitionedQueryExecutionInfo: null, returnResultsInDeterministicOrder: true,
                enableOptimisticDirectExecution: true, isHybridSearchQueryPlanOptimizationDisabled: false,
                enableDistributedQueryGatewayMode: false, fullTextScoreScope: FullTextScoreScope.Global, testInjections: injections);
            CosmosQueryContextCore context = new CosmosQueryContextCore(
                client.Object, ResourceType.Document, OperationType.Query, typeof(object), "dbs/db/colls/coll",
                Guid.NewGuid(), isContinuationExpected: true, allowNonValueAggregateQuery: true, useSystemPrefix: false);
            List<string> ids = new List<string>();
            await using (IQueryPipelineStage stage = CosmosQueryExecutionContextFactory.Create(container, context, input, NoOpTrace.Singleton))
            {
                int pages = 0;
                while (await stage.MoveNextAsync(NoOpTrace.Singleton, default))
                {
                    Assert.IsTrue(++pages < 100);
                    stage.Current.ThrowIfFailed();
                    ids.AddRange(stage.Current.Result.Documents.Cast<CosmosObject>().Select(document => ((CosmosString)document["id"]).Value.ToString()));
                }
            }

            Assert.IsTrue(requests > 2);
            Assert.AreEqual(2, (await container.GetFeedRangesAsync(NoOpTrace.Singleton, default)).Count);
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 100).Select(id => id.ToString()).ToArray(), ids);
            Assert.AreEqual(100, ids.Distinct().Count());
            Assert.AreNotEqual(TestInjections.PipelineType.OptimisticDirectExecution, injections.Stats.PipelineType);
        }

        [TestMethod]
        public async Task ParallelResume_AfterTokenRangesSplit_ReturnsRemainingDocumentsExactlyOnce()
        {
            const int documentCount = 200;
            List<CosmosObject> inserted = Enumerable.Range(0, documentCount)
                .Select(id => CosmosObject.Parse($"{{\"id\":\"{id}\",\"pk\":{id}}}")).ToList();
            DocumentContainer container = await FullPipelineTests.CreateDocumentContainerAsync(inserted, numSplits: 1);

            async Task<IQueryPipelineStage> CreateAsync(CosmosElement continuation)
            {
                TryCatch<IQueryPipelineStage> created = Cosmos.Query.Core.Pipeline.CrossPartition.Parallel.ParallelCrossPartitionQueryPipelineStage.MonadicCreate(
                    documentContainer: container,
                    sqlQuerySpec: new SqlQuerySpec("SELECT * FROM c"),
                    targetRanges: await container.GetFeedRangesAsync(NoOpTrace.Singleton, default),
                    queryPaginationOptions: new QueryExecutionOptions(pageSizeHint: 7),
                    partitionKey: null,
                    containerQueryProperties: new ContainerQueryProperties(),
                    maxConcurrency: 10,
                    prefetchPolicy: PrefetchPolicy.PrefetchSinglePage,
                    continuationToken: continuation);
                Assert.IsTrue(created.Succeeded, created.Failed ? created.Exception.ToString() : null);
                return created.Result;
            }

            List<string> ids = new List<string>();
            CosmosElement continuation = null;
            int pages = 0;
            do
            {
                IQueryPipelineStage stage = await CreateAsync(continuation);
                Assert.IsTrue(await stage.MoveNextAsync(NoOpTrace.Singleton, default));
                QueryPage page = stage.Current.Result;
                ids.AddRange(page.Documents.Select(document => ((CosmosString)((CosmosObject)document)["id"]).Value.ToString()));
                continuation = page.State?.Value;

                if (continuation != null && pages < 3)
                {
                    // Every range named by the continuation (including its target) is split before resuming,
                    // so the token's EPK ranges no longer exist in the current topology.
                    foreach (FeedRangeEpk range in await container.GetFeedRangesAsync(NoOpTrace.Singleton, default))
                    {
                        await container.SplitAsync(range, default);
                    }

                    await container.RefreshProviderAsync(NoOpTrace.Singleton, default);
                }

                Assert.IsTrue(++pages < 1000);
            }
            while (continuation != null);

            Assert.IsTrue((await container.GetFeedRangesAsync(NoOpTrace.Singleton, default)).Count >= 16);
            CollectionAssert.AreEquivalent(
                Enumerable.Range(0, documentCount).Select(id => id.ToString()).ToList(),
                ids,
                "Every document must be returned exactly once across resumptions that straddle splits.");
        }

        [TestMethod]
        public async Task ParallelResume_TokenRangeNotResolvableInTopology_FailsWith400()
        {
            DocumentContainer container = await FullPipelineTests.CreateDocumentContainerAsync(
                Enumerable.Range(0, 20).Select(id => CosmosObject.Parse($"{{\"id\":\"{id}\",\"pk\":{id}}}")).ToList(),
                numSplits: 2);
            List<FeedRangeEpk> ranges = (await container.GetFeedRangesAsync(NoOpTrace.Singleton, default))
                .OrderBy(range => range.Range.Min).ToList();
            Assert.IsTrue(ranges.Count >= 3);

            // The continuation targets a range that no current query range covers.
            CosmosElement continuation = CosmosArray.Create(new List<CosmosElement>
            {
                Cosmos.Query.Core.Pipeline.CrossPartition.Parallel.ParallelContinuationToken.ToCosmosElement(
                    new Cosmos.Query.Core.Pipeline.CrossPartition.Parallel.ParallelContinuationToken("0", ranges[1].Range)),
            });

            TryCatch<IQueryPipelineStage> created = Cosmos.Query.Core.Pipeline.CrossPartition.Parallel.ParallelCrossPartitionQueryPipelineStage.MonadicCreate(
                documentContainer: container,
                sqlQuerySpec: new SqlQuerySpec("SELECT * FROM c"),
                targetRanges: new List<FeedRangeEpk> { ranges[0], ranges[2] },
                queryPaginationOptions: new QueryExecutionOptions(pageSizeHint: 7),
                partitionKey: null,
                containerQueryProperties: new ContainerQueryProperties(),
                maxConcurrency: 10,
                prefetchPolicy: PrefetchPolicy.PrefetchSinglePage,
                continuationToken: continuation);

            Assert.IsTrue(created.Failed, "An unresolvable continuation must not silently resume on other ranges.");
            Assert.IsInstanceOfType(created.InnerMostException, typeof(MalformedContinuationTokenException));
            Assert.IsTrue(ExceptionToCosmosException.TryCreateFromException(created.InnerMostException, NoOpTrace.Singleton, out CosmosException cosmosException));
            Assert.AreEqual(HttpStatusCode.BadRequest, cosmosException.StatusCode);
        }

        [TestMethod]
        public async Task OrderByTies_ResumeEveryPageWithoutSkippingOrRepeating()
        {
            string[] bounds = { "", "40", "80", "C0", "FF" };
            FeedRangeEpk[] ranges = Enumerable.Range(0, 4)
                .Select(index => new FeedRangeEpk(new Range<string>(bounds[index], bounds[index + 1], true, false))).ToArray();
            Dictionary<string, List<CosmosObject>> partitions = new Dictionary<string, List<CosmosObject>>();
            for (int partition = 0; partition < 4; partition++)
            {
                partitions[bounds[partition]] = Enumerable.Range(0, 100).Where(id => id % 4 == partition)
                    .Select(id => CosmosObject.Create(new Dictionary<string, CosmosElement>
                    {
                        { "_rid", CosmosString.Create(ResourceId.NewCollectionChildResourceId("1HNeAM-TiQY=", (ulong)(id + 1), ResourceType.Document).ToString()) },
                        { "orderByItems", CosmosArray.Parse("[{\"item\":" + (id < 50 ? 1 : 2) + "}]") },
                        { "payload", CosmosObject.Parse("{\"id\":\"" + id + "\",\"field\":" + (id < 50 ? 1 : 2) + "}") },
                    }))
                    .OrderBy(row => ((CosmosObject)row["payload"])["field"])
                    .ThenBy(row => ResourceId.Parse(((CosmosString)row["_rid"]).Value).Document)
                    .ToList();
            }

            // The stage queries ranges concurrently, so the recorder must be thread-safe.
            ConcurrentQueue<SqlQueryResumeFilter> resumeFilters = new ConcurrentQueue<SqlQueryResumeFilter>();
            Mock<IMonadicDocumentContainer> backend = new Mock<IMonadicDocumentContainer>(MockBehavior.Strict);
            backend.Setup(value => value.MonadicQueryAsync(
                    It.IsAny<SqlQuerySpec>(), It.IsAny<FeedRangeState<QueryState>>(), It.IsAny<QueryExecutionOptions>(),
                    It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns<SqlQuerySpec, FeedRangeState<QueryState>, QueryExecutionOptions, ITrace, CancellationToken>(
                    (query, state, options, trace, cancellationToken) =>
                    {
                        resumeFilters.Enqueue(query.ResumeFilter);
                        Range<string> requested = ((FeedRangeEpk)state.FeedRange).Range;
                        // Resume can coalesce adjacent ranges into one EPK span.
                        List<CosmosObject> partition = partitions
                            .Where(pair => string.CompareOrdinal(pair.Key, requested.Min) >= 0 &&
                                string.CompareOrdinal(pair.Key, requested.Max) < 0)
                            .SelectMany(pair => pair.Value)
                            .OrderBy(row => ((CosmosObject)row["payload"])["field"])
                            .ThenBy(row => ResourceId.Parse(((CosmosString)row["_rid"]).Value).Document)
                            .ToList();
                        int offset = state.State == null ? 0 : int.Parse(((CosmosString)state.State.Value).Value.ToString());
                        // The backend applies the most restrictive of its continuation and the resume filter.
                        IEnumerable<CosmosObject> eligible = partition.Skip(offset);
                        if (query.ResumeFilter != null)
                        {
                            eligible = eligible.Where(row =>
                            {
                                int compare = query.ResumeFilter.ResumeValues[0].CompareTo(
                                    ((CosmosObject)((CosmosArray)row["orderByItems"])[0])["item"]);
                                if (compare != 0)
                                {
                                    return compare < 0;
                                }

                                if (query.ResumeFilter.Rid == null)
                                {
                                    return !query.ResumeFilter.Exclude;
                                }

                                int ridCompare = ResourceId.Parse(((CosmosString)row["_rid"]).Value).Document.CompareTo(
                                    ResourceId.Parse(query.ResumeFilter.Rid).Document);
                                return query.ResumeFilter.Exclude ? ridCompare > 0 : ridCompare >= 0;
                            });
                        }

                        CosmosElement[] page = eligible.Take(7).Cast<CosmosElement>().ToArray();
                        int next = page.Length == 0 ? partition.Count : partition.IndexOf((CosmosObject)page.Last()) + 1;
                        return Task.FromResult(TryCatch<QueryPage>.FromResult(new QueryPage(page, 1, "tie-page",
                            null, null, null, null,
                            next < partition.Count ? new QueryState(CosmosString.Create(next.ToString())) : null, false)));
                    });
            List<CosmosObject> actual = new List<CosmosObject>();
            CosmosElement continuation = null;
            int resumptions = 0;
            CosmosObject lastEmittedBeforeResume = null;
            do
            {
                int filtersBeforeResume = resumeFilters.Count;
                CosmosElement resumedFrom = continuation;
                TryCatch<IQueryPipelineStage> created = OrderByCrossPartitionQueryPipelineStage.MonadicCreate(
                    documentContainer: new DocumentContainer(backend.Object),
                    sqlQuerySpec: new SqlQuerySpec("SELECT c._rid AS _rid, [{\"item\":c.field}] AS orderByItems, c AS payload FROM c WHERE {documentdb-formattableorderbyquery-filter} ORDER BY c.field"),
                    targetRanges: ranges, partitionKey: null, orderByColumns: new[] { new OrderByColumn("c.field", SortOrder.Ascending) },
                    queryPaginationOptions: new QueryExecutionOptions(pageSizeHint: 7), maxConcurrency: 4, nonStreamingOrderBy: false,
                    continuationToken: continuation, containerQueryProperties: new ContainerQueryProperties(), emitRawOrderByPayload: false);
                created.ThrowIfFailed();
                await using (IQueryPipelineStage stage = created.Result)
                {
                    int emptyPages = 0;
                    do
                    {
                        Assert.IsTrue(await stage.MoveNextAsync(NoOpTrace.Singleton, default));
                        stage.Current.ThrowIfFailed();
                        QueryPage page = stage.Current.Result;
                        Assert.IsTrue(page.Documents.Count <= 7);
                        actual.AddRange(page.Documents.Cast<CosmosObject>());
                        continuation = page.State?.Value;
                        if (page.Documents.Count != 0 || continuation == null)
                        {
                            break;
                        }

                        Assert.IsTrue(++emptyPages < 20);
                    }
                    while (true);
                }

                if (resumedFrom != null)
                {
                    // The partition that emitted the last document must resume server-side at that document's _rid,
                    // so already-emitted members of the tie group are not re-read from the backend.
                    ulong lastEmittedRid = ulong.Parse(((CosmosString)lastEmittedBeforeResume["id"]).Value.ToString()) + 1;
                    Assert.IsTrue(
                        resumeFilters.Skip(filtersBeforeResume).Any(filter => filter != null && !filter.Exclude && filter.Rid != null &&
                            ResourceId.Parse(filter.Rid).Document == lastEmittedRid),
                        $"No target-range resume filter carried the last emitted _rid for document {lastEmittedRid - 1}.");
                }

                lastEmittedBeforeResume = actual.LastOrDefault();
                Assert.IsTrue(++resumptions < 100);
            }
            while (continuation != null);

            Assert.IsTrue(resumptions > 10, $"Resumptions={resumptions}; rows={actual.Count}");
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 100).Select(id => id.ToString()).ToArray(),
                actual.Select(row => ((CosmosString)row["id"]).Value.ToString()).ToArray());
            Assert.AreEqual(100, actual.Select(row => row["id"].ToString()).Distinct().Count());
            long[] sortValues = actual.Select(row => Number64.ToLong(((CosmosNumber)row["field"]).Value)).ToArray();
            CollectionAssert.AreEqual(sortValues.OrderBy(value => value).ToArray(), sortValues);
        }

        [DataTestMethod]
        [DataRow(null, "1000")]
        [DataRow(5, "5")]
        public async Task ItemQuery_SendsWireHeadersAndResumes(int? maxItemCount, string expectedPageSize)
        {
            int queryRequests = 0;
            Mock<RequestHandler> handler = new Mock<RequestHandler>();
            handler.Setup(value => value.SendAsync(It.IsAny<RequestMessage>(), It.IsAny<CancellationToken>()))
                .Returns<RequestMessage, CancellationToken>((request, cancellationToken) =>
                {
                    if (request.OperationType == OperationType.QueryPlan)
                    {
                        PartitionedQueryExecutionInfo plan = new PartitionedQueryExecutionInfo
                        {
                            QueryInfo = new QueryInfo(),
                            QueryRanges = new List<Range<string>> { new Range<string>("", "FF", true, false) },
                        };
                        return Task.FromResult(new ResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(plan))),
                        });
                    }

                    // Release does not eagerly materialize routing headers before custom handlers.
                    DocumentServiceRequest wireRequest = request.ToDocumentServiceRequest();
                    Assert.AreEqual(OperationType.Query, request.OperationType);
                    Assert.AreEqual(bool.TrueString, request.Headers[HttpConstants.HttpHeaders.IsQuery]);
                    Assert.AreEqual(RuntimeConstants.MediaTypes.QueryJson, request.Headers.ContentType);
                    Assert.AreEqual(expectedPageSize, request.Headers[HttpConstants.HttpHeaders.PageSize]);
                    Assert.AreEqual(queryRequests == 0 ? null : "backend-page-1", request.Headers.ContinuationToken);
                    Assert.AreEqual("0", wireRequest.Headers[HttpConstants.HttpHeaders.PartitionKeyRangeId],
                        "The mocked container's targeted physical range is 0.");
                    queryRequests++;
                    ResponseMessage response = new ResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new MemoryStream(Encoding.UTF8.GetBytes(
                            "{\"Documents\":[{\"id\":\"" + queryRequests + "\"}],\"_count\":1,\"_rid\":\"rid\"}")),
                    };
                    response.Headers.ContinuationToken = queryRequests == 1 ? "backend-page-1" : null;
                    return Task.FromResult(response);
                });
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(builder => builder.AddCustomHandlers(handler.Object));
            QueryRequestOptions options = new QueryRequestOptions
            {
                MaxItemCount = maxItemCount,
                EnableOptimisticDirectExecution = false,
                MaxConcurrency = 0,
            };
            using FeedIterator iterator = client.GetContainer("TestDb", "TestContainer").GetItemQueryStreamIterator(
                "SELECT * FROM c", requestOptions: options);
            int pagesRead = 0;
            while (iterator.HasMoreResults)
            {
                Assert.IsTrue(++pagesRead <= 3);
                using ResponseMessage response = await iterator.ReadNextAsync();
                response.EnsureSuccessStatusCode();
            }

            Assert.AreEqual(2, queryRequests);
        }
    }
}
