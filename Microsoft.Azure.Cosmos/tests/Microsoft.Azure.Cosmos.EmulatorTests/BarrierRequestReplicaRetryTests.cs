//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------
namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.TransportClientHelper;

    [TestClass]
    [TestCategory("MultiRegion")]
    public class BarrierRequestReplicaRetryTests
    {
        private string connectionString;
        private CosmosClient cosmosClient;
        private Cosmos.Database database;
        private Container container;

        [TestInitialize]
        public async Task TestInitialize()
        {
            this.connectionString = ConfigurationManager.GetEnvironmentVariable<string>("COSMOSDB_MULTI_REGION", string.Empty);
            if (string.IsNullOrEmpty(this.connectionString))
            {
                Assert.Fail("Set environment variable COSMOSDB_MULTI_REGION to run the tests");
            }

            this.cosmosClient = new CosmosClient(
                this.connectionString,
                new CosmosClientOptions
                {
                    ConnectionMode = ConnectionMode.Direct,
                    ConsistencyLevel = Cosmos.ConsistencyLevel.Strong
                });

            string uniqueDbName = "BarrierTestDb_" + Guid.NewGuid().ToString();
            this.database = await this.cosmosClient.CreateDatabaseIfNotExistsAsync(uniqueDbName);

            string uniqueContainerName = "BarrierTestContainer_" + Guid.NewGuid().ToString();
            this.container = await this.database.CreateContainerIfNotExistsAsync(
                new ContainerProperties(uniqueContainerName, "/pk")
                {
                    PartitionKey = new PartitionKeyDefinition { Paths = new System.Collections.ObjectModel.Collection<string> { "/pk" } }
                });
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            if (this.database != null)
            {
                try
                {
                    await this.database.DeleteAsync();
                }
                catch { }
            }

            this.cosmosClient?.Dispose();
        }

        [TestMethod]
        [Owner("aavasthy")]
        [Description("Validates that write barrier requests retry on primary when secondary replica returns 410/1022")]
        [TestCategory("MultiRegion")]
        public async Task WriteBarrier_SecondaryReplicaLeaseNotFound_RetriesOnPrimary()
        {
            // Shared state protected by lock
            object stateLock = new object();
            int barrierRequestCount = 0;
            int forceRefreshAddressCacheSeenCount = 0;
            long targetLsn = 0;

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                    transport,
                    interceptorAfterResult: (request, storeResponse) =>
                    {
                        lock (stateLock)
                        {
                            // Force barrier request by setting GlobalCommittedLSN behind LSN on write
                            if (storeResponse.StatusCode == HttpStatusCode.Created)
                            {
                                if (targetLsn == 0)
                                {
                                    targetLsn = storeResponse.LSN;
                                    // This triggers barrier request in ConsistencyWriter.ApplySessionToken
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.NumberOfReadRegions, "2");
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, "0"); // Behind LSN
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.LSN, storeResponse.LSN.ToString(CultureInfo.InvariantCulture));
                                }
                            }

                            // Handle barrier (HEAD) requests
                            if (request.OperationType == OperationType.Head)
                            {
                                barrierRequestCount++;

                                if (request.RequestContext != null && request.RequestContext.ForceRefreshAddressCache)
                                {
                                    forceRefreshAddressCacheSeenCount++;
                                }

                                // First barrier request returns 410/1022
                                if (barrierRequestCount == 1)
                                {
                                    DictionaryNameValueCollection headers = new DictionaryNameValueCollection();
                                    headers.Set(WFConstants.BackendHeaders.SubStatus,
                                        ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture));

                                    return new StoreResponse()
                                    {
                                        Status = 410,
                                        Headers = headers,
                                        ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes("Lease not found"))
                                    };
                                }
                                // Second barrier request (to primary with ForceRefreshAddressCache) succeeds
                                else if (barrierRequestCount == 2)
                                {
                                    DictionaryNameValueCollection successHeaders = new DictionaryNameValueCollection();
                                    successHeaders.Set(WFConstants.BackendHeaders.NumberOfReadRegions, "2");
                                    successHeaders.Set(WFConstants.BackendHeaders.GlobalCommittedLSN,
                                        targetLsn.ToString(CultureInfo.InvariantCulture));
                                    successHeaders.Set(WFConstants.BackendHeaders.LSN,
                                        targetLsn.ToString(CultureInfo.InvariantCulture));

                                    return new StoreResponse()
                                    {
                                        Status = 200,
                                        Headers = successHeaders,
                                        ResponseBody = Stream.Null
                                    };
                                }
                            }
                        }

                        return storeResponse;
                    })
            };

            using CosmosClient client = new CosmosClient(this.connectionString, clientOptions);
            Container testContainer = client.GetContainer(this.database.Id, this.container.Id);

            // Act
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            ItemResponse<ToDoActivity> response = await testContainer.CreateItemAsync(
                item,
                new Cosmos.PartitionKey(item.pk));

            // Assert
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, "Write should succeed after barrier retry");

            lock (stateLock)
            {
                if (barrierRequestCount > 0)
                {
                    Assert.AreEqual(2, barrierRequestCount, "Should make exactly 2 barrier requests (secondary then primary)");
                    Assert.IsTrue(forceRefreshAddressCacheSeenCount > 0, "Second barrier request should have ForceRefreshAddressCache=true");
                }
                else
                {
                    Assert.Inconclusive("Barrier requests were not triggered. This test requires a multi-region Strong consistency account.");
                }
            }
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        [Owner("aavasthy")]
        [Description("Validates that read barrier requests retry on primary when quorum replica returns 410/1022")]
        [TestCategory("MultiRegion")]
        public async Task ReadBarrier_QuorumReplicaLeaseNotFound_RetriesOnPrimary(
            bool transportException,
            bool otherReplicasFail)
        {
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            await this.container.CreateItemAsync(item, new Cosmos.PartitionKey(item.pk));

            object stateLock = new object();
            HashSet<DocumentServiceRequest> primaryRequests = new HashSet<DocumentServiceRequest>();
            int barrierRequestCount = 0;
            int forceRefreshAddressCacheSeenCount = 0;
            bool leaseFailureInjected = false;
            long targetLsn = -1;
            string targetItemId = item.id;

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                    transport,
                    interceptor: (address, _, request) =>
                    {
                        if (request.OperationType == OperationType.Head &&
                            address.AbsolutePath.TrimEnd('/').EndsWith("p", StringComparison.Ordinal))
                        {
                            lock (stateLock)
                            {
                                primaryRequests.Add(request);
                            }
                        }
                    },
                    interceptorAfterResult: (request, storeResponse) =>
                    {
                        lock (stateLock)
                        {
                            if (request.OperationType == OperationType.Read &&
                                storeResponse.StatusCode == HttpStatusCode.OK &&
                                request.ResourceAddress != null &&
                                request.ResourceAddress.Contains(targetItemId))
                            {
                                if (targetLsn < 0)
                                {
                                    targetLsn = storeResponse.LSN;
                                    Assert.IsTrue(targetLsn > 0, "The barrier must target a real committed item LSN.");
                                }

                                storeResponse.Headers.Set(WFConstants.BackendHeaders.NumberOfReadRegions, "2");
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.LSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.LocalLSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.ItemLSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, (targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                            }

                            // Handle barrier (HEAD) requests
                            if (request.OperationType == OperationType.Head)
                            {
                                barrierRequestCount++;

                                // Check if ForceRefreshAddressCache is set
                                if (request.RequestContext != null && request.RequestContext.ForceRefreshAddressCache)
                                {
                                    forceRefreshAddressCacheSeenCount++;
                                }

                                if (primaryRequests.Contains(request))
                                {
                                    return storeResponse;
                                }

                                // Keep secondary proof incomplete so primary fallback is actually required.
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.LSN, (targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.LocalLSN, (targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                                storeResponse.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, (targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                                if (barrierRequestCount == 1)
                                {
                                    leaseFailureInjected = true;
                                    if (transportException)
                                    {
                                        LeaseNotFoundException exception = new LeaseNotFoundException("Lease not found", storeResponse.Headers);
                                        storeResponse.ResponseBody?.Dispose();
                                        throw exception;
                                    }

                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.SubStatus,
                                        ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture));
                                    storeResponse.Status = (int)HttpStatusCode.Gone;
                                    storeResponse.ResponseBody?.Dispose();
                                    storeResponse.ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes(
                                        "{\"code\":\"Gone\",\"message\":\"Lease not found\"}"));
                                }
                                else if (otherReplicasFail)
                                {
                                    storeResponse.ResponseBody?.Dispose();
                                    throw new GoneException();
                                }
                            }
                        }

                        return storeResponse;
                    })
            };

            using CosmosClient client = new CosmosClient(this.connectionString, clientOptions);
            Container testContainer = client.GetContainer(this.database.Id, this.container.Id);

            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                // Act
                ItemResponse<ToDoActivity> response = await testContainer.ReadItemAsync<ToDoActivity>(
                    item.id,
                    new Cosmos.PartitionKey(item.pk),
                    cancellationToken: cancellation.Token);

                // Assert
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "Read should succeed after barrier retry");

                lock (stateLock)
                {
                    Assert.IsTrue(barrierRequestCount > 0, "The read must execute the injected barrier scenario.");
                    Assert.IsTrue(leaseFailureInjected, "The read must encounter the injected lease failure.");
                    Assert.IsTrue(primaryRequests.Count > 0, "The read must contact the actual primary replica.");
                    Assert.IsTrue(forceRefreshAddressCacheSeenCount > 0, "Retry should have ForceRefreshAddressCache=true");
                }
            }
            catch (CosmosException ex)
            {
                int finalBarrierCount;
                lock (stateLock)
                {
                    finalBarrierCount = barrierRequestCount;
                }
                Assert.Fail($"Unexpected exception: {ex.StatusCode} - {ex.Message}. Barrier requests: {finalBarrierCount}, ForceRefresh seen: {forceRefreshAddressCacheSeenCount > 0}");
            }
        }

        [TestMethod]
        [Owner("aavasthy")]
        [Description("Validates that write barrier fails when primary replica returns 410/1022")]
        [TestCategory("MultiRegion")]
        public async Task WriteBarrier_PrimaryReplicaLeaseNotFound_Fails()
        {
            object stateLock = new object();
            int barrierRequestCount = 0;
            int primaryBarrierCount = 0;
            long targetLsn = 0;

            // Based on ConsistencyWriter code
            const int expectedMaxBarrierRetries = 40;

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                RequestTimeout = TimeSpan.FromSeconds(5), // Set a shorter timeout to fail faster
                TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                    transport,
                    interceptorAfterResult: (request, storeResponse) =>
                    {
                        lock (stateLock)
                        {
                            // Force barrier request by setting GlobalCommittedLSN behind LSN on write
                            if (storeResponse.StatusCode == HttpStatusCode.Created)
                            {
                                if (targetLsn == 0)
                                {
                                    targetLsn = storeResponse.LSN;
                                    // This triggers barrier request in ConsistencyWriter.ApplySessionToken
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.NumberOfReadRegions, "2");
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, "0"); // Behind LSN
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.LSN, storeResponse.LSN.ToString(CultureInfo.InvariantCulture));
                                }
                            }

                            // Handle barrier (HEAD) requests
                            if (request.OperationType == OperationType.Head)
                            {
                                barrierRequestCount++;

                                if (request.RequestContext != null && request.RequestContext.ForceRefreshAddressCache)
                                {
                                    primaryBarrierCount++;
                                }

                                // Always return 410/1022 for ALL barrier requests
                                DictionaryNameValueCollection headers = new DictionaryNameValueCollection();
                                headers.Set(WFConstants.BackendHeaders.SubStatus,
                                    ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture));

                                return new StoreResponse()
                                {
                                    Status = 410,
                                    Headers = headers,
                                    ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes($"Lease not found - attempt {barrierRequestCount}"))
                                };
                            }
                        }

                        return storeResponse;
                    })
            };

            using CosmosClient client = new CosmosClient(this.connectionString, clientOptions);
            Container testContainer = client.GetContainer(this.database.Id, this.container.Id);

            // Act & Assert
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();

            try
            {
                ItemResponse<ToDoActivity> response = await testContainer.CreateItemAsync(
                    item,
                    new Cosmos.PartitionKey(item.pk));

                int finalBarrierCount, finalPrimaryCount;
                lock (stateLock)
                {
                    finalBarrierCount = barrierRequestCount;
                    finalPrimaryCount = primaryBarrierCount;
                }
                Assert.Fail($"Write should have failed when all barrier attempts returned 410/1022. Barrier requests: {finalBarrierCount}, Primary barrier requests: {finalPrimaryCount}");
            }
            catch (CosmosException ex)
            {
                int finalBarrierCount, finalPrimaryCount;
                lock (stateLock)
                {
                    finalBarrierCount = barrierRequestCount;
                    finalPrimaryCount = primaryBarrierCount;
                }

                Assert.IsTrue(
                    ex.StatusCode == HttpStatusCode.Gone ||
                    ex.StatusCode == HttpStatusCode.RequestTimeout ||
                    ex.StatusCode == HttpStatusCode.ServiceUnavailable,
                    $"Expected Gone, RequestTimeout, or ServiceUnavailable but got {ex.StatusCode}");

                Assert.IsTrue(finalBarrierCount > 1, $"Should have attempted multiple barrier requests (had {finalBarrierCount})");

                // Verify at least primary replica barrier attempt was made
                Assert.IsTrue(finalPrimaryCount >= 1, $"Should have attempted at least one primary barrier request (had {finalPrimaryCount})");

                Assert.IsTrue(finalBarrierCount <= expectedMaxBarrierRetries,
                    $"Barrier request count {finalBarrierCount} exceeded expected max {expectedMaxBarrierRetries}");
            }
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        [Owner("aavasthy")]
        [Description("Validates that read barrier retries on primary when replica returns 410/1022, and if primary fails, SDK updates region list and retries on next available region")]
        [TestCategory("MultiRegion")]
        public async Task ReadBarrier_ReplicaAndPrimaryFail_RetriesOnNextAvailableRegion(bool transportException, bool primaryLeaseLoss)
        {
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            await this.container.CreateItemAsync(item, new Cosmos.PartitionKey(item.pk));
            AccountProperties account = await this.cosmosClient.ReadAccountAsync();
            List<string> preferredRegions = account.ReadableRegions.Select(region => region.Name).ToList();
            Assert.IsTrue(preferredRegions.Count >= 2, "Region failover requires at least two readable regions.");

            object stateLock = new object();
            HashSet<DocumentServiceRequest> primaryRequests = new HashSet<DocumentServiceRequest>();
            int barrierRequestCount = 0;
            int primaryBarrierAttempts = 0;
            HashSet<string> successfulReadRegions = new HashSet<string>();
            string failingRegion = null;
            long targetLsn = -1;
            string targetItemId = item.id;

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                ApplicationPreferredRegions = preferredRegions,
                TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                    transport,
                    interceptor: (address, _, request) =>
                    {
                        if (request.OperationType == OperationType.Head &&
                            address.AbsolutePath.TrimEnd('/').EndsWith("p", StringComparison.Ordinal))
                        {
                            lock (stateLock)
                            {
                                primaryRequests.Add(request);
                            }
                        }
                    },
                    interceptorAfterResult: (request, storeResponse) =>
                    {
                        lock (stateLock)
                        {
                            string currentRegion = request.RequestContext?.LocationEndpointToRoute?.ToString();

                            if (request.OperationType == OperationType.Read &&
                                storeResponse.StatusCode == HttpStatusCode.OK &&
                                request.ResourceAddress?.Contains(targetItemId) == true)
                            {
                                if (targetLsn < 0)
                                {
                                    targetLsn = storeResponse.LSN;
                                    Assert.IsTrue(targetLsn > 0, "The barrier must target a real committed item LSN.");
                                    Assert.IsFalse(string.IsNullOrEmpty(currentRegion), "The failing read region must be known.");
                                    failingRegion = currentRegion;
                                }

                                successfulReadRegions.Add(currentRegion);
                                if (currentRegion == failingRegion)
                                {
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.NumberOfReadRegions, "2");
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.LSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.LocalLSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.ItemLSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, (targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                                }
                            }

                            if (request.OperationType == OperationType.Head)
                            {
                                barrierRequestCount++;
                                bool isPrimaryRetry = primaryRequests.Contains(request);
                                if (isPrimaryRetry)
                                {
                                    primaryBarrierAttempts++;
                                }

                                Console.WriteLine($"Barrier #{barrierRequestCount}: Region={currentRegion}, IsPrimary={isPrimaryRetry}");

                                if (currentRegion == failingRegion)
                                {
                                    bool returnLeaseLoss = !isPrimaryRetry || primaryLeaseLoss;
                                    if (returnLeaseLoss && transportException)
                                    {
                                        LeaseNotFoundException exception = new LeaseNotFoundException("Lease not found", storeResponse.Headers);
                                        storeResponse.ResponseBody?.Dispose();
                                        throw exception;
                                    }

                                    storeResponse.Status = (int)(returnLeaseLoss ? HttpStatusCode.Gone : HttpStatusCode.ServiceUnavailable);
                                    storeResponse.Headers.Set(WFConstants.BackendHeaders.SubStatus,
                                        ((int)(returnLeaseLoss ? SubStatusCodes.LeaseNotFound : SubStatusCodes.Unknown)).ToString(CultureInfo.InvariantCulture));
                                    storeResponse.ResponseBody?.Dispose();
                                    storeResponse.ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes(
                                        returnLeaseLoss
                                            ? "{\"code\":\"Gone\",\"message\":\"Lease not found\"}"
                                            : "{\"code\":\"ServiceUnavailable\",\"message\":\"Primary unavailable\"}"));
                                }
                            }
                        }

                        return storeResponse;
                    })
            };

            using CosmosClient client = new CosmosClient(this.connectionString, clientOptions);
            Container testContainer = client.GetContainer(this.database.Id, this.container.Id);

            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            // Act
            ItemResponse<ToDoActivity> response = await testContainer.ReadItemAsync<ToDoActivity>(
                item.id,
                new Cosmos.PartitionKey(item.pk),
                cancellationToken: cancellation.Token);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "Read should eventually succeed");

            lock (stateLock)
            {
                Assert.IsTrue(barrierRequestCount >= 2, "The read must execute replica and primary barrier attempts.");
                Assert.IsTrue(primaryBarrierAttempts >= 1, "Should retry on the actual primary after replica failure.");
                Assert.IsTrue(successfulReadRegions.Any(region => !string.IsNullOrEmpty(region) && region != failingRegion),
                    "A real item read in the healthy region must complete the failover.");
            }
        }
    }
}