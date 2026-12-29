//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class GlobalPartitionEndpointManagerTests
    {
        [DataTestMethod]
        [DataRow(true, false, DisplayName = "PPAF: gateway plan without a partition key")]
        [DataRow(true, true, DisplayName = "PPAF: gateway plan with a partition key")]
        [DataRow(false, false, DisplayName = "PPCB only: gateway plan without a partition key")]
        [DataRow(false, true, DisplayName = "PPCB only: gateway plan with a partition key")]
        public async Task GatewayQueryPlanSkipsPartitionRoutingAsync(bool enablePpaf, bool hasPartitionKey)
        {
            SetupAccountAndCacheOperations(
                shouldEnablePPAF: enablePpaf, out _, out string endpoint, out _, out string databaseName,
                out string containerName, out _, out Mock<IHttpHandler> http, out _, out _);
            Cosmos.PartitionKey? partitionKey = hasPartitionKey ? new Cosmos.PartitionKey("pk") : null;
            string expectedPartitionKeyHeader = partitionKey?.ToJsonString();
            string actualPartitionKeyHeader = null;
            http.Setup(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Post &&
                    r.Headers.Contains(HttpConstants.HttpHeaders.IsQueryPlanRequest)), It.IsAny<CancellationToken>()))
                .Callback<HttpRequestMessage, CancellationToken>((request, _) => actualPartitionKeyHeader =
                    request.Headers.TryGetValues(HttpConstants.HttpHeaders.PartitionKey, out IEnumerable<string> values) ? values.Single() : null)
                .Returns(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"queryInfo\":{},\"queryRanges\":[]}")
                }));

            using CosmosClient client = new CosmosClient(endpoint, MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey, new CosmosClientOptions
            {
                ApplicationRegion = Regions.EastUS,
                EnablePartitionLevelCircuitBreaker = true,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(http.Object)),
                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy()
            });
            ContainerInternal container = (ContainerInternal)client.GetContainer(databaseName, containerName);
            CosmosQueryClientCore queryClient = new CosmosQueryClientCore(client.ClientContext, container);

            // Warm the same name cache that query pipeline creation consults before asking for a plan.
            await queryClient.GetCachedContainerQueryPropertiesAsync(container.LinkUri, null, NoOpTrace.Singleton, CancellationToken.None);
            Assert.AreEqual(enablePpaf, client.DocumentClient.PartitionKeyRangeLocation.IsPartitionLevelAutomaticFailoverEnabled());
            Assert.IsTrue(client.DocumentClient.PartitionKeyRangeLocation.IsPartitionLevelCircuitBreakerEnabled());

            await queryClient.ExecuteQueryPlanRequestAsync(container.LinkUri, ResourceType.Document, OperationType.QueryPlan,
                new SqlQuerySpec("SELECT * FROM c"), partitionKey,
                "NonValueAggregate", excludeRegions: null, Guid.NewGuid(), NoOpTrace.Singleton, CancellationToken.None);

            http.Verify(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Post &&
                r.Headers.Contains(HttpConstants.HttpHeaders.IsQueryPlanRequest)), It.IsAny<CancellationToken>()), Times.Once);
            Assert.AreEqual(expectedPartitionKeyHeader, actualPartitionKeyHeader, "The gateway plan must preserve the caller's partition key.");
            string containerPath = $"/dbs/{databaseName}/colls/{containerName}";
            http.Verify(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Get &&
                r.RequestUri.AbsolutePath == containerPath), It.IsAny<CancellationToken>()), Times.Once,
                "Only the initial cache warm-up should read the container.");
            http.Verify(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Get &&
                r.RequestUri.AbsolutePath.EndsWith("/pkranges")), It.IsAny<CancellationToken>()), Times.Never(),
                "A gateway plan must not fetch partition ranges for failover routing.");
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task TestWriteForbiddenScenarioAsync()
        {
            GlobalPartitionEndpointManagerTests.SetupAccountAndCacheOperations(
                shouldEnablePPAF: true,
                out string secondaryRegionNameForUri,
                out string globalEndpoint,
                out string secondaryRegionEndpiont,
                out string databaseName,
                out string containerName,
                out ResourceId containerResourceId,
                out Mock<IHttpHandler> mockHttpHandler,
                out IReadOnlyList<string> primaryRegionPartitionKeyRangeIds,
                out TransportAddressUri primaryRegionprimaryReplicaUri);

            Mock<TransportClient> mockTransport = new Mock<TransportClient>(MockBehavior.Strict);

            MockSetupsHelper.SetupWriteForbiddenException(
                mockTransport,
                primaryRegionprimaryReplicaUri);

            // Partition key ranges are the same in both regions so the SDK
            // does not need to go the secondary to get the partition key ranges.
            // Only the addresses need to be mocked on the secondary
            MockSetupsHelper.SetupAddresses(
                mockHttpHandler: mockHttpHandler,
                partitionKeyRangeId: primaryRegionPartitionKeyRangeIds.First(),
                regionEndpoint: secondaryRegionEndpiont,
                regionName: secondaryRegionNameForUri,
                containerResourceId: containerResourceId,
                primaryReplicaUri: out TransportAddressUri secondaryRegionPrimaryReplicaUri);

            MockSetupsHelper.SetupCreateItemResponse(
                mockTransport,
                secondaryRegionPrimaryReplicaUri);

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                ApplicationPreferredRegions = new List<string>()
                {
                    Regions.EastUS,
                    Regions.WestUS
                },
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
                TransportClientHandlerFactory = (original) => mockTransport.Object,
            };

            using (CosmosClient customClient = new CosmosClient(
                globalEndpoint,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                cosmosClientOptions))
            {
                Container container = customClient.GetContainer(databaseName, containerName);

                ToDoActivity toDoActivity = new ToDoActivity()
                {
                    Id = "TestItem",
                    Pk = "TestPk"
                };

                ItemResponse<ToDoActivity> response = await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                mockTransport.VerifyAll();
                mockHttpHandler.VerifyAll();

                // Clears all the setups. No network calls should be done on the next operation.
                mockHttpHandler.Reset();
                mockTransport.Reset();
                mockTransport.Setup(x => x.Dispose());

                MockSetupsHelper.SetupCreateItemResponse(
                    mockTransport,
                    secondaryRegionPrimaryReplicaUri);

                ToDoActivity toDoActivity2 = new ToDoActivity()
                {
                    Id = "TestItem2",
                    Pk = "TestPk"
                };

                response = await container.CreateItemAsync(toDoActivity2, new Cosmos.PartitionKey(toDoActivity2.Pk));
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            }
        }

        /// <summary>
        /// Test to validate that when the partition level failover is enabled with the preferred regions list provided, if the first
        /// region is unavailable for write, then the write should eventually get retried to the next preferred region.
        /// </summary>
        [TestMethod]
        [Timeout(10000)]
        public async Task CreateItemAsync_WithPreferredRegionsAndServiceUnavailableForFirstPreferredRegion_ShouldRetryAndSucceedToTheNextPreferredRegion()
        {
            GlobalPartitionEndpointManagerTests.SetupAccountAndCacheOperations(
                shouldEnablePPAF: true,
                out string secondaryRegionNameForUri,
                out string globalEndpoint,
                out string secondaryRegionEndpiont,
                out string databaseName,
                out string containerName,
                out ResourceId containerResourceId,
                out Mock<IHttpHandler> mockHttpHandler,
                out IReadOnlyList<string> primaryRegionPartitionKeyRangeIds,
                out TransportAddressUri primaryRegionprimaryReplicaUri);

            Mock<TransportClient> mockTransport = new Mock<TransportClient>(MockBehavior.Strict);

            MockSetupsHelper.SetupServiceUnavailableException(
                mockTransport,
                primaryRegionprimaryReplicaUri);

            // Partition key ranges are the same in both regions so the SDK
            // does not need to go the secondary to get the partition key ranges.
            // Only the addresses need to be mocked on the secondary
            MockSetupsHelper.SetupAddresses(
                mockHttpHandler: mockHttpHandler,
                partitionKeyRangeId: primaryRegionPartitionKeyRangeIds.First(),
                regionEndpoint: secondaryRegionEndpiont,
                regionName: secondaryRegionNameForUri,
                containerResourceId: containerResourceId,
                primaryReplicaUri: out TransportAddressUri secondaryRegionPrimaryReplicaUri);

            MockSetupsHelper.SetupCreateItemResponse(
                mockTransport,
                secondaryRegionPrimaryReplicaUri);

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                ApplicationPreferredRegions = new List<string>()
                {
                    Regions.EastUS,
                    Regions.WestUS
                },
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
                TransportClientHandlerFactory = (original) => mockTransport.Object,
            };

            using CosmosClient customClient = new CosmosClient(
                    globalEndpoint,
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                    cosmosClientOptions);

            Container container = customClient.GetContainer(databaseName, containerName);

            ToDoActivity toDoActivity = new ToDoActivity()
            {
                Id = "TestItem",
                Pk = "TestPk"
            };

            await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));

            ItemResponse<ToDoActivity> response = await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            mockTransport.VerifyAll();
            mockHttpHandler.VerifyAll();

            // Clears all the setups. No network calls should be done on the next operation.
            mockHttpHandler.Reset();
            mockTransport.Reset();
            mockTransport.Setup(x => x.Dispose());

            MockSetupsHelper.SetupCreateItemResponse(
                mockTransport,
                secondaryRegionPrimaryReplicaUri);

            ToDoActivity toDoActivity2 = new ToDoActivity()
            {
                Id = "TestItem2",
                Pk = "TestPk"
            };

            response = await container.CreateItemAsync(toDoActivity2, new Cosmos.PartitionKey(toDoActivity2.Pk));
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        }

        [DataTestMethod]
        [DataRow(true, false, false, DisplayName = "PPAF: typed lease loss retries in West US")]
        [DataRow(true, false, true, DisplayName = "PPAF: wrapped lease loss retries in West US")]
        [DataRow(false, true, false, DisplayName = "Multi-master: typed lease loss retries in West US")]
        [DataRow(false, true, true, DisplayName = "Multi-master: wrapped lease loss retries in West US")]
        [DataRow(false, false, false, DisplayName = "Single write region without PPAF: typed lease loss returns 503/1022")]
        [DataRow(false, false, true, DisplayName = "Single write region without PPAF: wrapped lease loss returns 503/1022")]
        [Timeout(10000)]
        public async Task CreateItemAsync_LeaseNotFound_SkipsLocalRetryAndRespectsWriteFailover(bool enablePpaf, bool multiMaster, bool wrapped)
        {
            SetupAccountAndCacheOperations(
                enablePpaf, out string alternateRegion, out string globalEndpoint, out string alternateEndpoint,
                out string databaseName, out string containerName, out ResourceId containerRid,
                out Mock<IHttpHandler> http, out IReadOnlyList<string> ranges, out TransportAddressUri eastPrimary,
                multiMaster: multiMaster);
            MockSetupsHelper.SetupAddresses(http, ranges.First(), alternateEndpoint, alternateRegion, containerRid, out TransportAddressUri westPrimary);

            Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);
            transport.Setup(t => t.Dispose());
            // Inject both exception shapes at the transport boundary so the real Direct and regional policies run.
            DocumentClientException failure = wrapped
                ? new GoneException(new LeaseNotFoundException(), SubStatusCodes.LeaseNotFound)
                : new LeaseNotFoundException();
            transport.Setup(t => t.InvokeResourceOperationAsync(eastPrimary, It.Is<DocumentServiceRequest>(r => r.OperationType == OperationType.Create)))
                .ThrowsAsync(failure);
            MockSetupsHelper.SetupCreateItemResponse(transport, westPrimary);

            using CosmosClient client = CreateLeaseLossClient(globalEndpoint, http, transport);
            Container container = client.GetContainer(databaseName, containerName);
            ToDoActivity item = new ToDoActivity { Id = "TestItem", Pk = "TestPk" };
            Task<ItemResponse<ToDoActivity>> write = container.CreateItemAsync(item, new Cosmos.PartitionKey(item.Pk));

            bool expectRegionalRetry = enablePpaf || multiMaster;
            if (expectRegionalRetry)
            {
                ItemResponse<ToDoActivity> response = await write;
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                if (multiMaster)
                {
                    // A Direct in-backoff fallback can also reach West US without an outer 503 retry.
                    CollectionAssert.AreEqual(new[]
                    {
                        new RequestedRegion(Regions.EastUS, RequestedRegionReason.Initial),
                        new RequestedRegion(Regions.WestUS, RequestedRegionReason.RegionFailover),
                    }, response.Diagnostics.GetRequestedRegions().ToArray());
                }
            }
            else
            {
                CosmosException error = await Assert.ThrowsExceptionAsync<CosmosException>(() => write);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
                Assert.AreEqual((int)SubStatusCodes.LeaseNotFound, error.SubStatusCode);
            }

            // Count attempts rather than elapsed time: even the first ordinary Gone retry has zero delay.
            transport.Verify(t => t.InvokeResourceOperationAsync(eastPrimary, It.IsAny<DocumentServiceRequest>()), Times.Once());
            transport.Verify(t => t.InvokeResourceOperationAsync(westPrimary, It.Is<DocumentServiceRequest>(r => r.OperationType == OperationType.Create)),
                expectRegionalRetry ? Times.Once() : Times.Never());
            transport.VerifyNoOtherCalls();
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task StrongWriteBarrier_LeaseLossOnRefreshedPrimary_Returns503WithoutReplayingWrite()
        {
            SetupAccountAndCacheOperations(
                shouldEnablePPAF: false, out _, out string globalEndpoint, out _,
                out string databaseName, out string containerName, out _,
                out Mock<IHttpHandler> http, out _, out TransportAddressUri eastPrimary);
            Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);
            transport.Setup(t => t.Dispose());
            // The write was locally acknowledged, but its global commit still needs confirmation.
            transport.Setup(t => t.InvokeResourceOperationAsync(eastPrimary, It.Is<DocumentServiceRequest>(r => r.OperationType == OperationType.Create)))
                .ReturnsAsync(new StoreResponse
                {
                    Status = (int)HttpStatusCode.Created,
                    Headers = new StoreResponseNameValueCollection
                    {
                        LSN = "42",
                        GlobalCommittedLSN = "41",
                        NumberOfReadRegions = "2",
                        PartitionKeyRangeId = "1",
                    },
                });

            // Let StoreReader wrap the primary's lease failure, rather than injecting a wrapped exception.
            List<(TransportAddressUri Address, bool ForceRefresh)> probes = new();
            transport.Setup(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.Is<DocumentServiceRequest>(r => r.OperationType == OperationType.Head)))
                .Callback<TransportAddressUri, DocumentServiceRequest>((uri, request) => probes.Add((uri, request.RequestContext.ForceRefreshAddressCache)))
                .Returns(() => Task.FromException<StoreResponse>(new LeaseNotFoundException()));

            using CosmosClient client = CreateLeaseLossClient(globalEndpoint, http, transport);
            Container container = client.GetContainer(databaseName, containerName);
            ToDoActivity item = new ToDoActivity { Id = "TestItem", Pk = "TestPk" };
            CosmosException error = await Assert.ThrowsExceptionAsync<CosmosException>(
                () => container.CreateItemAsync(item, new Cosmos.PartitionKey(item.Pk)));

            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
            Assert.AreEqual((int)SubStatusCodes.LeaseNotFound, error.SubStatusCode);
            Assert.AreEqual(2, probes.Count, "Only the initial barrier and primary confirmation should run.");
            Assert.AreEqual(eastPrimary, probes[1].Address);
            Assert.IsTrue(probes[1].ForceRefresh, "Primary confirmation must force an address refresh.");
            transport.Verify(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(),
                It.Is<DocumentServiceRequest>(r => r.OperationType == OperationType.Create)), Times.Once());
        }

        private static CosmosClient CreateLeaseLossClient(string endpoint, Mock<IHttpHandler> http, Mock<TransportClient> transport)
        {
            return new CosmosClient(endpoint, MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey, new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string> { Regions.EastUS, Regions.WestUS },
                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                EnablePartitionLevelCircuitBreaker = false,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(http.Object)),
                TransportClientHandlerFactory = _ => transport.Object,
            });
        }

        [DataTestMethod]
        [DataRow(true, false, false, DisplayName = "Missing primary after refresh: write once in West US when partition failover is enabled")]
        [DataRow(false, false, false, DisplayName = "Missing primary after refresh: return 503 without retrying in West US when partition failover is disabled")]
        [DataRow(false, true, false, DisplayName = "Multi-master without PPAF: fail over the write to West US after one East US refresh")]
        [DataRow(true, false, true, DisplayName = "PPAF: cancellation during the East US address refresh prevents a retry in West US")]
        [DataRow(false, true, true, DisplayName = "Multi-master: cancellation during the East US address refresh prevents a retry in West US")]
        [Timeout(10000)]
        public async Task NoPrimaryAfterRefresh_RespectsPartitionFailoverAsync(bool enablePartitionFailover, bool multiMaster, bool cancelOnRefresh)
        {
            using CancellationTokenSource caller = new CancellationTokenSource();
            SetupAccountAndCacheOperations(
                enablePartitionFailover,
                out string alternateRegion, out string globalEndpoint, out string alternateEndpoint,
                out string databaseName, out string containerName, out ResourceId containerRid,
                out Mock<IHttpHandler> http, out IReadOnlyList<string> ranges, out _,
                includePrimaryInFirstRegion: false, multiMaster: multiMaster,
                onFirstRegionForcedRefresh: cancelOnRefresh ? caller.Cancel : null);

            // West has a healthy replica set in every case; the account topology determines eligibility.
            MockSetupsHelper.SetupAddresses(http, ranges.First(), alternateEndpoint, alternateRegion, containerRid, out TransportAddressUri alternatePrimary);
            Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);
            MockSetupsHelper.SetupCreateItemResponse(transport, alternatePrimary);
            transport.Setup(t => t.Dispose());

            using CosmosClient client = new CosmosClient(globalEndpoint, Convert.ToBase64String(Guid.NewGuid().ToByteArray()), new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string> { Regions.EastUS, Regions.WestUS },
                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                EnablePartitionLevelCircuitBreaker = false,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(http.Object)),
                TransportClientHandlerFactory = _ => transport.Object,
            });
            Container container = client.GetContainer(databaseName, containerName);
            ToDoActivity item = new ToDoActivity { Id = "TestItem", Pk = "TestPk" };
            Task<ItemResponse<ToDoActivity>> write = container.CreateItemAsync(item, new Cosmos.PartitionKey(item.Pk), cancellationToken: caller.Token);

            bool expectRegionalRetry = !cancelOnRefresh && (enablePartitionFailover || multiMaster);
            if (cancelOnRefresh)
            {
                CosmosOperationCanceledException error = await Assert.ThrowsExceptionAsync<CosmosOperationCanceledException>(() => write);
                Assert.IsTrue(caller.IsCancellationRequested);
                Assert.AreEqual(caller.Token, error.CancellationToken);
            }
            else if (expectRegionalRetry)
            {
                ItemResponse<ToDoActivity> response = await write;
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                transport.Verify(t => t.InvokeResourceOperationAsync(alternatePrimary, It.IsAny<DocumentServiceRequest>()), Times.Once());
                if (multiMaster)
                {
                    // A successful Direct in-backoff fallback alone is not an outer 503 retry.
                    CollectionAssert.AreEqual(new[]
                    {
                        new RequestedRegion(Regions.EastUS, RequestedRegionReason.Initial),
                        new RequestedRegion(Regions.WestUS, RequestedRegionReason.RegionFailover),
                    }, response.Diagnostics.GetRequestedRegions().ToArray());
                }
            }
            else
            {
                CosmosException error = await Assert.ThrowsExceptionAsync<CosmosException>(() => write);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
                Assert.AreEqual(21015, error.SubStatusCode, "Customers must be able to identify a missing primary after address refresh.");
            }

            transport.Verify(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()),
                Times.Exactly(expectRegionalRetry ? 1 : 0));
            http.Verify(h => h.SendAsync(
                It.Is<HttpRequestMessage>(r => IsAddressLookup(r, "eastus") && !r.Headers.Contains(HttpConstants.HttpHeaders.ForceRefresh)),
                It.IsAny<CancellationToken>()), Times.Once());
            http.Verify(h => h.SendAsync(
                It.Is<HttpRequestMessage>(r => IsAddressLookup(r, "eastus") && r.Headers.Contains(HttpConstants.HttpHeaders.ForceRefresh)),
                It.IsAny<CancellationToken>()), Times.Once());
            http.Verify(h => h.SendAsync(
                It.Is<HttpRequestMessage>(r => IsAddressLookup(r, alternateRegion)),
                It.IsAny<CancellationToken>()), Times.Exactly(expectRegionalRetry ? 1 : 0));
        }

        private static bool IsAddressLookup(HttpRequestMessage request, string region)
        {
            return request.RequestUri.AbsolutePath.Trim('/') == "addresses" &&
                request.RequestUri.Host.EndsWith($"-{region}.documents.azure.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Test to validate that when the partition level failover is enabled with the preferred regions list is missing, then the client
        /// initialization should succeed without throwing any argument exception.
        /// </summary>
        [TestMethod]
        [DataRow(true, DisplayName = "Validate that when an explict availability strategy is provided, the same will be honored by bypassing the default one, when PPAF is enabled.")]
        [DataRow(false, DisplayName = "Validate that when no explict availability strategy is provided, a default availability strategy will be applied, when PPAF is enabled.")]
        public void CreateItemAsync_WithNoPreferredRegionsAndServiceUnavailable_ShouldNotThrowArgumentException(
            bool isExplictAvailabilityStrategyProvided)
        {
            TimeSpan explictAvailabilityStrategyThreshold = TimeSpan.FromMilliseconds(2000);
            TimeSpan explictAvailabilityStrategyThresholdStep = TimeSpan.FromMilliseconds(500);

            GlobalPartitionEndpointManagerTests.SetupAccountAndCacheOperations(
                shouldEnablePPAF: true,
                out string secondaryRegionNameForUri,
                out string globalEndpoint,
                out string secondaryRegionEndpiont,
                out string databaseName,
                out string containerName,
                out ResourceId containerResourceId,
                out Mock<IHttpHandler> mockHttpHandler,
                out IReadOnlyList<string> primaryRegionPartitionKeyRangeIds,
                out TransportAddressUri primaryRegionprimaryReplicaUri);

            Mock<TransportClient> mockTransport = new Mock<TransportClient>(MockBehavior.Strict);

            MockSetupsHelper.SetupServiceUnavailableException(
                mockTransport,
                primaryRegionprimaryReplicaUri);

            mockTransport.Setup(x => x.Dispose());

            // Partition key ranges are the same in both regions so the SDK
            // does not need to go the secondary to get the partition key ranges.
            // Only the addresses need to be mocked on the secondary
            MockSetupsHelper.SetupAddresses(
                mockHttpHandler: mockHttpHandler,
                partitionKeyRangeId: primaryRegionPartitionKeyRangeIds.First(),
                regionEndpoint: secondaryRegionEndpiont,
                regionName: secondaryRegionNameForUri,
                containerResourceId: containerResourceId,
                primaryReplicaUri: out TransportAddressUri secondaryRegionPrimaryReplicaUri);

            MockSetupsHelper.SetupCreateItemResponse(
                mockTransport,
                secondaryRegionPrimaryReplicaUri);

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
                TransportClientHandlerFactory = (original) => mockTransport.Object,
            };

            if (isExplictAvailabilityStrategyProvided)
            {
                cosmosClientOptions.AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                    threshold: explictAvailabilityStrategyThreshold,
                    thresholdStep: explictAvailabilityStrategyThresholdStep);
            }

            CosmosClient cosmosClient = new CosmosClient(
                globalEndpoint,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                cosmosClientOptions);

            Assert.IsNotNull(cosmosClient,
                message: "ApplicationPreferredRegions or ApplicationRegion is no longer mandatory fields, hence the client initialization should succeed.");

            Assert.IsNotNull(cosmosClient.DocumentClient.ConnectionPolicy.AvailabilityStrategy);

            CrossRegionHedgingAvailabilityStrategy crossRegionHedgingStrategy = (CrossRegionHedgingAvailabilityStrategy)cosmosClient.DocumentClient.ConnectionPolicy.AvailabilityStrategy;

            Assert.IsNotNull(crossRegionHedgingStrategy);

            if (isExplictAvailabilityStrategyProvided)
            {
                // Explict availability strategy values.
                Assert.AreEqual(explictAvailabilityStrategyThreshold, crossRegionHedgingStrategy.Threshold);
                Assert.AreEqual(explictAvailabilityStrategyThresholdStep, crossRegionHedgingStrategy.ThresholdStep);
            }
            else
            {
                // Default availability strategy values.
                Assert.AreEqual(TimeSpan.FromMilliseconds(1000), crossRegionHedgingStrategy.Threshold);
                Assert.AreEqual(TimeSpan.FromMilliseconds(500), crossRegionHedgingStrategy.ThresholdStep);
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task TestRequestTimeoutExceptionScenarioAsync()
        {
            GlobalPartitionEndpointManagerTests.SetupAccountAndCacheOperations(
                shouldEnablePPAF: true,
                out string secondaryRegionNameForUri,
                out string globalEndpoint,
                out string secondaryRegionEndpiont,
                out string databaseName,
                out string containerName,
                out ResourceId containerResourceId,
                out Mock<IHttpHandler> mockHttpHandler,
                out IReadOnlyList<string> primaryRegionPartitionKeyRangeIds,
                out TransportAddressUri primaryRegionprimaryReplicaUri);

            Mock<TransportClient> mockTransport = new Mock<TransportClient>(MockBehavior.Strict);

            MockSetupsHelper.SetupRequestTimeoutException(
                mockTransport,
                primaryRegionprimaryReplicaUri);

            // Partition key ranges are the same in both regions so the SDK
            // does not need to go the secondary to get the partition key ranges.
            // Only the addresses need to be mocked on the secondary
            MockSetupsHelper.SetupAddresses(
                mockHttpHandler: mockHttpHandler,
                partitionKeyRangeId: primaryRegionPartitionKeyRangeIds.First(),
                regionEndpoint: secondaryRegionEndpiont,
                regionName: secondaryRegionNameForUri,
                containerResourceId: containerResourceId,
                primaryReplicaUri: out TransportAddressUri secondaryRegionPrimaryReplicaUri);

            MockSetupsHelper.SetupCreateItemResponse(
                mockTransport,
                secondaryRegionPrimaryReplicaUri);

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                ApplicationPreferredRegions = new List<string>()
                {
                    Regions.EastUS,
                    Regions.WestUS
                },
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
                TransportClientHandlerFactory = (original) => mockTransport.Object,
            };

            using CosmosClient customClient = new CosmosClient(
                globalEndpoint,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                cosmosClientOptions);

            Container container = customClient.GetContainer(databaseName, containerName);

            ToDoActivity toDoActivity = new ToDoActivity()
            {
                Id = "TestItem",
                Pk = "TestPk"
            };

            // First create will fail because it is not certain if the payload was sent or not.
            try
            {
                await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));
                Assert.Fail("Should throw an exception");
            }
            catch (CosmosException ce) when (ce.StatusCode == HttpStatusCode.RequestTimeout)
            {
                Assert.IsNotNull(ce);
            }

            ItemResponse<ToDoActivity> response = await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            mockTransport.VerifyAll();
            mockHttpHandler.VerifyAll();

            // Clears all the setups. No network calls should be done on the next operation.
            mockHttpHandler.Reset();
            mockTransport.Reset();
            mockTransport.Setup(x => x.Dispose());

            MockSetupsHelper.SetupCreateItemResponse(
                mockTransport,
                secondaryRegionPrimaryReplicaUri);

            ToDoActivity toDoActivity2 = new ToDoActivity()
            {
                Id = "TestItem2",
                Pk = "TestPk"
            };

            response = await container.CreateItemAsync(toDoActivity2, new Cosmos.PartitionKey(toDoActivity2.Pk));
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        }

        [TestMethod]
        [Timeout(20000)]
        [Owner("dkunda")]
        [DataRow(false, null, DisplayName = "Scenario when PPAF is not disabled at client level and not set at the service level.")]
        [DataRow(false, true, DisplayName = "Scenario when PPAF is not disabled at client level and enabled at service level.")]
        [DataRow(false, false, DisplayName = "Scenario when PPAF is not disabled at client level and disabled at service level.")]
        [DataRow(true, null, DisplayName = "Scenario when PPAF is disabled at client level and not set at the service level.")]
        [DataRow(true, true, DisplayName = "Scenario when PPAF is disabled at client level and enabled at service level.")]
        [DataRow(true, false, DisplayName = "Scenario when PPAF is disabled at client level and disabled at service level.")]
        public async Task TestPPAFClientAndServerEnablementCombinationScenariosAsync(
            bool ppafDisabledFromClient,
            bool? ppafEnabledFromService)
        {
            try
            {
                GlobalPartitionEndpointManagerTests.SetupAccountAndCacheOperations(
                    shouldEnablePPAF: ppafEnabledFromService,
                    out string secondaryRegionNameForUri,
                    out string globalEndpoint,
                    out string secondaryRegionEndpiont,
                    out string databaseName,
                    out string containerName,
                    out ResourceId containerResourceId,
                    out Mock<IHttpHandler> mockHttpHandler,
                    out IReadOnlyList<string> primaryRegionPartitionKeyRangeIds,
                    out TransportAddressUri primaryRegionprimaryReplicaUri);

                Mock<TransportClient> mockTransport = new Mock<TransportClient>(MockBehavior.Strict);

                MockSetupsHelper.SetupServiceUnavailableException(
                    mockTransport,
                    primaryRegionprimaryReplicaUri);

                // Partition key ranges are the same in both regions so the SDK
                // does not need to go the secondary to get the partition key ranges.
                // Only the addresses need to be mocked on the secondary
                MockSetupsHelper.SetupAddresses(
                    mockHttpHandler: mockHttpHandler,
                    partitionKeyRangeId: primaryRegionPartitionKeyRangeIds.First(),
                    regionEndpoint: secondaryRegionEndpiont,
                    regionName: secondaryRegionNameForUri,
                    containerResourceId: containerResourceId,
                    primaryReplicaUri: out TransportAddressUri secondaryRegionPrimaryReplicaUri);

                MockSetupsHelper.SetupCreateItemResponse(
                    mockTransport,
                    secondaryRegionPrimaryReplicaUri);

                CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
                {
                    ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                    ApplicationPreferredRegions = new List<string>()
                    {
                        Regions.EastUS,
                        Regions.WestUS
                    },
                    HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
                    TransportClientHandlerFactory = (original) => mockTransport.Object,
                    DisablePartitionLevelFailover = ppafDisabledFromClient,
                };

                using CosmosClient customClient = new CosmosClient(
                        globalEndpoint,
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                        cosmosClientOptions);

                Container container = customClient.GetContainer(databaseName, containerName);

                ToDoActivity toDoActivity = new ToDoActivity()
                {
                    Id = "TestItem",
                    Pk = "TestPk"
                };

                if (!ppafDisabledFromClient && ppafEnabledFromService.HasValue && ppafEnabledFromService.Value)
                {
                    ItemResponse<ToDoActivity> response = await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));

                    Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                    Assert.IsTrue(response.Diagnostics.GetContactedRegions().Count > 1);

                    mockTransport.VerifyAll();
                    mockHttpHandler.VerifyAll();
                }
                else
                {
                    try
                    {
                        await container.CreateItemAsync(toDoActivity, new Cosmos.PartitionKey(toDoActivity.Pk));
                        Assert.Fail("Should throw an exception");
                    }
                    catch (CosmosException ce)
                    {
                        // Clears all the setups. No network calls should be done on the next operation.
                        Assert.IsNotNull(ce);
                        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ce.StatusCode);
                    }
                }

                mockHttpHandler.Reset();
                mockTransport.Reset();
                mockTransport.Setup(x => x.Dispose());
            }
            finally
            {
                // Reset the environment variable to avoid affecting other tests.
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelFailoverEnabled, null);
            }
        }

        private static void SetupAccountAndCacheOperations(
            bool? shouldEnablePPAF,
            out string secondaryRegionNameForUri,
            out string globalEndpoint,
            out string secondaryRegionEndpiont,
            out string databaseName,
            out string containerName,
            out ResourceId containerResourceId,
            out Mock<IHttpHandler> mockHttpHandler,
            out IReadOnlyList<string> primaryRegionPartitionKeyRangeIds,
            out TransportAddressUri primaryRegionprimaryReplicaUri,
            bool includePrimaryInFirstRegion = true,
            bool multiMaster = false,
            Action onFirstRegionForcedRefresh = null,
            [CallerMemberName] string accountName = nameof(GlobalPartitionEndpointManagerTests))
        {
            string primaryRegionNameForUri = "eastus";
            secondaryRegionNameForUri = "westus";
            globalEndpoint = $"https://{accountName}.documents.azure.com:443/";
            Uri globalEndpointUri = new Uri(globalEndpoint);
            string primaryRegionEndpoint = $"https://{accountName}-{primaryRegionNameForUri}.documents.azure.com";
            secondaryRegionEndpiont = $"https://{accountName}-{secondaryRegionNameForUri}.documents.azure.com";
            databaseName = "testDb";
            containerName = "testContainer";
            string containerRid = "ccZ1ANCszwk=";
            containerResourceId = ResourceId.Parse(containerRid);

            List<AccountRegion> writeRegion = new List<AccountRegion>()
            {
                new AccountRegion()
                {
                    Name = "East US",
                    Endpoint = $"{primaryRegionEndpoint}:443/"
                }
            };

            List<AccountRegion> readRegions = new List<AccountRegion>()
            {
                new AccountRegion()
                {
                    Name = "East US",
                    Endpoint = $"{primaryRegionEndpoint}:443/"
                },
                new AccountRegion()
                {
                    Name = "West US",
                    Endpoint = $"{secondaryRegionEndpiont}:443/"
                }
            };

            // Create a mock http handler to inject gateway responses.
            // MockBehavior.Strict ensures that only the mocked APIs get called
            mockHttpHandler = new Mock<IHttpHandler>(MockBehavior.Strict);
            MockSetupsHelper.SetupAccountProperties(
                mockHttpClientHandler: mockHttpHandler,
                endpoint: globalEndpointUri.ToString(),
                accountName: accountName,
                writeRegions: multiMaster ? readRegions : writeRegion,
                readRegions: readRegions,
                shouldEnablePPAF: shouldEnablePPAF,
                consistencyLevel: multiMaster ? Cosmos.ConsistencyLevel.Session : Cosmos.ConsistencyLevel.Strong);

            MockSetupsHelper.SetupContainerProperties(
                mockHttpHandler: mockHttpHandler,
                regionEndpoint: primaryRegionEndpoint,
                databaseName: databaseName,
                containerName: containerName,
                containerRid: containerRid);

            MockSetupsHelper.SetupPartitionKeyRanges(
                mockHttpHandler: mockHttpHandler,
                regionEndpoint: primaryRegionEndpoint,
                containerResourceId: containerResourceId,
                partitionKeyRangeIds: out primaryRegionPartitionKeyRangeIds);

            MockSetupsHelper.SetupAddresses(
                mockHttpHandler: mockHttpHandler,
                partitionKeyRangeId: primaryRegionPartitionKeyRangeIds.First(),
                regionEndpoint: primaryRegionEndpoint,
                regionName: primaryRegionNameForUri,
                containerResourceId: containerResourceId,
                primaryReplicaUri: out primaryRegionprimaryReplicaUri,
                includePrimary: includePrimaryInFirstRegion,
                onForcedRefresh: onFirstRegionForcedRefresh);
        }
    }
}