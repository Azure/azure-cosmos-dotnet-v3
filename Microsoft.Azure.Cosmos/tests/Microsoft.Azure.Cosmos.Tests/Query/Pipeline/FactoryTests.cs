//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query.Pipeline
{
    using System;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.CosmosElements;
    using Microsoft.Azure.Cosmos.Pagination;
    using Microsoft.Azure.Cosmos.Query;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.ExecutionContext;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.CrossPartition.HybridSearch;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.Pagination;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Query.Core.QueryPlan;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;

    [TestClass]
    public class FactoryTests
    {
        public TestContext TestContext { get; set; }

        [DataTestMethod]
        [DataRow("HighHigh")]
        [DataRow("LowLow")]
        [DataRow("Mixed")]
        [DataRow("MixedReversed")]
        [DataRow("Concat")]
        [DataRow("CaseSensitive")]
        [DataRow("FiveSixLetters")]
        public async Task OverlappingQueryPlan_NativePlanExecutesAsync(string name)
        {
            using QueryPartitionProvider provider = MultiHashQueryPlanTestHelper.CreateProvider();
            SqlQuerySpec query = MultiHashQueryPlanTestHelper.CreateQuery(name);
            PartitionedQueryExecutionInfo plan = MultiHashQueryPlanTestHelper.GetNativePlan(provider, query, this.TestContext);
            using MockDocumentClient documentClient = new MockDocumentClient();
            CosmosQueryClientCore queryClient = new CosmosQueryClientCore(
                MultiHashQueryPlanTestHelper.CreateContext(documentClient).Object, null);
            await VerifyOverlappingQueryPlanExecutionAsync(queryClient, plan, query);
        }

        internal static async Task VerifyOverlappingQueryPlanExecutionAsync(
            CosmosQueryClientCore queryClient,
            PartitionedQueryExecutionInfo queryPlan,
            SqlQuerySpec query = null,
            FullTextScoreScope scope = FullTextScoreScope.Global)
        {
            bool hybrid = queryPlan.HybridSearchQueryInfo != null;
            List<Range<string>> requestedRanges = new List<Range<string>>();
            Mock<IMonadicDocumentContainer> source = new Mock<IMonadicDocumentContainer>(MockBehavior.Strict);
            source.Setup(container => container.MonadicQueryAsync(
                It.IsAny<SqlQuerySpec>(), It.IsAny<FeedRangeState<QueryState>>(), It.IsAny<QueryExecutionOptions>(),
                It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns<SqlQuerySpec, FeedRangeState<QueryState>, QueryExecutionOptions, ITrace, CancellationToken>(
                    (sql, state, options, trace, cancellationToken) =>
                    {
                        bool statisticsQuery = hybrid && sql.QueryText == queryPlan.HybridSearchQueryInfo.GlobalStatisticsQuery;
                        if (hybrid)
                        {
                            Assert.IsTrue(statisticsQuery || sql.QueryText == "SELECT * FROM c");
                        }

                        requestedRanges.Add(((FeedRangeEpk)state.FeedRange).Range);
                        CosmosElement[] documents = hybrid && !statisticsQuery
                            ? Array.Empty<CosmosElement>()
                            : new[] { CosmosElement.Parse(hybrid
                                ? @"{""documentCount"":1,""fullTextStatistics"":[]}"
                                : @"{""id"":""routing-reached""}") };
                        return Task.FromResult(TryCatch<QueryPage>.FromResult(new QueryPage(
                            documents,
                            requestCharge: 1, activityId: "overlap-repro",
                            cosmosQueryExecutionInfo: null, distributionPlanSpec: null,
                            disallowContinuationTokenMessage: null, additionalHeaders: null,
                            state: null, streaming: false)));
                    });
            CosmosQueryExecutionContextFactory.InputParameters input = CosmosQueryExecutionContextFactory.InputParameters.Create(
                sqlQuerySpec: query ?? new SqlQuerySpec("SELECT * FROM c"),
                initialUserContinuationToken: null, initialFeedRange: null,
                maxConcurrency: 1, maxItemCount: 10, maxBufferedItemCount: 10,
                partitionKey: null, properties: null, partitionedQueryExecutionInfo: queryPlan,
                returnResultsInDeterministicOrder: true, enableOptimisticDirectExecution: false,
                isHybridSearchQueryPlanOptimizationDisabled: false, enableDistributedQueryGatewayMode: false,
                fullTextScoreScope: scope, testInjections: null);
            CosmosQueryContextCore context = new CosmosQueryContextCore(
                queryClient, ResourceType.Document, OperationType.Query, typeof(object),
                MultiHashQueryPlanTestHelper.ContainerLink, Guid.NewGuid(), isContinuationExpected: false,
                allowNonValueAggregateQuery: true, useSystemPrefix: false);

            await using IQueryPipelineStage pipeline = CosmosQueryExecutionContextFactory.Create(
                new DocumentContainer(source.Object), context, input, NoOpTrace.Singleton);
            Assert.IsTrue(await pipeline.MoveNextAsync(NoOpTrace.Singleton, CancellationToken.None));
            Assert.IsTrue(pipeline.Current.Succeeded, pipeline.Current.Failed ? pipeline.Current.Exception.ToString() : string.Empty);
            Assert.AreEqual(hybrid ? 0 : 1, pipeline.Current.Result.Documents.Count);
            Assert.AreEqual(1d, pipeline.Current.Result.RequestCharge);
            if (!hybrid)
            {
                Assert.AreEqual(@"{""id"":""routing-reached""}", pipeline.Current.Result.Documents[0].ToString());
                Assert.IsFalse(await pipeline.MoveNextAsync(NoOpTrace.Singleton, CancellationToken.None));
            }
            else
            {
                double requestCharge = pipeline.Current.Result.RequestCharge;
                while (await pipeline.MoveNextAsync(NoOpTrace.Singleton, CancellationToken.None))
                {
                    Assert.IsTrue(pipeline.Current.Succeeded, pipeline.Current.Failed ? pipeline.Current.Exception.ToString() : string.Empty);
                    Assert.AreEqual(0, pipeline.Current.Result.Documents.Count);
                    requestCharge += pipeline.Current.Result.RequestCharge;
                }

                Assert.AreEqual(2d, requestCharge);
            }

            CollectionAssert.AreEqual(
                Enumerable.Repeat(new Range<string>("", "FF", true, false), hybrid ? 2 : 1).ToArray(), requestedRanges);
        }

        [DataTestMethod]
        [DataRow("TryParse")]
        [DataRow("GatewaySerializer")]
        [DataRow("LegacyContinuation")]
        public async Task OverlappingQueryPlan_RehydratedPlanExecutesAsync(string source)
        {
            string json = JsonConvert.SerializeObject(new
            {
                queryInfo = new QueryInfo(),
                queryRanges = new[]
                {
                    Range<string>.GetPointRange("15"),
                    new Range<string>("10", "20", true, false),
                },
            });
            PartitionedQueryExecutionInfo plan = PartitionedQueryExecutionInfoTests.DeserializePlan(source, json);
            using MockDocumentClient documentClient = new MockDocumentClient();
            CosmosQueryClientCore queryClient = new CosmosQueryClientCore(
                MultiHashQueryPlanTestHelper.CreateContext(documentClient).Object, null);

            await VerifyOverlappingQueryPlanExecutionAsync(queryClient, plan);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OverlappingQueryPlan_HybridWithoutOrdinaryQueryInfoExecutesAsync(bool localScope)
        {
            HybridSearchQueryInfo hybrid = new HybridSearchQueryInfo
            {
                RequiresGlobalStatistics = true,
                GlobalStatisticsQuery = "SELECT COUNT(1) AS documentCount FROM c",
                ComponentQueryInfos = new List<QueryInfo> { new QueryInfo { RewrittenQuery = "SELECT * FROM c" } },
            };
            PartitionedQueryExecutionInfo plan = new PartitionedQueryExecutionInfo
            {
                HybridSearchQueryInfo = hybrid,
                QueryRanges = new List<Range<string>>
                {
                    new Range<string>("10", "20", true, false),
                    Range<string>.GetPointRange("15"),
                },
            };
            using MockDocumentClient documentClient = new MockDocumentClient();
            CosmosQueryClientCore queryClient = new CosmosQueryClientCore(
                MultiHashQueryPlanTestHelper.CreateContext(documentClient).Object, null);

            await VerifyOverlappingQueryPlanExecutionAsync(queryClient, plan,
                scope: localScope ? FullTextScoreScope.Local : FullTextScoreScope.Global);

            Assert.IsNull(plan.QueryInfo);
            Assert.AreSame(hybrid, plan.HybridSearchQueryInfo);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OverlappingQueryPlan_ExplicitRoutingDoesNotUsePlanRangesAsync(bool usePartitionKey)
        {
            PartitionedQueryExecutionInfo plan = new PartitionedQueryExecutionInfo
            {
                QueryRanges = new List<Range<string>>
                {
                    new Range<string>("10", "30", true, false),
                    new Range<string>("20", "40", true, false),
                },
            };
            using MockDocumentClient documentClient = new MockDocumentClient();
            CosmosQueryClientCore queryClient = new CosmosQueryClientCore(
                MultiHashQueryPlanTestHelper.CreateContext(documentClient).Object, null);
            Cosmos.PartitionKey? partitionKey = usePartitionKey ? new PartitionKeyBuilder().Add("tenant-1").Build() : null;
            ContainerQueryProperties properties = await queryClient.GetCachedContainerQueryPropertiesAsync(
                MultiHashQueryPlanTestHelper.ContainerLink, partitionKey, NoOpTrace.Singleton, CancellationToken.None);

            List<PartitionKeyRange> ranges = await CosmosQueryExecutionContextFactory.GetTargetPartitionKeyRangesAsync(
                queryClient, MultiHashQueryPlanTestHelper.ContainerLink, plan, properties,
                properties: null,
                feedRangeInternal: usePartitionKey ? null : new FeedRangeEpk(new Range<string>("10", "20", true, false)),
                trace: NoOpTrace.Singleton);

            Assert.AreEqual(1, ranges.Count);
            Assert.AreEqual("0", ranges[0].Id);
            Assert.AreEqual(2, plan.QueryRanges.Count, "Genuine partial overlaps must not be repaired.");
        }

        [TestMethod]
        public void TestCreate()
        {
            Mock<IDocumentContainer> mockDocumentContainer = new Mock<IDocumentContainer>();

            TryCatch<IQueryPipelineStage> monadicCreatePipeline = PipelineFactory.MonadicCreate(
                documentContainer: mockDocumentContainer.Object,
                sqlQuerySpec: new SqlQuerySpec("SELECT * FROM c"),
                targetRanges: new List<FeedRangeEpk>() { FeedRangeEpk.FullRange },
                partitionKey: null,
                containerQueryProperties: new Cosmos.Query.Core.QueryClient.ContainerQueryProperties(),
                allRanges: new List<FeedRangeEpk>() { FeedRangeEpk.FullRange },
                queryInfo: new QueryInfo() { },
                hybridSearchQueryInfo: null,
                maxItemCount: 10,
                isContinuationExpected: true,
                maxConcurrency: 10,
                fullTextScoreScope: FullTextScoreScope.Global,
                requestContinuationToken: default,
                statisticsCacheFactory: HybridSearchStatisticsCacheFactory.Create(null, 0));
            Assert.IsTrue(monadicCreatePipeline.Succeeded);
        }

        [TestMethod]
        public async Task ExecutionFactoryUsesFullTextScoreScopeForStatistics()
        {
            List<ScopeTestCase> testCases = new List<ScopeTestCase>
            {
                new ScopeTestCase(FullTextScoreScope.Global),
                new ScopeTestCase(FullTextScoreScope.Local),
            };

            for (int index = 0; index < testCases.Count; index++)
            {
                ScopeTestCase testCase = testCases[index];
                this.TestContext.WriteLine($"Case {index}: {testCase}");
                await VerifyStatisticsRangesAsync(testCase.Scope);
            }
        }

        private static async Task VerifyStatisticsRangesAsync(FullTextScoreScope scope)
        {
            const string statisticsQuery = "SELECT COUNT(1) AS documentCount FROM c";
            PartitionKeyDefinition partitionKeyDefinition = new PartitionKeyDefinition
            {
                Paths = new Collection<string> { "/pk" },
                Kind = PartitionKind.Hash,
            };
            List<PartitionKeyRange> allRanges = new List<PartitionKeyRange>
            {
                new PartitionKeyRange { Id = "0", MinInclusive = "", MaxExclusive = "40" },
                new PartitionKeyRange { Id = "1", MinInclusive = "40", MaxExclusive = "80" },
                new PartitionKeyRange { Id = "2", MinInclusive = "80", MaxExclusive = "FF" },
            };
            List<PartitionKeyRange> targetRanges = new List<PartitionKeyRange>
            {
                new PartitionKeyRange { Id = "0", MinInclusive = "10", MaxExclusive = "20" },
                new PartitionKeyRange { Id = "2", MinInclusive = "90", MaxExclusive = "A0" },
            };
            PartitionedQueryExecutionInfo queryPlan = new PartitionedQueryExecutionInfo
            {
                QueryRanges = targetRanges.Select(range => range.ToRange()).ToList(),
                HybridSearchQueryInfo = new HybridSearchQueryInfo
                {
                    RequiresGlobalStatistics = true,
                    GlobalStatisticsQuery = statisticsQuery,
                    ComponentQueryInfos = new List<QueryInfo>(),
                },
            };
            Mock<CosmosQueryClient> queryClient = new Mock<CosmosQueryClient>(MockBehavior.Strict);
            queryClient.SetupGet(client => client.HybridSearchStatisticsCacheFactory).Returns(HybridSearchStatisticsCacheFactory.Create(null, 0));
            queryClient.Setup(client => client.GetClientDisableOptimisticDirectExecutionAsync()).ReturnsAsync(false);
            queryClient.Setup(client => client.GetCachedContainerQueryPropertiesAsync(
                It.IsAny<string>(), It.IsAny<Cosmos.PartitionKey?>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerQueryProperties(
                    "rid", null, null, partitionKeyDefinition, null, Cosmos.GeospatialType.Geography, useLengthAwareRangeComparer: false, Array.Empty<ISecondaryIndexMetadata>()));
            queryClient.SetupSequence(client => client.GetTargetPartitionKeyRangesAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<Range<string>>>(), false, It.IsAny<ITrace>()))
                .ReturnsAsync(targetRanges)
                .ReturnsAsync(allRanges);

            List<FeedRangeEpk> requestedRanges = new List<FeedRangeEpk>();
            Mock<IMonadicDocumentContainer> source = new Mock<IMonadicDocumentContainer>(MockBehavior.Strict);
            source.Setup(container => container.MonadicQueryAsync(
                It.IsAny<SqlQuerySpec>(), It.IsAny<FeedRangeState<QueryState>>(), It.IsAny<QueryExecutionOptions>(),
                It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns<SqlQuerySpec, FeedRangeState<QueryState>, QueryExecutionOptions, ITrace, CancellationToken>(
                    (query, state, options, trace, cancellationToken) =>
                    {
                        Assert.AreEqual(statisticsQuery, query.QueryText);
                        Assert.IsInstanceOfType(state.FeedRange, typeof(FeedRangeEpk));
                        requestedRanges.Add((FeedRangeEpk)state.FeedRange);
                        return Task.FromResult(TryCatch<QueryPage>.FromResult(new QueryPage(
                            new[] { CosmosElement.Parse(@"{""documentCount"":1,""fullTextStatistics"":[]}") },
                            requestCharge: 1,
                            activityId: "statistics",
                            cosmosQueryExecutionInfo: null,
                            distributionPlanSpec: null,
                            disallowContinuationTokenMessage: null,
                            additionalHeaders: null,
                            state: null,
                            streaming: false)));
                    });

            CosmosQueryExecutionContextFactory.InputParameters input = CosmosQueryExecutionContextFactory.InputParameters.Create(
                sqlQuerySpec: new SqlQuerySpec("SELECT TOP 10 * FROM c ORDER BY RANK FullTextScore(c.text, 'term')"),
                initialUserContinuationToken: null,
                initialFeedRange: null,
                maxConcurrency: 1,
                maxItemCount: 10,
                maxBufferedItemCount: 10,
                partitionKey: null,
                properties: null,
                partitionedQueryExecutionInfo: queryPlan,
                returnResultsInDeterministicOrder: true,
                enableOptimisticDirectExecution: false,
                isHybridSearchQueryPlanOptimizationDisabled: false,
                enableDistributedQueryGatewayMode: false,
                fullTextScoreScope: scope,
                testInjections: null);
            CosmosQueryContextCore context = new CosmosQueryContextCore(
                queryClient.Object, ResourceType.Document, OperationType.Query, typeof(object),
                "dbs/db/colls/coll", Guid.NewGuid(), isContinuationExpected: false,
                allowNonValueAggregateQuery: true, useSystemPrefix: false);

            await using IQueryPipelineStage pipeline = CosmosQueryExecutionContextFactory.Create(
                new DocumentContainer(source.Object), context, input, NoOpTrace.Singleton);
            Assert.IsTrue(await pipeline.MoveNextAsync(NoOpTrace.Singleton, CancellationToken.None));
            pipeline.Current.ThrowIfFailed();

            IReadOnlyList<PartitionKeyRange> expected = scope == FullTextScoreScope.Global ? allRanges : targetRanges;
            CollectionAssert.AreEquivalent(
                expected.Select(range => range.ToRange()).ToArray(),
                requestedRanges.Select(range => range.Range).ToArray());
            Assert.AreEqual((double)expected.Count, pipeline.Current.Result.RequestCharge);
            queryClient.VerifyGet(client => client.HybridSearchStatisticsCacheFactory, Times.Once);
            queryClient.Verify(client => client.GetTargetPartitionKeyRangesAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<Range<string>>>(), false, It.IsAny<ITrace>()),
                Times.Exactly(2));
        }

        [TestMethod]
        public async Task QueryClientCarriesETagFromTheExistingMetadataRead()
        {
            List<ContainerMetadataTestCase> testCases = new List<ContainerMetadataTestCase>
            {
                new ContainerMetadataTestCase("Missing ETag", null),
                new ContainerMetadataTestCase("Present ETag", "etag"),
            };

            for (int index = 0; index < testCases.Count; index++)
            {
                ContainerMetadataTestCase testCase = testCases[index];
                this.TestContext.WriteLine($"Case {index}: {testCase}");
                await VerifyContainerMetadataAsync(testCase.ETag);
            }
        }

        private static async Task VerifyContainerMetadataAsync(string etag)
        {
            ContainerProperties properties = ContainerProperties.CreateWithResourceId("rid");
            properties.Id = "container";
            properties.PartitionKeyPath = "/pk";
            typeof(ContainerProperties).GetProperty(nameof(ContainerProperties.ETag)).SetValue(properties, etag);
            using MockDocumentClient documentClient = new MockDocumentClient();
            Mock<CosmosClientContext> context = new Mock<CosmosClientContext>(MockBehavior.Strict);
            context.SetupGet(client => client.DocumentClient).Returns(documentClient);
            context.SetupGet(client => client.ClientOptions).Returns(new CosmosClientOptions());
            context.Setup(client => client.GetCachedContainerPropertiesAsync(
                "dbs/db/colls/container", NoOpTrace.Singleton, CancellationToken.None)).ReturnsAsync(properties);

            CosmosQueryClient queryClient = new CosmosQueryClientCore(context.Object, null);
            ContainerQueryProperties first = await queryClient.GetCachedContainerQueryPropertiesAsync(
                "dbs/db/colls/container", null, NoOpTrace.Singleton, CancellationToken.None);
            Assert.AreEqual("rid", first.ResourceId);
            Assert.AreEqual(etag, first.ETag);
            Assert.AreSame(properties.PartitionKey, first.PartitionKeyDefinition);
            context.Verify(client => client.GetCachedContainerPropertiesAsync(
                "dbs/db/colls/container", NoOpTrace.Singleton, CancellationToken.None), Times.Once);

            typeof(ContainerProperties).GetProperty(nameof(ContainerProperties.ETag)).SetValue(properties, "updated-etag");
            ContainerQueryProperties second = await queryClient.GetCachedContainerQueryPropertiesAsync(
                "dbs/db/colls/container", null, NoOpTrace.Singleton, CancellationToken.None);
            Assert.AreEqual(etag, first.ETag);
            Assert.AreEqual("updated-etag", second.ETag);
            context.Verify(client => client.GetCachedContainerPropertiesAsync(
                "dbs/db/colls/container", NoOpTrace.Singleton, CancellationToken.None), Times.Exactly(2));
        }

        [TestMethod]
        public async Task PipelineFactoryBindsOnlyEligibleStatistics()
        {
            string[] hierarchicalPaths = { "/tenant", "/user", "/session" };
            List<CacheBindingTestCase> testCases = new List<CacheBindingTestCase>
            {
                new CacheBindingTestCase { Name = "Global", ExpectedCache = true },
                new CacheBindingTestCase { Name = "Global with a narrow target", NarrowTargetRange = true, ExpectedCache = true },
                new CacheBindingTestCase { Name = "Local", Scope = FullTextScoreScope.Local, ExpectedCache = true },
                new CacheBindingTestCase { Name = "Local with a narrow target", Scope = FullTextScoreScope.Local, NarrowTargetRange = true, ExpectedCache = true },
                new CacheBindingTestCase { Name = "Local with a prefix", Scope = FullTextScoreScope.Local, PartitionKeyPaths = hierarchicalPaths, PartitionKey = new PartitionKeyBuilder().Add("tenant").Build(), ExpectedCache = true },
                new CacheBindingTestCase { Name = "Local disabled", Scope = FullTextScoreScope.Local, CacheEnabled = false },
                new CacheBindingTestCase { Name = "Local statistics not required", Scope = FullTextScoreScope.Local, RequiresStatistics = false },
                new CacheBindingTestCase { Name = "Local missing metadata", Scope = FullTextScoreScope.Local, MetadataPresent = false },
                new CacheBindingTestCase { Name = "Unrecognized scope", Scope = (FullTextScoreScope)42 },
                new CacheBindingTestCase { Name = "Disabled", CacheEnabled = false },
                new CacheBindingTestCase { Name = "Statistics not required", RequiresStatistics = false },
                new CacheBindingTestCase { Name = "Missing metadata", MetadataPresent = false },
                new CacheBindingTestCase { Name = "Missing RID", ResourceId = null, ExpectedCache = true },
                new CacheBindingTestCase { Name = "Missing ETag", ETag = null, ExpectedCache = true },
                new CacheBindingTestCase { Name = "Global with a partition key", PartitionKey = new Cosmos.PartitionKey("tenant"), ExpectedCache = true },

                // Statistics requests for a partial key count only that prefix, so they cannot be shared as Global statistics.
                new CacheBindingTestCase { Name = "Global with a one-level prefix", PartitionKeyPaths = hierarchicalPaths, PartitionKey = new PartitionKeyBuilder().Add("tenant").Build() },
                new CacheBindingTestCase { Name = "Global with a two-level prefix", PartitionKeyPaths = hierarchicalPaths, PartitionKey = new PartitionKeyBuilder().Add("tenant").Add("user").Build() },
                new CacheBindingTestCase { Name = "Global with a full hierarchical key", PartitionKeyPaths = hierarchicalPaths, PartitionKey = new PartitionKeyBuilder().Add("tenant").Add("user").Add("session").Build(), ExpectedCache = true },
                new CacheBindingTestCase { Name = "Global over a hierarchical container", PartitionKeyPaths = hierarchicalPaths, ExpectedCache = true },
                new CacheBindingTestCase { Name = "Global with a none key", PartitionKeyPaths = hierarchicalPaths, PartitionKey = Cosmos.PartitionKey.None, ExpectedCache = true },
            };

            for (int index = 0; index < testCases.Count; index++)
            {
                CacheBindingTestCase testCase = testCases[index];
                this.TestContext.WriteLine($"Case {index}: {testCase}");
                await VerifyCacheBindingAsync(testCase);
            }
        }

        private static async Task VerifyCacheBindingAsync(CacheBindingTestCase testCase)
        {
            HybridSearchStatisticsCacheFactory cacheFactory = HybridSearchStatisticsCacheFactory.Create(TimeSpan.FromMinutes(1), 4);
            HybridSearchStatisticsCache cache = cacheFactory.GetCache(FullTextScoreScope.Global, CreateHybridPlan());
            HybridSearchQueryInfo plan = CreateHybridPlan();
            plan.RequiresGlobalStatistics = testCase.RequiresStatistics;

            if (!testCase.MetadataPresent)
            {
                plan.FullTextSearchTerms = null;
            }

            ContainerQueryProperties properties = CreateContainerProperties(testCase.ResourceId, testCase.ETag, testCase.PartitionKeyPaths);
            IReadOnlyList<FeedRangeEpk> targetRanges = testCase.NarrowTargetRange
                ? new[] { new FeedRangeEpk(new Range<string>("10", "20", isMinInclusive: true, isMaxInclusive: false)) }
                : new[] { FeedRangeEpk.FullRange };
            Mock<IDocumentContainer> container = new Mock<IDocumentContainer>(MockBehavior.Strict);
            TryCatch<IQueryPipelineStage> created = PipelineFactory.MonadicCreate(
                documentContainer: container.Object,
                sqlQuerySpec: new SqlQuerySpec("SELECT * FROM c"),
                targetRanges: targetRanges,
                partitionKey: testCase.PartitionKey,
                queryInfo: null,
                hybridSearchQueryInfo: plan,
                maxItemCount: 10,
                containerQueryProperties: properties,
                allRanges: new[] { FeedRangeEpk.FullRange },
                isContinuationExpected: false,
                maxConcurrency: 1,
                fullTextScoreScope: testCase.Scope,
                requestContinuationToken: null,
                statisticsCacheFactory: testCase.CacheEnabled ? cacheFactory : HybridSearchStatisticsCacheFactory.Create(null, 0));
            created.ThrowIfFailed();
            await using IQueryPipelineStage pipeline = created.Result;
            HybridSearchCrossPartitionQueryPipelineStage stage = (HybridSearchCrossPartitionQueryPipelineStage)pipeline;
            Assert.AreSame(testCase.ExpectedCache ? cache : HybridSearchStatisticsCache.GetNoOpImpl(), GetPrivateField<HybridSearchStatisticsCache>(stage, "statisticsCache"));
            Assert.AreEqual(
                testCase.ExpectedCache && testCase.Scope == FullTextScoreScope.Local,
                GetPrivateField<object>(stage, "cachedStatisticsRanges") != null,
                "Only cached Local statistics need a range identity.");
            Assert.AreEqual(properties.ResourceId, GetPrivateField<string>(stage, "containerResourceId"));
            Assert.AreEqual(properties.ETag, GetPrivateField<string>(stage, "containerETag"));
            Assert.AreSame(plan, GetPrivateField<HybridSearchQueryInfo>(stage, "hybridSearchQueryInfo"));
            Assert.AreEqual(0, StoredCount(cache));
            container.VerifyNoOtherCalls();
        }

        [TestMethod]
        public async Task CachedStatisticsMatchTheDocumentsEachQueryCounts()
        {
            string[] paths = { "/tenant", "/user", "/session" };
            Cosmos.PartitionKey contoso = new PartitionKeyBuilder().Add("contoso").Build();
            Cosmos.PartitionKey contosoUser = new PartitionKeyBuilder().Add("contoso").Add("user").Build();
            Cosmos.PartitionKey fabrikam = new PartitionKeyBuilder().Add("fabrikam").Build();
            Cosmos.PartitionKey contosoSession = new PartitionKeyBuilder().Add("contoso").Add("user").Add("session").Build();
            Cosmos.PartitionKey fabrikamSession = new PartitionKeyBuilder().Add("fabrikam").Add("user").Add("session").Build();

            // The split point falls inside the contoso prefix, so its documents span both child partitions.
            string splitPoint = CreateContainerProperties("rid", "etag", paths, contoso).EffectiveRangesForPartitionKey[0].Min + "80";
            FeedRangeEpk[] onePartition = { FeedRangeEpk.FullRange };
            FeedRangeEpk[] splitPartitions =
            {
                new FeedRangeEpk(new Range<string>("", splitPoint, isMinInclusive: true, isMaxInclusive: false)),
                new FeedRangeEpk(new Range<string>(splitPoint, "FF", isMinInclusive: true, isMaxInclusive: false)),
            };

            // Queries run in order against one cache. BackendCount is what a statistics request would return at that point,
            // and ScoredCount is what the query must be scored with.
            List<CachedCountTestCase> testCases = new List<CachedCountTestCase>
            {
                new CachedCountTestCase { Name = "Local prefix, cold", PartitionKey = contoso, BackendCount = 1000, ScoredCount = 1000, Trace = "Miss" },
                new CachedCountTestCase { Name = "Local, other prefix on the same partition", PartitionKey = fabrikam, BackendCount = 2000, ScoredCount = 2000, Trace = "Miss" },
                new CachedCountTestCase { Name = "Local, longer prefix", PartitionKey = contosoUser, BackendCount = 50, ScoredCount = 50, Trace = "Miss" },
                new CachedCountTestCase { Name = "Local prefix, warm", PartitionKey = contoso, BackendCount = 1, ScoredCount = 1000, Trace = "Hit" },
                new CachedCountTestCase { Name = "Local prefix, warm after a split", PartitionKey = contoso, TargetRanges = splitPartitions, BackendCount = 1, ScoredCount = 1000, Trace = "Hit" },

                // A full key does not narrow statistics requests, so its counts cover the whole partition.
                new CachedCountTestCase { Name = "Local full key, cold", PartitionKey = contosoSession, BackendCount = 9000, ScoredCount = 9000, Trace = "Miss" },
                new CachedCountTestCase { Name = "Local, other full key on the same partition", PartitionKey = fabrikamSession, BackendCount = 1, ScoredCount = 9000, Trace = "Hit" },

                new CachedCountTestCase { Name = "Global prefix, cold", Scope = FullTextScoreScope.Global, PartitionKey = contoso, BackendCount = 1001, ScoredCount = 1001 },
                new CachedCountTestCase { Name = "Global, cold", Scope = FullTextScoreScope.Global, BackendCount = 9001, ScoredCount = 9001, Trace = "Miss" },
                new CachedCountTestCase { Name = "Global prefix, warm", Scope = FullTextScoreScope.Global, PartitionKey = contoso, BackendCount = 1002, ScoredCount = 1002 },
                new CachedCountTestCase { Name = "Global, warm", Scope = FullTextScoreScope.Global, BackendCount = 1, ScoredCount = 9001, Trace = "Hit" },
            };

            HybridSearchStatisticsCacheFactory cacheFactory = HybridSearchStatisticsCacheFactory.Create(TimeSpan.FromMinutes(1), 256);
            foreach (CachedCountTestCase testCase in testCases)
            {
                this.TestContext.WriteLine(testCase.Name);
                await VerifyScoredCountAsync(testCase, cacheFactory, paths, testCase.TargetRanges ?? onePartition);
            }
        }

        private static async Task VerifyScoredCountAsync(
            CachedCountTestCase testCase,
            HybridSearchStatisticsCacheFactory cacheFactory,
            string[] partitionKeyPaths,
            IReadOnlyList<FeedRangeEpk> targetRanges)
        {
            HybridSearchQueryInfo plan = CreateHybridPlan();
            plan.ComponentQueryInfos.Add(new QueryInfo { RewrittenQuery = "SELECT {documentdb-formattablehybridsearchquery-totaldocumentcount} FROM c" });

            int statisticsRequestCount = 0;
            ConcurrentBag<string> componentQueries = new ConcurrentBag<string>();
            CosmosElement statistics = CosmosElement.Parse(
                $"{{\"documentCount\":{testCase.BackendCount},\"fullTextStatistics\":[{{\"totalWordCount\":10,\"hitCounts\":[1]}}]}}");
            Mock<IDocumentContainer> container = new Mock<IDocumentContainer>(MockBehavior.Strict);
            container
                .Setup(value => value.MonadicQueryAsync(
                    It.IsAny<SqlQuerySpec>(), It.IsAny<FeedRangeState<QueryState>>(), It.IsAny<QueryExecutionOptions>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns((SqlQuerySpec query, FeedRangeState<QueryState> _, QueryExecutionOptions _, ITrace _, CancellationToken _) =>
                {
                    bool isStatisticsQuery = query.QueryText == plan.GlobalStatisticsQuery;
                    if (isStatisticsQuery)
                    {
                        Interlocked.Increment(ref statisticsRequestCount);
                    }
                    else
                    {
                        componentQueries.Add(query.QueryText);
                    }

                    return Task.FromResult(TryCatch<QueryPage>.FromResult(new QueryPage(
                        documents: isStatisticsQuery ? new List<CosmosElement> { statistics } : new List<CosmosElement>(),
                        requestCharge: 1,
                        activityId: "activity",
                        cosmosQueryExecutionInfo: null,
                        distributionPlanSpec: null,
                        disallowContinuationTokenMessage: null,
                        additionalHeaders: null,
                        state: null,
                        streaming: true)));
                });

            TryCatch<IQueryPipelineStage> created = PipelineFactory.MonadicCreate(
                documentContainer: container.Object,
                sqlQuerySpec: new SqlQuerySpec("SELECT * FROM c"),
                targetRanges: targetRanges,
                partitionKey: testCase.PartitionKey,
                queryInfo: null,
                hybridSearchQueryInfo: plan,
                maxItemCount: 10,
                containerQueryProperties: CreateContainerProperties("rid", "etag", partitionKeyPaths, testCase.PartitionKey),
                allRanges: targetRanges,
                isContinuationExpected: false,
                maxConcurrency: 1,
                fullTextScoreScope: testCase.Scope,
                requestContinuationToken: null,
                statisticsCacheFactory: cacheFactory);
            created.ThrowIfFailed();

            using Cosmos.Tracing.Trace trace = Cosmos.Tracing.Trace.GetRootTrace(testCase.Name);
            await using (IQueryPipelineStage pipeline = created.Result)
            {
                while (await pipeline.MoveNextAsync(trace, CancellationToken.None))
                {
                    pipeline.Current.ThrowIfFailed();
                }
            }

            trace.SetWalkingStateRecursively();
            trace.Data.TryGetValue("Hybrid Search Statistics Cache", out object traceDatum);
            string[] scoredQueries = componentQueries.Distinct().ToArray();
            CollectionAssert.AreEqual(new[] { $"SELECT {testCase.ScoredCount} FROM c" }, scoredQueries, $"{testCase.Name}: {string.Join("; ", scoredQueries)}");
            Assert.AreEqual(testCase.Trace, traceDatum, testCase.Name);
            Assert.AreEqual(testCase.Trace == "Hit" ? 0 : targetRanges.Count, statisticsRequestCount, testCase.Name);
        }

        private sealed class CachedCountTestCase
        {
            public string Name { get; set; }

            public FullTextScoreScope Scope { get; set; } = FullTextScoreScope.Local;

            public Cosmos.PartitionKey? PartitionKey { get; set; }

            public IReadOnlyList<FeedRangeEpk> TargetRanges { get; set; }

            public long BackendCount { get; set; }

            public long ScoredCount { get; set; }

            public string Trace { get; set; }
        }

        private readonly struct ScopeTestCase
        {
            public ScopeTestCase(FullTextScoreScope scope)
            {
                this.Scope = scope;
            }

            public FullTextScoreScope Scope { get; }

            public override string ToString() => $"Scope={this.Scope}";
        }

        private readonly struct ContainerMetadataTestCase
        {
            public ContainerMetadataTestCase(string name, string etag)
            {
                this.Name = name;
                this.ETag = etag;
            }

            public string Name { get; }

            public string ETag { get; }

            public override string ToString() => $"{this.Name}: ETag={this.ETag ?? "<null>"}";
        }

        private sealed class CacheBindingTestCase
        {
            public string Name { get; set; }

            public FullTextScoreScope Scope { get; set; } = FullTextScoreScope.Global;

            public string ResourceId { get; set; } = "rid";

            public string ETag { get; set; } = "etag";

            public bool CacheEnabled { get; set; } = true;

            public bool RequiresStatistics { get; set; } = true;

            public bool MetadataPresent { get; set; } = true;

            public bool NarrowTargetRange { get; set; }

            public string[] PartitionKeyPaths { get; set; } = { "/pk" };

            public Cosmos.PartitionKey? PartitionKey { get; set; }

            public bool ExpectedCache { get; set; }

            public override string ToString() =>
                $"{this.Name}: Scope={this.Scope}, RID={this.ResourceId ?? "<null>"}, ETag={this.ETag ?? "<null>"}, " +
                $"Enabled={this.CacheEnabled}, Required={this.RequiresStatistics}, Metadata={this.MetadataPresent}, " +
                $"NarrowRange={this.NarrowTargetRange}, Paths={string.Join(",", this.PartitionKeyPaths)}, " +
                $"PartitionKey={this.PartitionKey?.ToString() ?? "<null>"}, ExpectedCache={this.ExpectedCache}";
        }

        private static HybridSearchQueryInfo CreateHybridPlan()
        {
            return new HybridSearchQueryInfo
            {
                RequiresGlobalStatistics = true,
                GlobalStatisticsQuery = "SELECT COUNT(1) AS documentCount FROM c",
                ComponentQueryInfos = new List<QueryInfo>(),
                FullTextSearchTerms = new List<FullTextSearchTerms>
                {
                    new FullTextSearchTerms
                    {
                        Path = new List<string> { "text" },
                        Terms = new List<FullTextSearchTerm> { new FullTextSearchTerm { Term = "run" } },
                    },
                },
            };
        }

        private static ContainerQueryProperties CreateContainerProperties(
            string resourceId,
            string etag,
            string[] partitionKeyPaths,
            Cosmos.PartitionKey? partitionKey = null)
        {
            PartitionKeyDefinition partitionKeyDefinition = new PartitionKeyDefinition
            {
                Paths = new Collection<string>(partitionKeyPaths),
                Kind = partitionKeyPaths.Length > 1 ? PartitionKind.MultiHash : PartitionKind.Hash,
                Version = Documents.PartitionKeyDefinitionVersion.V2,
            };

            // Mirrors CosmosQueryClientCore.GetCachedContainerQueryPropertiesAsync.
            List<Range<string>> effectiveRanges = partitionKey.HasValue && !partitionKey.Value.IsNone
                ? new List<Range<string>>
                {
                    PartitionKeyInternal.GetEffectivePartitionKeyRange(
                        partitionKeyDefinition,
                        new Range<PartitionKeyInternal>(partitionKey.Value.InternalKey, partitionKey.Value.InternalKey, true, true)),
                }
                : null;

            return new ContainerQueryProperties(
                resourceId, etag, effectiveRanges, partitionKeyDefinition,
                null, Cosmos.GeospatialType.Geography, useLengthAwareRangeComparer: false, Array.Empty<ISecondaryIndexMetadata>());
        }

        private static T GetPrivateField<T>(object instance, string name)
        {
            FieldInfo field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return (T)field.GetValue(instance);
        }

        private static int StoredCount(HybridSearchStatisticsCache cache)
        {
            return GetPrivateField<ICollection>(cache, "counts").Count;
        }
    }
}
