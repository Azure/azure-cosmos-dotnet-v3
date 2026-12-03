//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query.Pipeline
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.CosmosElements;
    using Microsoft.Azure.Cosmos.Query.Core.ExecutionContext;
    using Microsoft.Azure.Cosmos.Pagination;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.Aggregate;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.GroupBy;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.Pagination;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.CrossPartition.HybridSearch;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Query.Core.QueryPlan;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class GroupByQueryPipelineStageTests
    {
        [TestMethod]
        public async Task MultiplePagesAcrossRanges()
        {
            FeedRangeEpk[] ranges =
            {
                new FeedRangeEpk(new Documents.Routing.Range<string>("", "A", true, false)),
                new FeedRangeEpk(new Documents.Routing.Range<string>("A", "B", true, false)),
                new FeedRangeEpk(new Documents.Routing.Range<string>("B", "FF", true, false)),
            };
            Dictionary<string, int> calls = ranges.ToDictionary(range => range.Range.Min, _ => 0);
            Mock<IMonadicDocumentContainer> source = new Mock<IMonadicDocumentContainer>(MockBehavior.Strict);
            source.Setup(container => container.MonadicQueryAsync(
                    It.IsAny<SqlQuerySpec>(), It.IsAny<FeedRangeState<QueryState>>(), It.IsAny<QueryExecutionOptions>(),
                    It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns<SqlQuerySpec, FeedRangeState<QueryState>, QueryExecutionOptions, ITrace, CancellationToken>(
                    (query, state, options, trace, cancellationToken) =>
                    {
                        string min = ((FeedRangeEpk)state.FeedRange).Range.Min;
                        int page = state.State == null ? 0 : int.Parse(((CosmosString)state.State.Value).Value.ToString(), System.Globalization.CultureInfo.InvariantCulture);
                        Assert.AreEqual(calls[min]++, page, "Source continuation must advance independently per range.");
                        int multiplier = Array.FindIndex(ranges, range => range.Range.Min == min) + 1;
                        CosmosElement Partial(string name, int value) => CosmosElement.Parse(
                            "{\"groupByItems\":[{\"item\":\"" + name + "\"}],\"payload\":{\"name\":\"" +
                            name + "\",\"total\":{\"item\":" + value + "}}}");
                        return Task.FromResult(TryCatch<QueryPage>.FromResult(new QueryPage(
                            documents: new[] { Partial("A", multiplier * (page + 1)), Partial("B", 10 * multiplier * (page + 1)) },
                            requestCharge: 1,
                            activityId: "group-page",
                            cosmosQueryExecutionInfo: default,
                            distributionPlanSpec: default,
                            disallowContinuationTokenMessage: default,
                            additionalHeaders: default,
                            state: page == 0 ? new QueryState(CosmosString.Create("1")) : null,
                            streaming: default)));
                    });
            QueryInfo plan = new QueryInfo
            {
                GroupByExpressions = new[] { "c.name" },
                GroupByAliases = new[] { "name", "total" },
                GroupByAliasToAggregateType = new Dictionary<string, AggregateOperator?>
                {
                    { "name", null }, { "total", AggregateOperator.Sum },
                },
                Aggregates = new[] { AggregateOperator.Sum },
                RewrittenQuery = "SELECT [{\"item\":c.name}] AS groupByItems, {\"name\":c.name,\"total\":SUM(c.value)} AS payload FROM c GROUP BY c.name",
            };
            TryCatch<IQueryPipelineStage> created = PipelineFactory.MonadicCreate(
                new DocumentContainer(source.Object), new SqlQuerySpec("SELECT c.name, SUM(c.value) AS total FROM c GROUP BY c.name"),
                ranges, partitionKey: null, plan, hybridSearchQueryInfo: null, allRanges: ranges,
                maxItemCount: 2, containerQueryProperties: new ContainerQueryProperties(), isContinuationExpected: false,
                maxConcurrency: 1, fullTextScoreScope: FullTextScoreScope.Global, requestContinuationToken: null,
                statisticsCacheFactory: HybridSearchStatisticsCacheFactory.Create(null, 0));
            created.ThrowIfFailed();
            List<CosmosObject> rows = new List<CosmosObject>();
            await using (IQueryPipelineStage pipeline = created.Result)
            {
                int pages = 0;
                while (await pipeline.MoveNextAsync(NoOpTrace.Singleton, default))
                {
                    Assert.IsTrue(++pages <= 20, "GROUP BY must eventually finish draining its source.");
                    pipeline.Current.ThrowIfFailed();
                    rows.AddRange(pipeline.Current.Result.Documents.Cast<CosmosObject>());
                }
            }

            Assert.AreEqual(2, rows.Count, "Groups must be combined across source pages and ranges.");
            Dictionary<string, long> totals = rows.ToDictionary(
                row => ((CosmosString)row["name"]).Value.ToString(),
                row => Number64.ToLong(((CosmosNumber)row["total"]).Value));
            Assert.AreEqual(18L, totals["A"]);
            Assert.AreEqual(180L, totals["B"]);
            Assert.IsTrue(calls.Values.All(count => count == 2), "All six backend pages must contribute.");
        }

        [TestMethod]
        public async Task SinglePageAsync()
        {
            IReadOnlyList<IReadOnlyList<CosmosElement>> pages = new List<List<CosmosElement>>()
            {
                new List<CosmosElement>()
                {
                    CosmosElement.Parse("{\"groupByItems\": [{\"item\" : \"John\"}], \"payload\" : {\"name\": \"John\", \"count\": {\"item\": 42}}}")
                }
            };

            List<CosmosElement> elements = await GroupByQueryPipelineStageTests.CreateAndDrainAsync(
                pages: pages,
                continuationToken: null,
                groupByAliasToAggregateType: new Dictionary<string, AggregateOperator?>() { { "name", null }, { "count", AggregateOperator.Sum } },
                orderedAliases: new List<string>() { "name", "count" },
                hasSelectValue: false);

            Assert.AreEqual(1, elements.Count);
            Assert.AreEqual(42, Number64.ToLong(((elements[0] as CosmosObject)["count"] as CosmosNumber).Value));
            Assert.AreEqual("John", ((elements[0] as CosmosObject)["name"] as CosmosString).Value.ToString());
        }

        private static async Task<List<CosmosElement>> CreateAndDrainAsync(
            IReadOnlyList<IReadOnlyList<CosmosElement>> pages,
            CosmosElement continuationToken,
            IReadOnlyDictionary<string, AggregateOperator?> groupByAliasToAggregateType,
            IReadOnlyList<string> orderedAliases,
            bool hasSelectValue)
        {
            IQueryPipelineStage source = new MockQueryPipelineStage(pages);

            TryCatch<IQueryPipelineStage> tryCreateGroupByStage = GroupByQueryPipelineStage.MonadicCreate(
                requestContinuation: continuationToken,
                monadicCreatePipelineStage: (CosmosElement continuationToken) => TryCatch<IQueryPipelineStage>.FromResult(source),
                aggregates: new AggregateOperator[] { },
                groupByAliasToAggregateType: groupByAliasToAggregateType,
                orderedAliases: orderedAliases,
                hasSelectValue: hasSelectValue,
                pageSize: int.MaxValue);
            Assert.IsTrue(tryCreateGroupByStage.Succeeded);

            IQueryPipelineStage groupByQueryPipelineStage = tryCreateGroupByStage.Result;

            List<CosmosElement> elements = new List<CosmosElement>();
            await foreach (TryCatch<QueryPage> page in new EnumerableStage(groupByQueryPipelineStage, NoOpTrace.Singleton))
            {
                page.ThrowIfFailed();

                elements.AddRange(page.Result.Documents);
            }

            return elements;
        }
    }
}