//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.MultiRegionSetupHelpers;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.TransportClientHelper;
    using ConsistencyLevel = ConsistencyLevel;
    using PartitionKey = PartitionKey;

    [TestClass]
    public class CosmosItemLeaseNotFoundTests
    {
        private const string MultiRegionConnectionStringVariable = "COSMOSDB_MULTI_REGION";

        private CosmosClient client;
        private CosmosSystemTextJsonSerializer cosmosSystemTextJsonSerializer;
        private string connectionString;

        [TestInitialize]
        public async Task TestInitAsync()
        {
            this.connectionString = ConfigurationManager.GetEnvironmentVariable<string>(MultiRegionConnectionStringVariable, null);
            if (string.IsNullOrWhiteSpace(this.connectionString))
            {
                Assert.Fail($"Set {MultiRegionConnectionStringVariable} to a three-region Strong account connection string.");
            }

            this.cosmosSystemTextJsonSerializer = new CosmosSystemTextJsonSerializer(new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });
            this.client = new CosmosClient(this.connectionString, new CosmosClientOptions
            {
                Serializer = this.cosmosSystemTextJsonSerializer
            });
            await MultiRegionSetupHelpers.GetOrCreateMultiRegionDatabaseAndContainers(this.client);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.client?.Dispose();
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Timeout(180000)]
        public Task ReadBarrier_AfterRegionalRetry_SequentialLeaseLossRecoversOnPrimary()
        {
            return this.VerifySequentialBarrierAfterRegionalRetryAsync(failPrimary: false);
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Timeout(180000)]
        public Task ReadBarrier_AfterRegionalRetry_SequentialAndPrimaryLeaseLossReturns503WithoutThirdRegion()
        {
            return this.VerifySequentialBarrierAfterRegionalRetryAsync(failPrimary: true);
        }

        private async Task VerifySequentialBarrierAfterRegionalRetryAsync(bool failPrimary)
        {
            (string[] regions, List<FaultInjectionRule> rules, int readQuorum) = await this.CreateRegionalLeaseRulesAsync();
            if (readQuorum != 2 || BarrierRequestHelper.IsOldBarrierRequestHandlingEnabled)
            {
                Assert.Inconclusive($"Requires read quorum 2 and sequential GCLSN probes. Quorum: {readQuorum}, legacy barrier: {BarrierRequestHelper.IsOldBarrierRequestHandlingEnabled}.");
            }

            ReadBarrierLeaseScenario scenario = null;
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                LimitToEndpoint = false,
                ConsistencyLevel = ConsistencyLevel.Strong,
                ApplicationPreferredRegions = regions,
                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                FaultInjector = new FaultInjector(rules),
                Serializer = this.cosmosSystemTextJsonSerializer,
                TransportClientHandlerFactory = transport => new TransportClientWrapper(
                    transport,
                    interceptor: (uri, operation, request) => scenario?.BeforeSend(uri, request),
                    interceptorAfterResult: (request, response) => scenario?.AfterResponse(request, response) ?? response)
            };

            using CosmosClient testClient = new CosmosClient(this.connectionString, options);
            Container testContainer = testClient.GetContainer(MultiRegionSetupHelpers.dbName, MultiRegionSetupHelpers.containerName);
            PartitionKey pk = new PartitionKey("pk");
            ItemResponse<CosmosIntegrationTestObject> warmup = await testContainer.ReadItemAsync<CosmosIntegrationTestObject>("testId", pk);
            Assert.AreEqual(HttpStatusCode.OK, warmup.StatusCode);

            // The disabled second rule resolves the primary first, then the three secondaries.
            Uri[] replicas = rules[1].GetAddresses().Distinct().ToArray();
            if (replicas.Length != 4)
            {
                Assert.Inconclusive($"Expected a primary and three secondaries in {regions[1]}. Found {replicas.Length} replicas.");
            }

            scenario = new ReadBarrierLeaseScenario(regions[1], replicas[0], failPrimary);
            CosmosDiagnostics diagnostics;
            if (failPrimary)
            {
                // The first region consumed the only regional retry. The primary's 410/1022 must surface as 503/1022.
                diagnostics = await ReadWithLeaseFailuresAsync(testContainer, new[] { rules[0] });
            }
            else
            {
                rules[0].Enable();
                try
                {
                    ItemResponse<CosmosIntegrationTestObject> response = await testContainer.ReadItemAsync<CosmosIntegrationTestObject>("testId", pk);
                    diagnostics = response.Diagnostics;
                    Console.WriteLine(diagnostics);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
                catch (CosmosException ex)
                {
                    Console.WriteLine(ex.Diagnostics);
                    throw;
                }
                finally
                {
                    rules[0].Disable();
                }
            }

            Assert.IsTrue(rules[0].GetHitCount() > 0, "The first region must exhaust the single regional retry.");
            Assert.IsFalse(diagnostics.HedgingStarted());
            CollectionAssert.AreEqual(regions.Take(2).ToArray(), diagnostics.GetRequestedRegions().Select(r => r.RegionName).ToArray(),
                "The barrier must finish in the second region without a third-region retry.");
            scenario.VerifyPrimaryConfirmation(replicas.Skip(1).ToArray());
        }

        private sealed class ReadBarrierLeaseScenario
        {
            private readonly string region;
            private readonly Uri primary;
            private readonly bool failPrimary;
            private readonly List<Uri> probes = new List<Uri>();
            private int successfulReads;
            private bool forcedPrimary;

            internal ReadBarrierLeaseScenario(string region, Uri primary, bool failPrimary)
            {
                this.region = region;
                this.primary = primary;
                this.failPrimary = failPrimary;
            }

            private static bool IsBarrier(DocumentServiceRequest request)
            {
                return request.OperationType == OperationType.Head && request.ResourceType == ResourceType.Collection &&
                request.Headers[HttpConstants.HttpHeaders.TargetLsn] == "2";
            }

            internal void BeforeSend(Uri uri, DocumentServiceRequest request)
            {
                if (request.RequestContext.RegionName != this.region || !IsBarrier(request))
                {
                    return;
                }

                lock (this.probes)
                {
                    this.probes.Add(uri);
                    if (uri == this.primary)
                    {
                        this.forcedPrimary = request.RequestContext.ForceRefreshAddressCache;
                        if (this.failPrimary)
                        {
                            throw new Microsoft.Azure.Documents.Routing.LeaseNotFoundException();
                        }
                    }
                    else if (this.probes.Count > 3)
                    {
                        // After the initial fan-out, only the primary can confirm global commitment.
                        throw new Microsoft.Azure.Documents.Routing.LeaseNotFoundException();
                    }
                }
            }

            internal StoreResponse AfterResponse(DocumentServiceRequest request, StoreResponse response)
            {
                if (request.RequestContext.RegionName != this.region)
                {
                    return response;
                }

                if (request.OperationType == OperationType.Read && request.ResourceType == ResourceType.Document && response.StatusCode == HttpStatusCode.OK)
                {
                    string lsn = Interlocked.Increment(ref this.successfulReads) == 1 ? "2" : "1";
                    response.Headers.Set(WFConstants.BackendHeaders.LSN, lsn);
                    response.Headers.Set(WFConstants.BackendHeaders.ItemLSN, lsn);
                    response.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, "1");
                }
                else if (IsBarrier(request))
                {
                    response.Headers.Set(WFConstants.BackendHeaders.LSN, "2");
                    response.Headers.Set(WFConstants.BackendHeaders.LocalLSN, "2");
                    response.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, this.forcedPrimary ? "2" : "1");
                }

                return response;
            }

            internal void VerifyPrimaryConfirmation(Uri[] secondaries)
            {
                Assert.IsTrue(this.successfulReads >= 2, "Expected mismatched successful point reads in region two.");
                Assert.AreEqual(5, this.probes.Count, "Expected three initial HEADs, one sequential failure and one primary confirmation.");
                CollectionAssert.AreEquivalent(secondaries, this.probes.Take(3).ToArray());
                CollectionAssert.Contains(secondaries, this.probes[3]);
                Assert.AreEqual(this.primary, this.probes[4]);
                Assert.IsTrue(this.forcedPrimary, "The primary check must force address resolution.");
            }
        }

        private async Task<(string[] Regions, List<FaultInjectionRule> Rules, int ReadQuorum)> CreateRegionalLeaseRulesAsync()
        {
            GlobalEndpointManager globalEndpointManager = this.client.DocumentClient.GlobalEndpointManager;
            AccountProperties accountProperties = await globalEndpointManager.GetDatabaseAccountAsync();
            Assert.AreEqual(
                ConsistencyLevel.Strong,
                accountProperties.Consistency.DefaultConsistencyLevel,
                "This test requires the live multi-region account to use Strong consistency.");

            string[] preferredRegions = globalEndpointManager
                .GetAvailableReadEndpointsByLocation()
                .Keys
                .Take(3)
                .ToArray();
            Assert.AreEqual(
                3,
                preferredRegions.Length,
                "This test requires at least three readable regions.");

            FaultInjectionEndpoint endpoint = new FaultInjectionEndpointBuilder(
                    MultiRegionSetupHelpers.dbName,
                    MultiRegionSetupHelpers.containerName,
                    FeedRange.FromPartitionKey(new PartitionKey("pk")))
                .WithIncludePrimary(true)
                .Build();

            List<FaultInjectionRule> leaseNotFoundRules = preferredRegions.Select(
                region => new FaultInjectionRuleBuilder(
                    id: $"lease-not-found-{region}-{Guid.NewGuid():N}",
                    condition: new FaultInjectionConditionBuilder()
                        .WithRegion(region)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithConnectionType(FaultInjectionConnectionType.Direct)
                        .WithEndpoint(endpoint)
                        .Build(),
                    result: FaultInjectionResultBuilder
                        .GetResultBuilder(FaultInjectionServerErrorType.LeaseNotFound)
                        .Build())
                    .IsEnabled(false)
                    .WithDuration(TimeSpan.FromMinutes(5))
                    .Build())
                .ToList();

            int replicaCount = accountProperties.ReplicationPolicy.MaxReplicaSetSize;
            return (preferredRegions, leaseNotFoundRules, replicaCount - (replicaCount / 2));
        }

        [DataTestMethod]
        [TestCategory("MultiRegion")]
        [Timeout(180000)]
        [DataRow(ConsistencyLevel.Strong, false, DisplayName = "LeaseNotFound (410/1022): Strong read without hedging stops at the read quorum")]
        [DataRow(ConsistencyLevel.Strong, true, DisplayName = "LeaseNotFound (410/1022): Strong read with hedging stops at the read quorum per attempt")]
        [DataRow(ConsistencyLevel.Session, false, DisplayName = "LeaseNotFound (410/1022): Session override without hedging stops on the primary or two secondary failures")]
        [DataRow(ConsistencyLevel.Session, true, DisplayName = "LeaseNotFound (410/1022): Session override with hedging stops on the primary or two secondary failures per attempt")]
        public async Task LeaseNotFoundAcrossThreeRegionsDiagnosticsTest(
            ConsistencyLevel requestConsistency,
            bool hedgingEnabled)
        {
            (string[] preferredRegions, List<FaultInjectionRule> leaseNotFoundRules, int readQuorum) = await this.CreateRegionalLeaseRulesAsync();
            FaultInjector faultInjector = new FaultInjector(leaseNotFoundRules);
            AvailabilityStrategy strategy = hedgingEnabled
                ? AvailabilityStrategy.CrossRegionHedgingStrategy(
                    threshold: TimeSpan.FromMilliseconds(100),
                    thresholdStep: TimeSpan.FromMilliseconds(50))
                : AvailabilityStrategy.DisabledStrategy();
            CosmosClientOptions clientOptions = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                LimitToEndpoint = false,
                ConsistencyLevel = ConsistencyLevel.Strong,
                ApplicationPreferredRegions = preferredRegions,
                AvailabilityStrategy = strategy,
                FaultInjector = faultInjector,
                Serializer = this.cosmosSystemTextJsonSerializer,
            };

            using CosmosClient faultInjectionClient = new CosmosClient(this.connectionString, clientOptions);
            Container container = faultInjectionClient.GetContainer(MultiRegionSetupHelpers.dbName, MultiRegionSetupHelpers.containerName);
            ItemResponse<CosmosIntegrationTestObject> warmup = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                "testId", new PartitionKey("pk"), new ItemRequestOptions { AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy() });
            Assert.AreEqual(HttpStatusCode.OK, warmup.StatusCode);

            // WithIncludePrimary(true) resolves this partition's primary first in each regional rule.
            HashSet<Uri> primaries = new HashSet<Uri>();
            foreach (FaultInjectionRule rule in leaseNotFoundRules)
            {
                Assert.AreEqual(1, rule.GetRegionEndpoints().Count, "Expected one endpoint per regional rule.");
                List<Uri> addresses = rule.GetAddresses();
                Assert.IsTrue(addresses.Count > 0, "Expected physical replica addresses before enabling faults.");
                primaries.Add(addresses[0]);
            }

            // The client and warm-up stay Strong. Only the faulted point read can override consistency.
            CosmosTraceDiagnostics diagnostics = await ReadWithLeaseFailuresAsync(
                container, leaseNotFoundRules, new ItemRequestOptions { ConsistencyLevel = requestConsistency, AvailabilityStrategy = strategy });
            Assert.AreEqual(hedgingEnabled, diagnostics.HedgingStarted(), "Unexpected hedge dispatch state.");
            if (hedgingEnabled)
            {
                // Fast transient failures can exhaust all regions before the strategy writes Hedge Context.
                // Check actual dispatch reasons instead; a regional retry alone is not a hedge.
                string[] hedgedRegions = diagnostics.GetRequestedRegions()
                    .Where(region => region.Reason == RequestedRegionReason.Hedging)
                    .Select(region => region.RegionName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                CollectionAssert.AreEquivalent(preferredRegions.Skip(1).ToArray(), hedgedRegions, "Expected hedges to both alternate regions.");
                Assert.IsTrue(leaseNotFoundRules.All(rule => rule.GetHitCount() > 0),
                    "Each of the three regions must have injected 410/1022.");
            }
            else
            {
                Assert.IsFalse(diagnostics.Value.TryGetDatum("Hedge Context", out _));
                Assert.IsFalse(diagnostics.Value.TryGetDatum("Hedge Config", out _));
            }

            VerifyReplicaAttempts(diagnostics, primaries, requestConsistency, readQuorum);
        }

        private static async Task<CosmosTraceDiagnostics> ReadWithLeaseFailuresAsync(
            Container container,
            IReadOnlyList<FaultInjectionRule> rules,
            ItemRequestOptions options = null)
        {
            CosmosException failure;
            try
            {
                foreach (FaultInjectionRule rule in rules)
                {
                    rule.Enable();
                }

                failure = await Assert.ThrowsExceptionAsync<CosmosException>(() =>
                    container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"), options));
            }
            finally
            {
                foreach (FaultInjectionRule rule in rules)
                {
                    rule.Disable();
                }
            }

            Console.WriteLine(failure.Diagnostics);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
            Assert.AreEqual((int)SubStatusCodes.LeaseNotFound, failure.SubStatusCode);
            Assert.IsTrue(rules.Any(rule => rule.GetHitCount() > 0), "Expected a regional 410/1022 injection.");
            Assert.IsInstanceOfType(failure.Diagnostics, typeof(CosmosTraceDiagnostics));
            return (CosmosTraceDiagnostics)failure.Diagnostics;
        }

        private static void VerifyReplicaAttempts(
            CosmosTraceDiagnostics diagnostics,
            HashSet<Uri> primaries,
            ConsistencyLevel requestConsistency,
            int readQuorum)
        {
            // Each transport attempt has separate statistics, including retries within the same hedge.
            bool session = requestConsistency == ConsistencyLevel.Session;
            int attempts = 0;
            Queue<ITrace> traces = new Queue<ITrace>();
            traces.Enqueue(diagnostics.Value);
            while (traces.Count > 0)
            {
                ITrace trace = traces.Dequeue();
                foreach (ITrace child in trace.Children)
                {
                    traces.Enqueue(child);
                }

                foreach (ClientSideRequestStatisticsTraceDatum stats in trace.Data.Values.OfType<ClientSideRequestStatisticsTraceDatum>())
                {
                    IReadOnlyList<ClientSideRequestStatisticsTraceDatum.StoreResponseStatistics> reads = stats.StoreResponseStatisticsList;
                    if (reads.Count == 0)
                    {
                        continue;
                    }

                    attempts++;
                    int expectedReads = session ? (primaries.Contains(reads[0].StoreResult.StorePhysicalAddress) ? 1 : 2) : readQuorum;
                    string context = $"{requestConsistency} attempt {attempts} at {reads[0].LocationEndpoint}";
                    Assert.AreEqual(expectedReads, reads.Count, context);
                    Assert.AreEqual(reads.Count, reads.Select(r => r.StoreResult.StorePhysicalAddress).Distinct().Count(), context);
                    foreach (ClientSideRequestStatisticsTraceDatum.StoreResponseStatistics read in reads)
                    {
                        Assert.AreEqual(OperationType.Read, read.RequestOperationType, context);
                        Assert.AreEqual(session, read.StoreResult.UsingLocalLSN, context);
                        Assert.AreEqual(StatusCodes.Gone, read.StoreResult.StatusCode, context);
                        Assert.AreEqual(SubStatusCodes.LeaseNotFound, read.StoreResult.SubStatusCode, context);
                        Assert.IsFalse(read.StoreResult.IsValid, context);
                    }
                }
            }

            Assert.IsTrue(attempts > 0, "Expected Direct replica statistics for the faulted read.");
        }

        /// <summary>
        /// Comparison-only transport wrapper retained for reproducing the synthetic 410/1022 path.
        /// It mutates a completed successful response, so it must not be assigned to
        /// <see cref="CosmosClientOptions.TransportClientHandlerFactory"/> for the production-faithful test.
        /// </summary>
        private static TransportClient CreatePostResultLeaseNotFoundTransportClient(TransportClient transport)
        {
            return new TransportClientWrapper(
                transport,
                interceptorAfterResult: (request, storeResponse) =>
                {
                    if (request.OperationType == OperationType.Read)
                    {
                        storeResponse.Status = (int)StatusCodes.Gone;
                        storeResponse.Headers.Set(
                            WFConstants.BackendHeaders.SubStatus,
                            ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture));
                    }

                    return storeResponse;
                });
        }
    }
}