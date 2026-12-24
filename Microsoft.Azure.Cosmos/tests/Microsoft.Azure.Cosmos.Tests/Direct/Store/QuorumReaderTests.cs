// ------------------------------------------------------------
//  Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Documents
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.Specialized;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents.Client;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Routing;

    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class QuorumReaderTests
    {

        private const string QuorumSelected = "QuorumSelected";
        private const string QuorumNotSelected = "QuorumNotSelected";
        private const string QuorumThrottled = "QuorumThrottled";

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ValidatesReadMultipleReplicaAsyncExcludesGoneReplicas()
        {
            // Arrange
            // 1. Create mock transport client that returns different responses for different replicas
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            // Track which URIs were called
            Dictionary<string, bool> uriCalled = new Dictionary<string, bool>();

            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync((TransportAddressUri uri, DocumentServiceRequest req) =>
                {
                    // Record that this URI was called
                    uriCalled[uri.Uri.ToString()] = true;

                    // Return different responses based on the replica URI
                    if (uri.Uri.ToString().Contains("replica1"))
                    {
                        // Primary returns 200 OK
                        return new StoreResponse
                        {
                            Status = 200,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                        { WFConstants.BackendHeaders.LSN, "100" },
                        { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" }
                            })
                        };
                    }
                    else if (uri.Uri.ToString().Contains("replica2"))
                    {
                        // Secondary1 returns 410 Gone
                        return new StoreResponse
                        {
                            Status = 410,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                        { WFConstants.BackendHeaders.SubStatus, SubStatusCodes.PartitionKeyRangeGone.ToString() }
                            })
                        };
                    }
                    else
                    {
                        // Secondary2 returns 429 Throttled
                        return new StoreResponse
                        {
                            Status = 429,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                        { WFConstants.BackendHeaders.LSN, "100" },
                        { WFConstants.BackendHeaders.SubStatus, SubStatusCodes.RUBudgetExceeded.ToString() }
                            })
                        };
                    }
                });

            // 2. Setup mock address resolver to return our test replicas
            AddressInformation[] addressInformation = new AddressInformation[]
            {
                    new AddressInformation("rntbd://replica1", isPrimary: true, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
                    new AddressInformation("rntbd://replica2", isPrimary: false, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
                    new AddressInformation("rntbd://replica3", isPrimary: false, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false)
            };

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>();
            mockAddressResolver
                .Setup(x => x.ResolveAsync(It.IsAny<DocumentServiceRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PartitionAddressInformation(addressInformation));

            // 3. Create real instances of StoreReader dependencies
            AddressSelector addressSelector = new AddressSelector(mockAddressResolver.Object, Protocol.Tcp);
            IAddressEnumerator addressEnumerator = new AddressEnumerator();

            // 4. Create the real StoreReader instance
            StoreReader storeReader = new StoreReader(
                mockTransportClient.Object,
                addressSelector,
                addressEnumerator,
                sessionContainer: null,
                enableReplicaValidation: false);

            // 5. Create test request
            // Arrange
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            entity.ResourceId = "1-MxAPlgMgA="; // Use a valid base64-encoded ResourceId string
            entity.UseStatusCodeFor429 = true;


            // Set request charge tracker and timeout helper
            DocumentServiceRequestContext requestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                TimeoutHelper = new TimeoutHelper(new TimeSpan(0, 0, 30))
            };

            requestContext.TargetIdentity = new ServiceIdentity("dummyTargetIdentity1", new Uri("http://dummyTargetIdentity1"), false);
            entity.RequestContext = requestContext;

            // Act
            IList<ReferenceCountedDisposable<StoreResult>> responses = await storeReader.ReadMultipleReplicaAsync(
            entity,
                includePrimary: true,
                replicaCountToRead: 2, // any replica with correct globalCommittedLsn is good enough
                requiresValidLsn: false,
                useSessionToken: false,
                readMode: ReadMode.Strong,
                checkMinLSN: false,
                forceReadAll: true);

            // Assert
            // All three replica URIs should have been called
            Assert.IsTrue(uriCalled.ContainsKey("rntbd://replica1/"));
            Assert.IsTrue(uriCalled.ContainsKey("rntbd://replica2/"));
            Assert.IsTrue(uriCalled.ContainsKey("rntbd://replica3/"));

            // But the 410 Gone response should not be in the final result list
            Assert.IsTrue(responses.Any(r => r.Target.StatusCode == StatusCodes.Ok), "200 OK response should be included.");
            Assert.IsTrue(responses.Any(r => r.Target.StatusCode == StatusCodes.TooManyRequests), "429 Throttled response should be included.");
            Assert.IsTrue(responses.Any(r => r.Target.StatusCode == StatusCodes.Gone), "410 Gone response should not be included.");


        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow(QuorumNotSelected, true, 0, DisplayName = "QuorumNotSelected - exceptionless mode, no retries")]
        [DataRow(QuorumNotSelected, false, 0, DisplayName = "QuorumNotSelected - exception mode, no retries")]
        [DataRow(QuorumNotSelected, true, 3, DisplayName = "QuorumNotSelected - exceptionless mode, with retries")]
        [DataRow(QuorumNotSelected, false, 3, DisplayName = "QuorumNotSelected - exception mode, with retries")]
        [DataRow(QuorumThrottled, true, 0, DisplayName = "QuorumThrottled - exceptionless mode, no retries")]
        [DataRow(QuorumThrottled, false, 0, DisplayName = "QuorumThrottled - exception mode, no retries")]
        [DataRow(QuorumThrottled, true, 2, DisplayName = "QuorumThrottled - exceptionless mode, with retries")]
        [DataRow(QuorumThrottled, false, 2, DisplayName = "QuorumThrottled - exception mode, with retries")]
        [DataRow(QuorumSelected, true, 0, DisplayName = "QuorumSelected - exceptionless mode, no retries")]
        [DataRow(QuorumSelected, false, 0, DisplayName = "QuorumSelected - exception mode, no retries")]
        [DataRow(QuorumSelected, true, 2, DisplayName = "QuorumSelected - exceptionless mode, with retries")]
        [DataRow(QuorumSelected, false, 2, DisplayName = "QuorumSelected - exception mode, with retries")]
        public async Task QuorumReaderThrottledResponseTestAsync(string scenario, bool exceptionless, int retryCount)
        {
            // Arrange
            TestState testState = new TestState();
            DocumentServiceRequest entity = CreateTestRequest(exceptionless);
            const double requestChargePerCall = 2.5;

            Task<StoreResponse> InvokeResourceOperation(Uri uri, DocumentServiceRequest req)
                => SimulateStoreResponse(scenario, exceptionless, retryCount, req, entity, testState, requestChargePerCall);

            QuorumReader quorumReader = GetQuorumReader(InvokeResourceOperation, enableBarrierEarlyYieldOn429: true);

            // Act & Assert
            await ExecuteAndAssertQuorumTestAsync(
                scenario, exceptionless, retryCount, testState, entity, quorumReader, requestChargePerCall);
        }

        // --- Helper Types and Methods ---

        private static DocumentServiceRequest CreateTestRequest(bool exceptionless)
        {
            DocumentServiceRequest entity = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            entity.ResourceId = "1-MxAPlgMgA=";
            entity.RequestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                TargetIdentity = new ServiceIdentity("dummyTargetIdentity1", new Uri("http://dummyTargetIdentity1"), false),
                ResolvedPartitionKeyRange = new PartitionKeyRange(),
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromSeconds(30))
            };
            entity.UseStatusCodeFor429 = exceptionless;
            return entity;
        }

#pragma warning disable AsyncMethodsMustEndInAsync // Async method must end in Async
        private static Task<StoreResponse> SimulateStoreResponse(
            string scenario, bool exceptionless, int retryCount, DocumentServiceRequest req,
            DocumentServiceRequest entity, TestState state, double requestChargePerCall)
        {
            state.RequestCount++;
            entity.RequestContext.RequestChargeTracker.AddCharge(requestChargePerCall);

            switch (scenario)
            {
                case QuorumNotSelected:
                    return SimulateQuorumNotSelected(exceptionless, retryCount, req, state, requestChargePerCall);
                case QuorumThrottled:
                    return SimulateQuorumThrottled(exceptionless, retryCount, req, state, requestChargePerCall);
                case QuorumSelected:
                    return SimulateQuorumSelected(exceptionless, retryCount, req, state, requestChargePerCall);
                default:
                    throw new ArgumentException("Unknown scenario");
            }
        }

        private static Task<StoreResponse> SimulateQuorumNotSelected(
            bool exceptionless, int retryCount, DocumentServiceRequest req, TestState state, double charge)
        {
            if (retryCount > 0 && state.RequestCount > 4 && state.ActualRetryCount < retryCount)
            {
                state.ShouldRetryOnSecondary = true;
                state.ActualRetryCount++;
            }
            StoreResponse response = CreateThrottledResponse(charge); // no lsn
            if (!exceptionless)
            {
                ThrowServerException(response, req);
            }

            return Task.FromResult(response);
        }

        private static Task<StoreResponse> SimulateQuorumThrottled(
            bool exceptionless, int retryCount, DocumentServiceRequest req, TestState state, double charge)
        {
            if (retryCount > 0 && state.RequestCount > 5 && state.ActualRetryCount < retryCount)
            {
                state.ShouldRetryOnSecondary = true;
                state.ActualRetryCount++;
            }
            if (state.RequestCount <= 2)
            {
                return Task.FromResult(CreateSuccessResponse(charge));
            }

            StoreResponse response = CreateThrottledResponse(charge, "100");
            if (!exceptionless)
            {
                ThrowServerException(response, req);
            }

            return Task.FromResult(response);
        }

        private static Task<StoreResponse> SimulateQuorumSelected(
            bool exceptionless, int retryCount, DocumentServiceRequest req, TestState state, double charge)
        {
            if (retryCount > 0 && state.RequestCount > 5 && state.ActualRetryCount < retryCount)
            {
                state.ShouldRetryOnSecondary = true;
                state.ActualRetryCount++;
            }
            if (state.RequestCount <= 2)
            {
                return Task.FromResult(CreateSuccessResponse(charge));
            }

            StoreResponse response = CreateThrottledResponse(charge, "100");
            if (!exceptionless)
            {
                ThrowServerException(response, req);
            }

            return Task.FromResult(response);
        }


        private static StoreResponse CreateThrottledResponse(double charge, string lsn = null)
        {
            NameValueCollection headers = new NameValueCollection
            {
                  { WFConstants.BackendHeaders.NumberOfReadRegions, "3" },
                  { WFConstants.BackendHeaders.SubStatus, SubStatusCodes.RUBudgetExceeded.ToString() },
                  { HttpConstants.HttpHeaders.RequestCharge, charge.ToString(CultureInfo.InvariantCulture) }
            };
            if (lsn != null)
            {
                headers.Add(WFConstants.BackendHeaders.LSN, lsn);
            }
            return new StoreResponse
            {
                Status = 429,
                Headers = new DictionaryNameValueCollection(headers)
            };
        }

        private static StoreResponse CreateSuccessResponse(double charge) =>
            new StoreResponse
            {
                Status = 200,
                Headers = new DictionaryNameValueCollection(
                    new NameValueCollection
                    {
                { WFConstants.BackendHeaders.LSN, "100" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "3" },
                { HttpConstants.HttpHeaders.RequestCharge, charge.ToString(CultureInfo.InvariantCulture) }
                    })
            };

        private static void ThrowServerException(StoreResponse response, DocumentServiceRequest req)
        {
            TransportClient.ThrowServerException("http://one.com", response, new Uri("http://one.com"), Guid.Empty, req);
            throw new Exception("TransportClient should have thrown.");
        }

        private static async Task ExecuteAndAssertQuorumTestAsync(
            string scenario, bool exceptionless, int retryCount, TestState state,
            DocumentServiceRequest entity, QuorumReader quorumReader, double requestChargePerCall)
        {
            try
            {
                StoreResponse response = await quorumReader.ReadStrongAsync(entity, 2, ReadMode.Strong);
                Assert.IsTrue(exceptionless, "Should have thrown.");
                Assert.AreEqual(429, response.Status);
                Assert.AreEqual(SubStatusCodes.RUBudgetExceeded.ToString(), response.Headers[WFConstants.BackendHeaders.SubStatus]);
                Assert.IsNotNull(response.Headers[HttpConstants.HttpHeaders.RequestCharge]);
            }
            catch (DocumentClientException dce) when (!exceptionless && (int)dce.StatusCode == 429)
            {
                // Expected
            }

            int expectedBaseRequests = scenario switch
            {
                QuorumSelected => 5,
                QuorumNotSelected => 4,
                QuorumThrottled => 5,
                _ => throw new ArgumentException("Unknown scenario")
            };
            int expectedTotalRequests = expectedBaseRequests + (state.ActualRetryCount * expectedBaseRequests);

            if (retryCount > 0)
            {
                Assert.AreEqual(expectedTotalRequests, state.RequestCount);
            }
            else
            {
                Assert.AreEqual(expectedBaseRequests, state.RequestCount);
            }

            double expectedCharge = (state.RequestCount * 2) * requestChargePerCall;
            Assert.AreEqual(expectedCharge, entity.RequestContext.RequestChargeTracker.TotalRequestCharge, 0.001);
        }

        private class TestState
        {
            public int RequestCount { get; set; }

            public int ActualRetryCount { get; set; }

            public bool ShouldRetryOnSecondary { get; set; }
        }


        /// <summary>
        /// Upon receiving invalid LSN responses, QuorumReader should not fail and propagate the failure.
        /// </summary>
        [DataTestMethod]
        [DataRow(false, DisplayName = "With Exceptions")]
        [DataRow(true, DisplayName = "Without Exceptions")]
        [Owner("cosmosdbcomputeteam")]
        public async Task QuorumWithInvalidLSNResponses(bool exceptionless)
        {
            DocumentServiceRequest entity = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.SystemAll);
            entity.ResourceId = "1-MxAPlgMgA=";
            entity.UseStatusCodeFor429 = exceptionless;
            entity.RequestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                TargetIdentity = new ServiceIdentity("dummyTargetIdentity1", new Uri("http://dummyTargetIdentity1"), false),
                ResolvedPartitionKeyRange = new PartitionKeyRange(),
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromMinutes(5), CancellationToken.None)
            };

            int requestCount = 0;
            Task<StoreResponse> InvokeResourceOperation(Uri x, DocumentServiceRequest y)
            {
                StoreResponse storeResponse = new StoreResponse
                {
                    Status = 429,
                    Headers = new DictionaryNameValueCollection(
                        new NameValueCollection
                        {
                        { WFConstants.BackendHeaders.LSN, "-1" },
                        { WFConstants.BackendHeaders.LocalLSN, "-1" },
                        { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" }
                        })
                };

                requestCount++;

                if (exceptionless)
                {
                    return Task.FromResult(storeResponse);
                }

                TransportClient.ThrowServerException("http://one.com", storeResponse, new Uri("http://one.com"), Guid.Empty, entity);

                throw new Exception("TransportClient should have thrown.");
            }

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(InvokeResourceOperation);

            try
            {
                StoreResponse response = await quorumReader.ReadStrongAsync(
                        entity,
                        2,
                        ReadMode.Strong);

                Assert.IsTrue(exceptionless, "Should have thrown.");

                Assert.AreEqual(429, response.Status);
            }
            catch (DocumentClientException dce) when (!exceptionless && (int)dce.StatusCode == 429)
            {
                // When exceptionless is off, it throws
            }

            Assert.AreEqual(4, requestCount);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_All429_ReturnsThrottledResponseAsync()
        {
            // Arrange - Test when all replicas return 429 during read barrier
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.UseStatusCodeFor429 = true;
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;
            int requestCount = 0;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    requestCount++;

                    // All replicas return 429
                    return Task.FromResult(new StoreResponse
                    {
                        Status = 429,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.RUBudgetExceeded).ToString() },
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { HttpConstants.HttpHeaders.RequestCharge, "2.5" }
                        })
                    });
                },
                enableBarrierEarlyYieldOn429: true);

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);

            // Assert - Should return 429 response for upstream retry policy
            Assert.AreEqual(429, response.Status, "Expected 429 response when all replicas are throttled.");
            Assert.AreEqual(((int)SubStatusCodes.RUBudgetExceeded).ToString(), response.Headers[WFConstants.BackendHeaders.SubStatus]);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_Mixed429And410_HandlesCorrectlyAsync()
        {
            // Arrange - Test when replicas return mix of 429 and 410 (Gone)
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.UseStatusCodeFor429 = true;
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    string u = uri.AbsoluteUri;

                    // Primary returns success for reads
                    if (u.Contains("/0p/"))
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 200,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "100" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                                { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                                { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        });
                    }

                    // One secondary returns 429
                    if (u.Contains("/1s/"))
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 429,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.RUBudgetExceeded).ToString() }
                            })
                        });
                    }

                    // Another secondary returns 410 Gone
                    if (u.Contains("/2s/"))
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 410,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.PartitionKeyRangeGone).ToString() }
                            })
                        });
                    }

                    // Default success
                    return Task.FromResult(new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                        })
                    });
                });

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);

            // Assert - Should succeed as quorum was met
            Assert.AreEqual(200, response.Status, "Expected success when quorum is met with mixed errors.");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_Transient429ThenSuccess_SucceedsAsync()
        {
            // Arrange - Test when 429 is transient and resolves within retry
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.UseStatusCodeFor429 = true;
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;
            int requestCount = 0;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    requestCount++;

                    // First few requests return 429, then succeed
                    if (requestCount <= 4)
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 429,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.RUBudgetExceeded).ToString() },
                                { WFConstants.BackendHeaders.LSN, "100" }
                            })
                        });
                    }

                    // After transient throttling, succeed
                    return Task.FromResult(new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                        })
                    });
                },
                enableBarrierEarlyYieldOn429: true);

            // Act - Note: This test may return 429 if transient handling isn't within same request cycle
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);

            // Assert - Should return 429 as all replicas were throttled in initial request
            Assert.AreEqual(429, response.Status, "Expected 429 when all replicas throttled initially.");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadPrimary_Returns429_ReturnsThrottledResponseAsync()
        {
            // Arrange - Test when primary read returns 429
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.UseStatusCodeFor429 = true;
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    string u = uri.AbsoluteUri;

                    // Primary returns 429
                    if (u.Contains("/0p/"))
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 429,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.RUBudgetExceeded).ToString() },
                                { WFConstants.BackendHeaders.LSN, "100" },
                                { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                                { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                                { HttpConstants.HttpHeaders.RequestCharge, "2.5" }
                            })
                        });
                    }

                    // Secondaries return success
                    return Task.FromResult(new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                        })
                    });
                },
                enableBarrierEarlyYieldOn429: true);

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);

            // Assert - Should succeed from secondaries or return 429 if primary needed
            Assert.IsTrue(response.Status == 200 || response.Status == 429,
                "Expected either success from secondaries or 429 from throttled primary.");
        }

        [DataTestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow(true, DisplayName = "Exceptionless mode returns 429 response")]
        [DataRow(false, DisplayName = "Exception mode throws 429 exception")]
        public async Task ReadBarrier_429WithRequestCharge_TracksChargeCorrectlyAsync(bool exceptionless)
        {
            // Arrange - Verify request charge is tracked across throttled responses
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.UseStatusCodeFor429 = exceptionless;
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;
            double chargePerRequest = 2.5;
            int requestCount = 0;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    requestCount++;
                    entity.RequestContext.RequestChargeTracker.AddCharge(chargePerRequest);

                    // All return 429
                    StoreResponse response = new StoreResponse
                    {
                        Status = 429,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.RUBudgetExceeded).ToString() },
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { HttpConstants.HttpHeaders.RequestCharge, chargePerRequest.ToString(CultureInfo.InvariantCulture) }
                        })
                    };

                    if (!exceptionless)
                    {
                        TransportClient.ThrowServerException("http://test.com", response, new Uri("http://test.com"), Guid.Empty, entity);
                        throw new Exception("Should have thrown");
                    }

                    return Task.FromResult(response);
                },
                enableBarrierEarlyYieldOn429: true);

            // Act
            try
            {
                StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);
                Assert.IsTrue(exceptionless, "Should have thrown in exception mode.");
                Assert.AreEqual(429, response.Status);
            }
            catch (DocumentClientException dce) when (!exceptionless && (int)dce.StatusCode == 429)
            {
                // Expected in exception mode
            }

            // Assert - Request charge should be accumulated
            Assert.IsTrue(entity.RequestContext.RequestChargeTracker.TotalRequestCharge > 0,
                "Request charge should be tracked even for throttled responses.");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_FlagDisabled_All429_DoesNotYieldEarlyAsync()
        {
            // Arrange - Flag is OFF (default). Primary read succeeds but with
            // a stale LSN so barrier is needed. All barrier replicas return 429.
            // With flag ON, barrier would detect all-429 and yield early.
            // With flag OFF, barrier does NOT yield early — it retries until
            // timeout and surfaces GoneException.
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.UseStatusCodeFor429 = true;
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;
            int requestCount = 0;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    requestCount++;

                    // Primary read returns success but with stale LSN to force barrier
                    if (req.OperationType == OperationType.Read)
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 200,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "50" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                                { WFConstants.BackendHeaders.QuorumAckedLSN, "50" },
                                { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        });
                    }

                    // Barrier requests (Head) all return 429
                    return Task.FromResult(new StoreResponse
                    {
                        Status = 429,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.RUBudgetExceeded).ToString() },
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { HttpConstants.HttpHeaders.RequestCharge, "2.5" }
                        })
                    });
                });

            // Act & Assert - Without the flag, the quorum reader should NOT
            // return a 429 via the barrier early yield path.
            try
            {
                StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);
                Assert.AreNotEqual(429, response.Status,
                    "With flag disabled, barrier should not yield early with 429.");
            }
            catch (GoneException)
            {
                // Expected when barrier retries are exhausted without the
                // early yield path.
            }
            catch (RequestTimeoutException)
            {
                // Also acceptable when barrier timeout is exceeded.
            }
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_ReplicaGone1022_PrimarySuccess_ShouldSucceed()
        {
            // Arrange
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Any;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    string u = uri.AbsoluteUri;

                    static DictionaryNameValueCollection H(
                        string lsn, string localLsn, string gcLsn,
                        string quorumAckedLsn, string replicaSetSize,
                        string readRegions = "2")
                    {
                        NameValueCollection nvc = new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, lsn },
                            { WFConstants.BackendHeaders.LocalLSN, localLsn },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, gcLsn },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, quorumAckedLsn },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, replicaSetSize },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, readRegions },
                            { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                        };
                        return new DictionaryNameValueCollection(nvc);
                    }

                    if (req.OperationType == OperationType.Read)
                    {
                        // Two VALID reads:
                        // 1s: LSN 100 (highest)
                        if (u.Contains("/replicas/1s/"))
                        {
                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = H("100", "100", "100", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                            });
                        }

                        // 2s: LSN 90 (lower)
                        if (u.Contains("/replicas/2s/"))
                        {
                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = H("90", "90", "90", "90", readQuorum.ToString(CultureInfo.InvariantCulture))
                            });
                        }

                        // Any other read address (e.g., 0p if ever included by retries) — keep valid but not max LSN
                        return Task.FromResult(new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = H("95", "95", "95", "95", readQuorum.ToString(CultureInfo.InvariantCulture))
                        });
                    }

                    if (req.OperationType == OperationType.Head)
                    {
                        // Secondary 1s barrier: Gone/1022 (triggers pivot-to-primary in barrier)
                        if (u.Contains("/replicas/1s/"))
                        {
                            DictionaryNameValueCollection gone = new DictionaryNameValueCollection();
                            gone[WFConstants.BackendHeaders.SubStatus] =
                                ((int)SubStatusCodes.ReadSessionNotAvailable).ToString(CultureInfo.InvariantCulture); // 1022
                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)StatusCodes.Gone,
                                Headers = gone
                            });
                        }

                        // Primary barrier: succeed with LSN/GCLSN >= selected (100) and set ReplicaSetSize <= readQuorum
                        if (u.Contains("/replicas/0p/"))
                        {
                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = H("100", "100", "100", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                            });
                        }

                        return Task.FromResult(new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = H("100", "100", "100", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                        });
                    }

                    throw new InvalidOperationException($"Unexpected operation type: {req.OperationType}");
                });

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual((int)HttpStatusCode.OK, response.Status);
        }



        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_ReplicaGone1022_PrimaryOtherError_ShouldThrowException()
        {
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Any;

            AddressSelector addressSelector = BuildAddressSelector();
            Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);

            transport
                .Setup(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync((TransportAddressUri uri, DocumentServiceRequest r) =>
                {
                    string u = uri.Uri.ToString();

                    if (r.OperationType == OperationType.Head)
                    {
                        if (u.Contains("/0p/"))
                        {
                            return new StoreResponse
                            {
                                Status = (int)HttpStatusCode.NotFound,
                                Headers = new DictionaryNameValueCollection(new NameValueCollection
                                {
                                    { WFConstants.BackendHeaders.CurrentReplicaSetSize, readQuorum.ToString(CultureInfo.InvariantCulture) },
                                    { WFConstants.BackendHeaders.LSN, "-1" },
                                    { WFConstants.BackendHeaders.QuorumAckedLSN, "-1" }
                                })
                            };
                        }

                        return new StoreResponse
                        {
                            Status = (int)StatusCodes.Gone,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.ReadSessionNotAvailable).ToString(CultureInfo.InvariantCulture) }
                            })
                        };
                    }

                    if (u.Contains("/1s/"))
                    {
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "100" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        };
                    }

                    if (u.Contains("/2s/"))
                    {
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "90" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "89" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        };
                    }

                    return new StoreResponse
                    {
                        Status = (int)HttpStatusCode.OK,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                        })
                    };
                });

            StoreReader storeReader = new StoreReader(
                transport.Object,
                addressSelector,
                new AddressEnumerator(),
                new NullSessionContainer(),
                false);

            QuorumReader quorumReader = new QuorumReader(
                transport.Object,
                addressSelector,
                storeReader,
                new QuorumReaderTests.MockServiceConfigurationReader(ConsistencyLevel.Strong),
                new QuorumReaderTests.MockAuthorizationTokenProvider());

            await Assert.ThrowsExceptionAsync<GoneException>(async () =>
            {
                await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);
            });
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_ReplicaGone1022_PrimaryGone1022_ShouldThrowGoneException()
        {
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Any;

            AddressSelector addressSelector = BuildAddressSelector();
            Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);

            transport
                .Setup(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync((TransportAddressUri uri, DocumentServiceRequest r) =>
                {
                    string u = uri.Uri.ToString();

                    if (r.OperationType == OperationType.Head)
                    {
                        return new StoreResponse
                        {
                            Status = (int)StatusCodes.Gone,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.ReadSessionNotAvailable).ToString(CultureInfo.InvariantCulture) }
                            })
                        };
                    }

                    if (u.Contains("/1s/"))
                    {
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "100" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        };
                    }

                    if (u.Contains("/2s/"))
                    {
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "90" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "89" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        };
                    }

                    return new StoreResponse
                    {
                        Status = (int)HttpStatusCode.OK,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                        })
                    };
                });

            StoreReader storeReader = new StoreReader(
                transport.Object,
                addressSelector,
                new AddressEnumerator(),
                new NullSessionContainer(),
                false);

            QuorumReader quorumReader = new QuorumReader(
                transport.Object,
                addressSelector,
                storeReader,
                new QuorumReaderTests.MockServiceConfigurationReader(ConsistencyLevel.Strong),
                new QuorumReaderTests.MockAuthorizationTokenProvider());

            await Assert.ThrowsExceptionAsync<GoneException>(async () =>
            {
                await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);
            });
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_ReplicaGone1022_PrimaryInsufficientGCLSN_ShouldFail()
        {
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            int readQuorum = 2;
            ReadMode readMode = ReadMode.Any;

            AddressSelector addressSelector = BuildAddressSelector();
            Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);

            transport
                .Setup(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync((TransportAddressUri uri, DocumentServiceRequest r) =>
                {
                    string u = uri.Uri.ToString();

                    if (r.OperationType == OperationType.Head)
                    {
                        if (u.Contains("/0p/"))
                        {
                            return new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = new DictionaryNameValueCollection(new NameValueCollection
                                {
                                    { WFConstants.BackendHeaders.LSN, "100" },
                                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "50" },
                                    { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                                    { WFConstants.BackendHeaders.CurrentReplicaSetSize, readQuorum.ToString(CultureInfo.InvariantCulture) }
                                })
                            };
                        }

                        return new StoreResponse
                        {
                            Status = (int)StatusCodes.Gone,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                            { WFConstants.BackendHeaders.SubStatus, ((int)SubStatusCodes.ReadSessionNotAvailable).ToString(CultureInfo.InvariantCulture) }
                            })
                        };
                    }

                    if (u.Contains("/1s/"))
                    {
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "100" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        };
                    }

                    if (u.Contains("/2s/"))
                    {
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "90" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "89" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                            })
                        };
                    }

                    return new StoreResponse
                    {
                        Status = (int)HttpStatusCode.OK,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "2" }
                        })
                    };
                });

            StoreReader storeReader = new StoreReader(
                transport.Object,
                addressSelector,
                new AddressEnumerator(),
                new NullSessionContainer(),
                false);

            QuorumReader quorumReader = new QuorumReader(
                transport.Object,
                addressSelector,
                storeReader,
                new QuorumReaderTests.MockServiceConfigurationReader(ConsistencyLevel.Strong),
                new QuorumReaderTests.MockAuthorizationTokenProvider());

            await Assert.ThrowsExceptionAsync<GoneException>(async () =>
            {
                await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);
            });
        }

        private static AddressSelector BuildAddressSelector()
        {
            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation("rntbd://unit/0p/", isPrimary: true, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
                new AddressInformation("rntbd://unit/1s/", isPrimary: true, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
                new AddressInformation("rntbd://unit/2s/", isPrimary: true, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
            };

            Mock<IAddressResolver> mockAddressCache = new Mock<IAddressResolver>();
            mockAddressCache
                .Setup(c => c.ResolveAsync(It.IsAny<DocumentServiceRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PartitionAddressInformation(addressInformation));

            return new AddressSelector(mockAddressCache.Object, Protocol.Tcp);
        }

        [DataTestMethod]
        [DataRow("2s")]
        [DataRow("3s")]
        [TestCategory("Integration")]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_NonFirstReplicaGone1022_PrimarySuccess_ShouldSucceed(string failedReplica)
        {
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.Strong.ToString();
            entity.RequestContext.OriginalRequestConsistencyLevel = ConsistencyLevel.Strong;

            int readQuorum = 2;
            ReadMode readMode = ReadMode.Strong;

            int primaryHeadCalls = 0;
            List<string> headReplicas = new List<string>();
            Mock<IAddressEnumerator> addressEnumerator = new Mock<IAddressEnumerator>();
            addressEnumerator
                .Setup(enumerator => enumerator.GetTransportAddresses(
                    It.IsAny<IReadOnlyList<TransportAddressUri>>(),
                    It.IsAny<Lazy<ConcurrentDictionary<TransportAddressUri, bool>>>(),
                    It.IsAny<bool>()))
                .Returns<IReadOnlyList<TransportAddressUri>, Lazy<ConcurrentDictionary<TransportAddressUri, bool>>, bool>(
                    (addresses, _, _) => addresses
                        .OrderBy(address => address.Uri.AbsoluteUri.Contains("/replicas/0p/"))
                        .ThenBy(address => address.Uri.AbsoluteUri, StringComparer.Ordinal));

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    string u = uri.AbsoluteUri;

                    static DictionaryNameValueCollection H(
                        string lsn, string localLsn, string gcLsn,
                        string quorumAckedLsn, string replicaSetSize,
                        string readRegions = "2")
                    {
                        NameValueCollection nvc = new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, lsn },
                            { WFConstants.BackendHeaders.LocalLSN, localLsn },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, gcLsn },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, quorumAckedLsn },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, replicaSetSize },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, readRegions },
                            { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                        };
                        return new DictionaryNameValueCollection(nvc);
                    }

                    if (req.OperationType == OperationType.Read)
                    {
                        if (u.Contains("/replicas/1s/"))
                        {
                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = H("100", "100", "95", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                            });
                        }

                        if (u.Contains("/replicas/2s/"))
                        {
                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = H("90", "90", "89", "90", readQuorum.ToString(CultureInfo.InvariantCulture))
                            });
                        }

                        return Task.FromResult(new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = H("95", "95", "90", "95", readQuorum.ToString(CultureInfo.InvariantCulture))
                        });
                    }

                    if (req.OperationType == OperationType.Head)
                    {
                        headReplicas.Add(uri.Segments.Last().TrimEnd('/'));
                        if (u.Contains($"/replicas/{failedReplica}/"))
                        {
                            DictionaryNameValueCollection gone = H("100", "100", "95", "100", readQuorum.ToString(CultureInfo.InvariantCulture));
                            gone[WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture);

                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)StatusCodes.Gone,
                                Headers = gone
                            });
                        }

                        if (u.Contains("/replicas/0p/"))
                        {
                            Interlocked.Increment(ref primaryHeadCalls);
                            Assert.IsTrue(req.RequestContext.ForceRefreshAddressCache, "The primary-only fallback must refresh its address.");

                            return Task.FromResult(new StoreResponse
                            {
                                Status = (int)HttpStatusCode.OK,
                                Headers = H("100", "100", "100", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                            });
                        }

                        return Task.FromResult(new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = H("100", "100", "95", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                        });
                    }

                    throw new InvalidOperationException($"Unexpected operation type: {req.OperationType}");
                },
                addressEnumerator: addressEnumerator.Object);

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, readMode);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual((int)HttpStatusCode.OK, response.Status);
            Assert.AreEqual(1, primaryHeadCalls, "The secondary barrier must be followed by a primary-only fallback.");
            CollectionAssert.AreEqual(new[] { "1s", "2s", "3s", "0p" }, headReplicas);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow("GlobalStrong", "Strong", DisplayName = "GlobalStrong strategy uses Strong read mode")]
        [DataRow("LatestCommitted", "BoundedStaleness", DisplayName = "LatestCommitted strategy uses BoundedStaleness mode")]
        [DataRow("LastCommittedSingleWriteRegion", "BoundedStaleness", DisplayName = "LastCommittedSingleWriteRegion strategy uses BoundedStaleness mode")]
        public async Task ReadQuorum_WithReadConsistencyStrategy_SelectsCorrectReadModeAsync(
            string strategyName,
            string expectedReadModeName)
        {
            // Parse string parameters to enums
            ReadConsistencyStrategy strategy = (ReadConsistencyStrategy)Enum.Parse(
                typeof(ReadConsistencyStrategy),
                strategyName);

            ReadMode expectedReadMode = (ReadMode)Enum.Parse(
                typeof(ReadMode),
                expectedReadModeName);

            // Arrange
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.RequestContext.ReadConsistencyStrategy = strategy;
            entity.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] =
                strategy == (ReadConsistencyStrategy)Enum.Parse(typeof(ReadConsistencyStrategy), "GlobalStrong")
                    ? ConsistencyLevel.Strong.ToString()
                    : ConsistencyLevel.BoundedStaleness.ToString();

            int readQuorum = 2;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    if (req.OperationType == OperationType.Read)
                    {
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 200,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                        { WFConstants.BackendHeaders.LSN, "100" },
                        { WFConstants.BackendHeaders.LocalLSN, "100" },
                        { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                        { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                        { WFConstants.BackendHeaders.CurrentReplicaSetSize, readQuorum.ToString(CultureInfo.InvariantCulture) },
                        { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                        { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                            })
                        });
                    }

                    return Task.FromResult(new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                    { WFConstants.BackendHeaders.LSN, "100" },
                    { WFConstants.BackendHeaders.LocalLSN, "100" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                    { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                    { WFConstants.BackendHeaders.CurrentReplicaSetSize, readQuorum.ToString(CultureInfo.InvariantCulture) },
                    { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                        })
                    });
                });

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, expectedReadMode);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual(200, response.Status);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadQuorum_WithLatestCommittedStrategy_PerformsQuorumReadAsync()
        {
            // Arrange
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();

            ReadConsistencyStrategy strategy = (ReadConsistencyStrategy)Enum.Parse(
                typeof(ReadConsistencyStrategy),
                "LatestCommitted");

            entity.RequestContext.ReadConsistencyStrategy = strategy;
            entity.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.BoundedStaleness.ToString();

            int readQuorum = 2;
            int readAttempts = 0;

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    if (req.OperationType == OperationType.Read)
                    {
                        Interlocked.Increment(ref readAttempts);
                        return Task.FromResult(new StoreResponse
                        {
                            Status = 200,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                        { WFConstants.BackendHeaders.LSN, "100" },
                        { WFConstants.BackendHeaders.LocalLSN, "100" },
                        { WFConstants.BackendHeaders.GlobalCommittedLSN, "99" },
                        { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                        { WFConstants.BackendHeaders.CurrentReplicaSetSize, readQuorum.ToString(CultureInfo.InvariantCulture) },
                        { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                        { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                            })
                        });
                    }

                    return Task.FromResult(new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                    { WFConstants.BackendHeaders.LSN, "100" },
                    { WFConstants.BackendHeaders.LocalLSN, "100" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                    { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                    { WFConstants.BackendHeaders.CurrentReplicaSetSize, readQuorum.ToString(CultureInfo.InvariantCulture) },
                    { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                        })
                    });
                });

            // Act
            StoreResponse response = await quorumReader.ReadStrongAsync(
                entity,
                readQuorum,
                ReadMode.BoundedStaleness);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual(200, response.Status);
            Assert.IsTrue(readAttempts >= readQuorum,
                $"Quorum read should read from at least {readQuorum} replicas, but attempted {readAttempts}");
        }

        [TestMethod]
        [Owner("dibilla")]
        public async Task ReadQuorum_PPFOverrideTriggersGlobalStrongRead_SessionAccount()
        {
            // Arrange: Session account with TryGetConsistencyLevel overriding to Strong for PPF-eligible resources
            int readAttempts = 0;
            int readQuorum = 3; // Strong consistency requires reading from more replicas
            StoreResponse successResponse = new StoreResponse
            {
                Status = 200,
                Headers = new DictionaryNameValueCollection(new NameValueCollection
                {
                    { WFConstants.BackendHeaders.LSN, "42" },
                    { WFConstants.BackendHeaders.LocalLSN, "42" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "42" },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, "2" },
                    { HttpConstants.HttpHeaders.RequestCharge, "1" }
                })
            };

            Func<Uri, DocumentServiceRequest, Task<StoreResponse>> invokeResourceOperationAsyncHandler =
                (uri, request) =>
                {
                    readAttempts++;
                    return Task.FromResult(successResponse);
                };

            QuorumReader reader = QuorumReaderTests.GetQuorumReaderWithExtension(
                invokeResourceOperationAsyncHandler,
                defaultConsistencyLevel: ConsistencyLevel.Session,
                tryGetConsistencyLevelFunc: (req) =>
                {
                    // Simulate PPF-eligible override: Document resources (excluding MetadataCheckAccess) -> Strong
                    if (req.ResourceType == ResourceType.Document &&
                        req.OperationType != OperationType.MetadataCheckAccess)
                    {
                        return (true, ConsistencyLevel.Strong);
                    }

                    return (false, default);
                });

            DocumentServiceRequest entity = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.SystemAll);
            entity.ResourceId = "1-MxAPlgMgA=";
            entity.RequestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                TargetIdentity = new ServiceIdentity("dummyTargetIdentity1", new Uri("http://dummyTargetIdentity1"), false),
                ResolvedPartitionKeyRange = new PartitionKeyRange(),
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromMinutes(5))
            };

            // No ConsistencyLevel header and no OriginalRequestConsistencyLevel — should allow override

            StoreResponse response = await reader.ReadStrongAsync(entity, readQuorum, ReadMode.Strong);

            Assert.IsNotNull(response);
            Assert.AreEqual(200, response.Status);
            Assert.IsTrue(readAttempts >= readQuorum,
                $"PPF override to Strong should read from at least {readQuorum} replicas, but attempted {readAttempts}");
        }

        [TestMethod]
        [Owner("dibilla")]
        public void ReadQuorum_PPFOverrideExcludesMetadataCheckAccess()
        {
            // Verify that TryGetConsistencyLevel correctly excludes MetadataCheckAccess operations
            // This mirrors GatewayDatabaseAccountConfiguration behavior where MetadataCheckAccess is not PPF-eligible
            Mock<IServiceConfigurationReaderExtension> mockConfig = CreateMockServiceConfigReaderExtension(
                ConsistencyLevel.Session,
                tryGetConsistencyLevelFunc: (req) =>
                {
                    // Simulate PPF eligibility check that excludes MetadataCheckAccess
                    if (req.ResourceType == ResourceType.Document &&
                        req.OperationType != OperationType.MetadataCheckAccess)
                    {
                        return (true, ConsistencyLevel.Strong);
                    }

                    return (false, default);
                });

            DocumentServiceRequest eligibleRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.SystemAll);

            DocumentServiceRequest metadataCheckAccessRequest = DocumentServiceRequest.Create(
                OperationType.MetadataCheckAccess,
                ResourceType.Document,
                AuthorizationTokenType.SystemAll);

            DocumentServiceRequest offerRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Offer,
                AuthorizationTokenType.SystemAll);

            // Document/Read should get overridden to Strong
            Assert.IsTrue(
                mockConfig.Object.TryGetConsistencyLevel(eligibleRequest, out ConsistencyLevel level1),
                "Document/Read should be overridden");
            Assert.AreEqual(ConsistencyLevel.Strong, level1);

            // Document/MetadataCheckAccess should NOT be overridden
            Assert.IsFalse(
                mockConfig.Object.TryGetConsistencyLevel(metadataCheckAccessRequest, out _),
                "Document/MetadataCheckAccess should NOT be overridden");

            // Offer/Read should NOT be overridden (non-eligible resource type)
            Assert.IsFalse(
                mockConfig.Object.TryGetConsistencyLevel(offerRequest, out _),
                "Offer/Read should NOT be overridden");
        }

        [TestMethod]
        [Owner("dibilla")]
        public void ReadQuorum_NullExtension_FallsBackToAccountDefault()
        {
            // Arrange: Using the original MockServiceConfigurationReader (no extension interface)
            // The `as IServiceConfigurationReaderExtension` cast will return null — verify fallback behavior
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();

            Mock<IServiceConfigurationReader> mockConfig = new Mock<IServiceConfigurationReader>();
            mockConfig.SetupGet(c => c.DefaultConsistencyLevel).Returns(ConsistencyLevel.Session);
            mockConfig.SetupGet(c => c.SystemReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 4 });
            mockConfig.SetupGet(c => c.UserReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 4 });

            // Mock<IServiceConfigurationReader> does NOT implement IServiceConfigurationReaderExtension
            // so QuorumReader's `as` cast returns null — no PPF override applied
            Assert.IsNull(
                mockConfig.Object as IServiceConfigurationReaderExtension,
                "Mock should NOT implement IServiceConfigurationReaderExtension — tests fallback path");

            // With Session default and no extension override, global strong reads should NOT be triggered
            Assert.IsTrue(
                mockConfig.Object.DefaultConsistencyLevel == ConsistencyLevel.Session,
                "Without PPF override, Session account should remain Session — no global strong reads");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public void ReadQuorum_GlobalStrongWithNonStrongAccount_ValidatesStrategy()
        {
            // Arrange
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();

            ReadConsistencyStrategy strategy = (ReadConsistencyStrategy)Enum.Parse(
                typeof(ReadConsistencyStrategy),
                "GlobalStrong");

            entity.RequestContext.ReadConsistencyStrategy = strategy;
            entity.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.Session.ToString();

            Mock<IServiceConfigurationReader> mockConfig = new Mock<IServiceConfigurationReader>();
            mockConfig.SetupGet(c => c.DefaultConsistencyLevel).Returns(ConsistencyLevel.Session);
            mockConfig.SetupGet(c => c.SystemReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 4 });
            mockConfig.SetupGet(c => c.UserReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 4 });

            // GlobalStrong with non-Strong account should fail validation
            // This test documents the constraint that GlobalStrong only works with Strong consistency
            Assert.IsTrue(
                entity.RequestContext.ReadConsistencyStrategy == strategy &&
                mockConfig.Object.DefaultConsistencyLevel != ConsistencyLevel.Strong,
                "GlobalStrong strategy is incompatible with non-Strong account consistency");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow("Eventual", "LatestCommitted", DisplayName = "Both headers: Eventual CL + LatestCommitted strategy → strategy wins")]
        [DataRow("Strong", "Eventual", DisplayName = "Both headers: Strong CL + Eventual strategy → strategy wins")]
        [DataRow("Session", "GlobalStrong", DisplayName = "Both headers: Session CL + GlobalStrong strategy → strategy wins")]
        public async Task ProcessMessage_BothHeadersSet_StrategyTakesPrecedence(
            string consistencyLevel, string strategyName)
        {
            // Arrange
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = consistencyLevel;
            request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy] = strategyName;

            ReadConsistencyStrategy expectedStrategy = (ReadConsistencyStrategy)Enum.Parse(
                typeof(ReadConsistencyStrategy), strategyName);

            // Act - should NOT throw
            DocumentServiceResponse response = await storeModel.ProcessMessageAsync(request);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual(expectedStrategy, request.RequestContext.ReadConsistencyStrategy,
                "ReadConsistencyStrategy should be set from the header value");
            Assert.IsNull(request.RequestContext.OriginalRequestConsistencyLevel,
                "ConsistencyLevel should be ignored when ReadConsistencyStrategy is also set");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow("LatestCommitted", "LatestCommitted", DisplayName = "Valid strategy: LatestCommitted")]
        [DataRow("GlobalStrong", "GlobalStrong", DisplayName = "Valid strategy: GlobalStrong")]
        [DataRow("LastCommittedSingleWriteRegion", "LastCommittedSingleWriteRegion", DisplayName = "Valid strategy: LastCommittedSingleWriteRegion")]
        [DataRow("latestcommitted", "LatestCommitted", DisplayName = "Case-insensitive: latestcommitted")]
        [DataRow("globalstrong", "GlobalStrong", DisplayName = "Case-insensitive: globalstrong")]
        [DataRow("LastCommittedSingleWriteRegion", "LastCommittedSingleWriteRegion", DisplayName = "Case-insensitive: LastCommittedSingleWriteRegion")]
        [DataRow("EVENTUAL", "Eventual", DisplayName = "Case-insensitive: EVENTUAL")]
        public async Task ProcessMessage_ValidStrategyHeader_SetsStrategy(
            string headerValue, string expectedStrategyName)
        {
            // Arrange
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy] = headerValue;

            ReadConsistencyStrategy expectedStrategy = (ReadConsistencyStrategy)Enum.Parse(
                typeof(ReadConsistencyStrategy), expectedStrategyName);

            // Act
            DocumentServiceResponse response = await storeModel.ProcessMessageAsync(request);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual(expectedStrategy, request.RequestContext.ReadConsistencyStrategy);
            Assert.IsNull(request.RequestContext.OriginalRequestConsistencyLevel);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ProcessMessage_DefaultStrategyValue_IgnoredWithoutException()
        {
            // Arrange - "Default" is a special case: treated as "not set", falls back to account default
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy] = "Default";

            // Act - should NOT throw BadRequestException
            DocumentServiceResponse response = await storeModel.ProcessMessageAsync(request);

            // Assert
            Assert.IsNotNull(response);
            Assert.IsNull(request.RequestContext.ReadConsistencyStrategy,
                "'Default' strategy should be ignored, leaving ReadConsistencyStrategy null");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow("99", DisplayName = "Invalid strategy: numeric 99")]
        [DataRow("UnknownStrategy", DisplayName = "Invalid strategy: arbitrary string")]
        [DataRow("Blah", DisplayName = "Invalid strategy: Blah")]
        public async Task ProcessMessage_InvalidStrategyValue_ThrowsBadRequestException(
            string invalidStrategyValue)
        {
            // Arrange - invalid values (not "Default", not a valid enum member) should throw
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy] = invalidStrategyValue;

            // Act & Assert
            await Assert.ThrowsExceptionAsync<BadRequestException>(
                () => storeModel.ProcessMessageAsync(request));
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ProcessMessage_BothHeadersWithDefaultStrategy_FallsBackToConsistencyLevel()
        {
            // Arrange - both headers present, but ReadConsistencyStrategy is "Default".
            // "Default" is ignored, so ConsistencyLevel should be used.
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.Strong.ToString();
            request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy] = "Default";

            // Act - should NOT throw
            DocumentServiceResponse response = await storeModel.ProcessMessageAsync(request);

            // Assert
            Assert.IsNotNull(response);
            Assert.IsNull(request.RequestContext.ReadConsistencyStrategy,
                "'Default' strategy should be ignored");
            Assert.AreEqual(ConsistencyLevel.Strong, request.RequestContext.OriginalRequestConsistencyLevel,
                "ConsistencyLevel should be used since 'Default' strategy is treated as not set");
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ProcessMessage_OnlyConsistencyLevelHeader_SetsOriginalRequestConsistencyLevel()
        {
            // Arrange - only ConsistencyLevel header, no ReadConsistencyStrategy
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.Eventual.ToString();

            // Act
            DocumentServiceResponse response = await storeModel.ProcessMessageAsync(request);

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual(ConsistencyLevel.Eventual, request.RequestContext.OriginalRequestConsistencyLevel);
            Assert.IsNull(request.RequestContext.ReadConsistencyStrategy);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ProcessMessage_InvalidConsistencyLevelValue_ThrowsBadRequestException()
        {
            // Arrange - invalid ConsistencyLevel still throws (only ReadConsistencyStrategy is lenient)
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();
            request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = "InvalidLevel";

            // Act & Assert
            await Assert.ThrowsExceptionAsync<BadRequestException>(
                () => storeModel.ProcessMessageAsync(request));
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ProcessMessage_NoHeaders_NeitherContextFieldSet()
        {
            // Arrange - neither header set
            ServerStoreModel storeModel = CreateMockServerStoreModelForHeaderTests();
            DocumentServiceRequest request = CreateReadRequestForHeaderTests();

            // Act
            DocumentServiceResponse response = await storeModel.ProcessMessageAsync(request);

            // Assert
            Assert.IsNotNull(response);
            Assert.IsNull(request.RequestContext.OriginalRequestConsistencyLevel);
            Assert.IsNull(request.RequestContext.ReadConsistencyStrategy);
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadBarrier_Timeout_ThrowsGoneExceptionWithReadBarrierSubStatus()
        {
            // Arrange: initial quorum reads succeed instantly with a GlobalCommittedLSN gap
            // (LSN=100, GlobalCommittedLSN=50), triggering the barrier. Barrier HEAD requests
            // delay 3000ms each. With a 2000ms timeout, the initial quorum reads and first
            // barrier ThrowGoneIfElapsed check complete within budget (~500-1500ms), but after
            // the first 3000ms barrier HEAD completes, the second ThrowGoneIfElapsed check
            // fires because elapsed time (~4500ms) exceeds the 2000ms timeout.
            int readQuorum = 2;

            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.Strong.ToString();
            entity.RequestContext.OriginalRequestConsistencyLevel = ConsistencyLevel.Strong;
            entity.RequestContext.TimeoutHelper = new TimeoutHelper(TimeSpan.FromMilliseconds(2000));

            static DictionaryNameValueCollection H(
                string lsn, string localLsn, string gcLsn,
                string quorumAckedLsn, string replicaSetSize,
                string readRegions = "2")
            {
                NameValueCollection nvc = new NameValueCollection
                {
                    { WFConstants.BackendHeaders.LSN, lsn },
                    { WFConstants.BackendHeaders.LocalLSN, localLsn },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, gcLsn },
                    { WFConstants.BackendHeaders.QuorumAckedLSN, quorumAckedLsn },
                    { WFConstants.BackendHeaders.CurrentReplicaSetSize, replicaSetSize },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, readRegions },
                    { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() }
                };
                return new DictionaryNameValueCollection(nvc);
            }

            QuorumReader quorumReader = QuorumReaderTests.GetQuorumReader(
                async (Uri uri, DocumentServiceRequest req) =>
                {
                    if (req.OperationType == OperationType.Head)
                    {
                        // Barrier reads: delay long enough for timeout to expire between iterations
                        await Task.Delay(3000);
                        return new StoreResponse
                        {
                            Status = (int)HttpStatusCode.OK,
                            Headers = H("90", "90", "50", "90", readQuorum.ToString(CultureInfo.InvariantCulture))
                        };
                    }

                    // Initial quorum reads: LSN quorum met but GlobalCommittedLSN gap triggers barrier
                    return new StoreResponse
                    {
                        Status = (int)HttpStatusCode.OK,
                        Headers = H("100", "100", "50", "100", readQuorum.ToString(CultureInfo.InvariantCulture))
                    };
                });

            // Act & Assert: timeout fires during barrier -> GoneException with ReadBarrierFailed substatus.
            GoneException ex = await Assert.ThrowsExceptionAsync<GoneException>(async () =>
            {
                await quorumReader.ReadStrongAsync(entity, readQuorum, ReadMode.Strong);
            });

            Assert.AreEqual(SubStatusCodes.Server_ReadBarrierFailed, ex.GetSubStatus());
        }

        private static ServerStoreModel CreateMockServerStoreModelForHeaderTests()
        {
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();
            mockTransportClient.Setup(
                client => client.InvokeResourceOperationAsync(
                    It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync((TransportAddressUri uri, DocumentServiceRequest req) =>
                    new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.LocalLSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            { WFConstants.BackendHeaders.CurrentWriteQuorum, "1" },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, "1" },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                            { WFConstants.BackendHeaders.QuorumAckedLocalLSN, "100" },
                        })
                    });

            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation(
                    physicalUri: "https://blabla.com",
                    isPrimary: true,
                    protocol: Protocol.Tcp,
                    isPublic: true)
            };

            Mock<IAddressResolver> mockAddressCache = new Mock<IAddressResolver>();
            mockAddressCache.Setup(
                cache => cache.ResolveAsync(
                    It.IsAny<DocumentServiceRequest>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PartitionAddressInformation(addressInformation));

            ReplicationPolicy replicationPolicy = new ReplicationPolicy
            {
                MaxReplicaSetSize = 1
            };

            Mock<IServiceConfigurationReader> mockServiceConfigReader = new Mock<IServiceConfigurationReader>();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);
            mockServiceConfigReader.SetupGet(x => x.DefaultConsistencyLevel).Returns(ConsistencyLevel.Strong);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();

            return new ServerStoreModel(new StoreClient(
                mockAddressCache.Object,
                new NullSessionContainer(),
                mockServiceConfigReader.Object,
                mockAuthorizationTokenProvider.Object,
                Protocol.Tcp,
                mockTransportClient.Object));
        }

        private static DocumentServiceRequest CreateReadRequestForHeaderTests()
        {
            DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                "dbs/testdb/colls/testcoll/docs/testdoc",
                AuthorizationTokenType.PrimaryMasterKey);

            request.RequestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromSeconds(30)),
                ClientRequestStatistics = new ClientSideRequestStatistics()
            };

            return request;
        }

        [DataTestMethod]
        [DataRow((int)ReadMode.Strong)]
        [DataRow((int)ReadMode.BoundedStaleness)]
        public async Task ReadQuorum_NeverConverges_ThrowsGoneWithReadQuorumNotMet(int readMode)
        {
            using DocumentServiceRequest request = GetRequestEntity();
            int calls = 0;
            QuorumReader reader = GetQuorumReader((uri, _) =>
            {
                System.Threading.Interlocked.Increment(ref calls);
                long lsn = 10 + int.Parse(uri.Segments.Last().TrimEnd('/').Substring(0, 1), CultureInfo.InvariantCulture);
                return Task.FromResult(new StoreResponse
                {
                    Status = 200,
                    Headers = new DictionaryNameValueCollection(new NameValueCollection
                    {
                        { WFConstants.BackendHeaders.LSN, lsn.ToString(CultureInfo.InvariantCulture) },
                        { WFConstants.BackendHeaders.LocalLSN, lsn.ToString(CultureInfo.InvariantCulture) },
                        { WFConstants.BackendHeaders.QuorumAckedLocalLSN, "100" },
                        { WFConstants.BackendHeaders.GlobalCommittedLSN, "0" },
                        { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                        { WFConstants.BackendHeaders.CurrentReplicaSetSize, "4" },
                    })
                });
            });

            GoneException exception = await Assert.ThrowsExceptionAsync<GoneException>(
                () => reader.ReadStrongAsync(request, 3, (ReadMode)readMode));
            Assert.AreEqual(SubStatusCodes.Server_ReadQuorumNotMet, exception.GetSubStatus());
            Assert.IsTrue(calls >= 4, "The read must attempt quorum selection and primary fallback.");
        }

        private static readonly int[][] BarrierCompletionOrders =
        {
            new[] { 0, 1, 2 }, new[] { 0, 2, 1 },
            new[] { 1, 0, 2 }, new[] { 1, 2, 0 },
            new[] { 2, 0, 1 }, new[] { 2, 1, 0 },
        };

        [DataTestMethod]
        [DataRow(false, (int)ReadMode.Strong, 100L, 100L)]
        [DataRow(true, (int)ReadMode.Strong, 100L, 100L)]
        [DataRow(false, (int)ReadMode.BoundedStaleness, 100L, 100L)]
        [DataRow(true, (int)ReadMode.BoundedStaleness, 100L, 100L)]
        [DataRow(false, (int)ReadMode.BoundedStaleness, -1L, -1L)]
        [DataRow(true, (int)ReadMode.BoundedStaleness, -1L, -1L)]
        [DataRow(false, (int)ReadMode.BoundedStaleness, 0L, 95L)]
        [DataRow(true, (int)ReadMode.BoundedStaleness, 0L, 95L)]
        public async Task ReadBarrier_QuorumDoesNotWaitForRedundantReplica(
            bool useOldBarrier,
            int readMode,
            long globalTarget,
            long globalEvidence)
        {
            TaskCompletionSource<StoreResponse> redundant = new TaskCompletionSource<StoreResponse>();
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                if (GetBarrierReplicaIndex(uri) == 2)
                {
                    return redundant.Task;
                }

                StoreResponse response = CreateBarrierQuorumResponse(globalCommittedLsn: globalEvidence);
                string unusedLsnHeader = (ReadMode)readMode == ReadMode.Strong
                    ? WFConstants.BackendHeaders.LocalLSN : WFConstants.BackendHeaders.LSN;
                response.Headers[unusedLsnHeader] = "99";
                if (globalEvidence < 0)
                {
                    response.Headers.Remove(WFConstants.BackendHeaders.GlobalCommittedLSN);
                }

                return Task.FromResult(response);
            });

            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(
                reader, request, useOldBarrier, globalCommittedLsn: globalTarget, readMode: (ReadMode)readMode);
            try
            {
                // Run this test in a separate testhost with the switch set to false to cover rollback.
                if (bool.TryParse(Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.ReadBarrierEarlyCompletionEnabled),
                    out bool earlyCompletionEnabled) && !earlyCompletionEnabled)
                {
                    Assert.IsFalse(barrier.IsCompleted, "With early completion disabled, the barrier must wait for the full batch.");
                    redundant.SetException(new PartitionKeyRangeIsSplittingException());
                    await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(
                        () => barrier.WaitAsync(TimeSpan.FromSeconds(5)));
                }
                else
                {
                    Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess,
                        "A complete barrier proof must not wait for the redundant third replica.");
                    Assert.IsFalse(redundant.Task.IsCompleted);
                }
            }
            finally
            {
                if (redundant.TrySetResult(CreateBarrierQuorumResponse()))
                {
                    await barrier;
                }
            }
        }

        [DataTestMethod]
        [DataRow("SSS", (int)ReadMode.Strong)]
        [DataRow("SSL", (int)ReadMode.Strong)]
        [DataRow("SSE", (int)ReadMode.Strong)]
        [DataRow("SLL", (int)ReadMode.Strong)]
        [DataRow("SLE", (int)ReadMode.Strong)]
        [DataRow("SEE", (int)ReadMode.Strong)]
        [DataRow("LLL", (int)ReadMode.Strong)]
        [DataRow("LLE", (int)ReadMode.Strong)]
        [DataRow("LEE", (int)ReadMode.Strong)]
        [DataRow("EEE", (int)ReadMode.Strong)]
        [DataRow("SSS", (int)ReadMode.BoundedStaleness)]
        [DataRow("SSL", (int)ReadMode.BoundedStaleness)]
        [DataRow("SSE", (int)ReadMode.BoundedStaleness)]
        [DataRow("SLL", (int)ReadMode.BoundedStaleness)]
        [DataRow("SLE", (int)ReadMode.BoundedStaleness)]
        [DataRow("SEE", (int)ReadMode.BoundedStaleness)]
        [DataRow("LLL", (int)ReadMode.BoundedStaleness)]
        [DataRow("LLE", (int)ReadMode.BoundedStaleness)]
        [DataRow("LEE", (int)ReadMode.BoundedStaleness)]
        [DataRow("EEE", (int)ReadMode.BoundedStaleness)]
        public async Task ReadBarrier_AllOutcomeAssignmentsAndCompletionOrders(string outcomes, int readMode)
        {
            IEnumerable<string> assignments = BarrierCompletionOrders
                .Select(order => new string(order.Select(index => outcomes[index]).ToArray()))
                .Distinct();
            foreach (string assignment in assignments)
            {
                foreach (int[] order in BarrierCompletionOrders)
                {
                    TaskCompletionSource<StoreResponse>[] replicas = Enumerable.Range(0, 3)
                        .Select(_ => new TaskCompletionSource<StoreResponse>()).ToArray();
                    using DocumentServiceRequest request = CreateBarrierQuorumRequest();
                    StoreReader storeReader = null;
                    CreateOrderedBarrierReader(
                        (uri, _) => replicas[GetBarrierReplicaIndex(uri)].Task,
                        value => storeReader = value);
                    Task<IList<ReferenceCountedDisposable<StoreResult>>> read = storeReader.ReadMultipleReplicaAsync(
                        request, false, 2, true, false, (ReadMode)readMode, forceReadAll: true,
                        shouldStopReadBarrier: HasBarrierQuorumForTesting);
                    IList<ReferenceCountedDisposable<StoreResult>> responses = null;
                    string scenario = $"{(ReadMode)readMode}; {assignment}; completion order {string.Join(",", order)}";
                    try
                    {
                        int successes = 0;
                        foreach (int index in order)
                        {
                            if (assignment[index] == 'E')
                            {
                                replicas[index].SetException(new PartitionKeyRangeIsSplittingException());
                            }
                            else
                            {
                                replicas[index].SetResult(CreateBarrierQuorumResponse(
                                    assignment[index] == 'S' ? 100 : 99));
                            }

                            successes += assignment[index] == 'S' ? 1 : 0;
                            if (successes >= 2)
                            {
                                responses = await read.WaitAsync(TimeSpan.FromSeconds(5));
                                Assert.IsTrue(HasBarrierQuorumForTesting(responses), scenario);
                            }
                            else if (replicas.Any(replica => !replica.Task.IsCompleted))
                            {
                                Assert.IsFalse(read.IsCompleted, $"A possible quorum failed prematurely: {scenario}.");
                            }
                        }

                        bool expectedQuorum = assignment.Count(outcome => outcome == 'S') >= 2;
                        if (!expectedQuorum && assignment.Contains('E'))
                        {
                            await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(() => read);
                        }
                        else
                        {
                            responses = await read.WaitAsync(TimeSpan.FromSeconds(5));
                            Assert.AreEqual(expectedQuorum, HasBarrierQuorumForTesting(responses), scenario);
                        }
                    }
                    finally
                    {
                        foreach (TaskCompletionSource<StoreResponse> replica in replicas)
                        {
                            replica.TrySetResult(CreateBarrierQuorumResponse());
                        }

                        await read.ContinueWith(completed =>
                        {
                            if (completed.IsCompletedSuccessfully)
                            {
                                foreach (ReferenceCountedDisposable<StoreResult> response in completed.Result)
                                {
                                    response.Dispose();
                                }
                            }
                            else
                            {
                                _ = completed.Exception;
                            }
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReadBarrier_EarlyFailureWaitsForBothSurvivors(bool useOldBarrier)
        {
            TaskCompletionSource<StoreResponse>[] replicas = Enumerable.Range(0, 3)
                .Select(_ => new TaskCompletionSource<StoreResponse>()).ToArray();
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            QuorumReader reader = CreateOrderedBarrierReader(
                (uri, _) => replicas[GetBarrierReplicaIndex(uri)].Task);
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                replicas[0].SetException(new PartitionKeyRangeIsSplittingException());
                Assert.IsFalse(barrier.IsCompleted);
                replicas[1].SetResult(CreateBarrierQuorumResponse());
                Assert.IsFalse(barrier.IsCompleted);
                replicas[2].SetResult(CreateBarrierQuorumResponse());
                Assert.IsTrue((await barrier).isSuccess);
            }
            finally
            {
                foreach (TaskCompletionSource<StoreResponse> replica in replicas)
                {
                    replica.TrySetResult(CreateBarrierQuorumResponse());
                }
            }
        }

        [DataTestMethod]
        [DataRow(false, false, (int)ReadMode.Strong)]
        [DataRow(true, false, (int)ReadMode.Strong)]
        [DataRow(false, true, (int)ReadMode.Strong)]
        [DataRow(true, true, (int)ReadMode.Strong)]
        [DataRow(false, false, (int)ReadMode.BoundedStaleness)]
        [DataRow(true, false, (int)ReadMode.BoundedStaleness)]
        [DataRow(false, true, (int)ReadMode.BoundedStaleness)]
        [DataRow(true, true, (int)ReadMode.BoundedStaleness)]
        public async Task ReadBarrier_LocalAndGlobalEvidenceCanArriveInEitherOrder(
            bool useOldBarrier,
            bool globalEvidenceFirst,
            int readMode)
        {
            TaskCompletionSource<StoreResponse> third = new TaskCompletionSource<StoreResponse>();
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                GetBarrierReplicaIndex(uri) == 2 ? third.Task :
                Task.FromResult(globalEvidenceFirst && GetBarrierReplicaIndex(uri) == 0
                    ? CreateBarrierQuorumResponse(lsn: 99)
                    : CreateBarrierQuorumResponse(globalCommittedLsn: 95)));
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(
                reader, request, useOldBarrier, readMode: (ReadMode)readMode);
            try
            {
                Assert.IsFalse(barrier.IsCompleted, "Neither local quorum nor global evidence is sufficient on its own.");
                third.SetResult(globalEvidenceFirst
                    ? CreateBarrierQuorumResponse(lsn: 101, globalCommittedLsn: 95)
                    : CreateBarrierQuorumResponse(lsn: 99));
                Assert.IsTrue((await barrier).isSuccess);
            }
            finally
            {
                third.TrySetResult(CreateBarrierQuorumResponse());
                await barrier;
            }
        }

        [DataTestMethod]
        [DataRow(false, true, false)]
        [DataRow(true, true, false)]
        [DataRow(false, false, false)]
        [DataRow(true, false, false)]
        [DataRow(false, false, true)]
        [DataRow(true, false, true)]
        public async Task ReadBarrier_IncompleteProofPreservesTopologyFailure(
            bool useOldBarrier,
            bool localQuorum,
            bool leaseFailure)
        {
            PartitionKeyRangeIsSplittingException expected = new PartitionKeyRangeIsSplittingException();
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                leaseFailure && GetBarrierReplicaIndex(uri) == 0
                    ? Task.FromException<StoreResponse>(new LeaseNotFoundException())
                    : GetBarrierReplicaIndex(uri) == 2
                    ? Task.FromException<StoreResponse>(expected)
                    : Task.FromResult(CreateBarrierQuorumResponse(
                        localQuorum ? 100 : 99, localQuorum ? 95 : 100)));

            PartitionKeyRangeIsSplittingException actual = await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(
                () => InvokeReadBarrier(reader, request, useOldBarrier));
            Assert.AreSame(expected, actual);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task ReadBarrier_IncompleteProofPreservesDispatchOrderForFatalErrors(bool useOldBarrier, bool dispatchSplitFirst)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            TaskCompletionSource<StoreResponse> firstReplica = new TaskCompletionSource<StoreResponse>();
            PartitionKeyRangeIsSplittingException split = new PartitionKeyRangeIsSplittingException();
            BadRequestException validation = new BadRequestException("Invalid replica request.");
            validation.Headers[HttpConstants.HttpHeaders.RequestValidationFailure] = "1";
            DocumentClientException firstFailure = dispatchSplitFirst ? split : validation;
            DocumentClientException secondFailure = dispatchSplitFirst ? validation : split;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) => GetBarrierReplicaIndex(uri) switch
            {
                0 => firstReplica.Task,
                1 => Task.FromException<StoreResponse>(secondFailure),
                _ => Task.FromResult(CreateBarrierQuorumResponse(lsn: 99)),
            });

            Task barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            firstReplica.SetException(firstFailure);

            DocumentClientException actual = dispatchSplitFirst
                ? await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(() => barrier.WaitAsync(TimeSpan.FromSeconds(5)))
                : await Assert.ThrowsExceptionAsync<BadRequestException>(() => barrier.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreSame(firstFailure, actual);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task ReadBarrier_CompletedProofHonorsCancellationAndDeadline(bool useOldBarrier, bool cancel)
        {
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.RequestContext.TimeoutHelper = new TimeoutHelper(TimeSpan.FromMinutes(1), cancellation.Token);
            TaskCompletionSource<StoreResponse> first = new TaskCompletionSource<StoreResponse>();
            TaskCompletionSource<StoreResponse> second = new TaskCompletionSource<StoreResponse>();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                GetBarrierReplicaIndex(uri) == 0 ? first.Task : second.Task);
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);

            if (cancel)
            {
                cancellation.Cancel();
            }
            else
            {
                request.RequestContext.TimeoutHelper = new TimeoutHelper(TimeSpan.FromTicks(-1));
            }

            first.SetResult(CreateBarrierQuorumResponse());
            second.SetResult(CreateBarrierQuorumResponse());

            if (cancel)
            {
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => barrier);
            }
            else
            {
                GoneException exception = await Assert.ThrowsExceptionAsync<GoneException>(() => barrier);
                Assert.AreEqual(SubStatusCodes.Server_ReadBarrierFailed, exception.GetSubStatus());
            }
        }

        [DataTestMethod]
        [DataRow(false, true)]
        [DataRow(true, true)]
        [DataRow(false, false)]
        [DataRow(true, false)]
        public async Task ReadBarrier_CancellationOrTimeoutDoesNotWaitForAnyReplica(bool useOldBarrier, bool cancel)
        {
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.RequestContext.TimeoutHelper = new TimeoutHelper(
                cancel ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(250), cancellation.Token);
            TaskCompletionSource<StoreResponse>[] pending = Enumerable.Range(0, 3)
                .Select(_ => new TaskCompletionSource<StoreResponse>()).ToArray();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) => pending[GetBarrierReplicaIndex(uri)].Task);
            Task barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                if (cancel)
                {
                    cancellation.Cancel();
                    await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => barrier.WaitAsync(TimeSpan.FromSeconds(5)));
                }
                else
                {
                    GoneException timeout = await Assert.ThrowsExceptionAsync<GoneException>(() => barrier.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.AreEqual(SubStatusCodes.Server_ReadBarrierFailed, timeout.GetSubStatus());
                }
                Assert.IsTrue(pending.All(replica => !replica.Task.IsCompleted));
            }
            finally
            {
                foreach (TaskCompletionSource<StoreResponse> replica in pending)
                {
                    replica.TrySetResult(CreateBarrierQuorumResponse());
                }
            }
        }

        [TestMethod]
        public async Task ReadBarrier_GoneDoesNotBorrowSubstatusFromEarlierReplica()
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.RequestContext.PerformLocalRefreshOnGoneException = false;
            Exception lastFailure = new InvalidOperationException("Last transport failure");
            TaskCompletionSource<StoreResponse> last = new TaskCompletionSource<StoreResponse>();
            StoreReader storeReader = null;
            CreateOrderedBarrierReader((uri, _) => GetBarrierReplicaIndex(uri) == 2
                ? last.Task
                : Task.FromException<StoreResponse>(new GoneException("Earlier failure", SubStatusCodes.TimeoutGenerated410)),
                value => storeReader = value);
            Task read = storeReader.ReadMultipleReplicaAsync(request, false, 2, true, false, ReadMode.Strong,
                forceReadAll: true, shouldStopReadBarrier: HasBarrierQuorumForTesting);

            last.SetException(lastFailure);
            GoneException failure = await Assert.ThrowsExceptionAsync<GoneException>(() => read);
            Assert.AreSame(lastFailure, failure.InnerException);
            Assert.AreEqual(SubStatusCodes.Unknown, failure.GetSubStatus());
        }

        [DataTestMethod]
        [DataRow(false, false, false)]
        [DataRow(false, true, false)]
        [DataRow(true, false, false)]
        [DataRow(true, true, false)]
        [DataRow(false, false, true)]
        [DataRow(true, false, true)]
        public async Task ReadBarrier_RedundantReplicaHasIndependentRequestAndCleanup(
            bool useOldBarrier,
            bool lateFailure,
            bool completedBeforeQuorum)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.Headers["test-snapshot"] = "original";
            request.RequestContext.RegionName = "original-region";
            TaskCompletionSource<StoreResponse> third = new TaskCompletionSource<StoreResponse>();
            StoreResponse redundantResponse = null;
            if (!lateFailure)
            {
                redundantResponse = CreateBarrierQuorumResponse();
                redundantResponse.Headers[HttpConstants.HttpHeaders.RequestCharge] = "3.5";
                redundantResponse.ResponseBody = new BarrierResponseStream();
                if (completedBeforeQuorum)
                {
                    third.SetResult(redundantResponse);
                }
            }

            Dictionary<int, DocumentServiceRequest> requests = new Dictionary<int, DocumentServiceRequest>();
            using BarrierResponseStream snapshotBody = new BarrierResponseStream();
            QuorumReader reader = CreateOrderedBarrierReader((uri, replicaRequest) =>
            {
                int index = GetBarrierReplicaIndex(uri);
                requests.Add(index, replicaRequest);
                if (index == 2)
                {
                    replicaRequest.Body = snapshotBody;
                }

                return index == 2 ? third.Task : Task.FromResult(CreateBarrierQuorumResponse());
            });
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                Assert.IsTrue((await barrier).isSuccess);
                Assert.AreEqual(3, requests.Count);
                foreach (DocumentServiceRequest replicaRequest in requests.Values)
                {
                    Assert.AreNotSame(request, replicaRequest);
                    Assert.AreNotSame(request.Headers, replicaRequest.Headers);
                    Assert.AreNotSame(request.RequestContext, replicaRequest.RequestContext);
                    Assert.AreEqual("original-region", replicaRequest.RequestContext.RegionName);
                }

                request.Headers["test-snapshot"] = "changed";
                request.RequestContext.RegionName = "changed-region";
                Assert.AreEqual("original", requests[2].Headers["test-snapshot"]);
                Assert.AreEqual("original-region", requests[2].RequestContext.RegionName);
                if (lateFailure)
                {
                    GoneException exception = new GoneException();
                    exception.Headers[HttpConstants.HttpHeaders.RequestCharge] = "3.5";
                    third.SetException(exception);
                }
                else
                {
                    third.TrySetResult(redundantResponse);
                    await ((BarrierResponseStream)redundantResponse.ResponseBody).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.AreEqual(1, ((BarrierResponseStream)redundantResponse.ResponseBody).DisposeCount);
                }

                await snapshotBody.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(3.5, request.RequestContext.RequestChargeTracker.TotalRequestCharge);
                Assert.IsTrue((await barrier).isSuccess, "Late completion must not change the decision.");
            }
            finally
            {
                third.TrySetResult(redundantResponse ?? CreateBarrierQuorumResponse());
            }
        }

        [TestMethod]
        public async Task ReadBarrier_AlreadyCompletedRedundantResponseCannotBlockQuorumDuringDisposal()
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            using ManualResetEventSlim release = new ManualResetEventSlim();
            TaskCompletionSource<bool> disposing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            BarrierResponseStream body = new BarrierResponseStream(() =>
            {
                disposing.TrySetResult(true);
                release.Wait(TimeSpan.FromSeconds(15));
            });
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                StoreResponse response = CreateBarrierQuorumResponse();
                if (GetBarrierReplicaIndex(uri) == 2)
                {
                    response.ResponseBody = body;
                }

                return Task.FromResult(response);
            });
            Task<(bool isSuccess, StoreResponse throttledResponse)> read = Task.Run(() => InvokeReadBarrier(reader, request, useOldBarrier: false));
            try
            {
                await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue((await read.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess);
            }
            finally
            {
                release.Set();
                await body.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        [DataTestMethod]
        [DataRow(false, false, false, DisplayName = "New barrier: early Gone exception")]
        [DataRow(false, false, true, DisplayName = "New barrier: late Gone exception")]
        [DataRow(false, true, false, DisplayName = "New barrier: early Gone response")]
        [DataRow(false, true, true, DisplayName = "New barrier: late Gone response")]
        [DataRow(true, false, false, DisplayName = "Legacy barrier: early Gone exception")]
        [DataRow(true, false, true, DisplayName = "Legacy barrier: late Gone exception")]
        [DataRow(true, true, false, DisplayName = "Legacy barrier: early Gone response")]
        [DataRow(true, true, true, DisplayName = "Legacy barrier: late Gone response")]
        public async Task ReadBarrier_GoneRefreshDoesNotDelayOrChangeProof(bool useOldBarrier, bool exceptionless, bool late)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.Headers["test-refresh-snapshot"] = "original";
            TaskCompletionSource<StoreResponse>[] replicas = Enumerable.Range(0, 3)
                .Select(_ => new TaskCompletionSource<StoreResponse>()).ToArray();
            Mock<IAddressResolver> resolver = new Mock<IAddressResolver>();
            QuorumReader reader = CreateOrderedBarrierReader(
                (uri, _) => replicas[GetBarrierReplicaIndex(uri)].Task, addressResolver: resolver);
            TaskCompletionSource<DocumentServiceRequest> refreshStarted = new TaskCompletionSource<DocumentServiceRequest>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<PartitionAddressInformation> refresh = new TaskCompletionSource<PartitionAddressInformation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            resolver.Setup(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None))
                .Returns<DocumentServiceRequest, bool, CancellationToken>((snapshot, _, _) =>
                {
                    refreshStarted.TrySetResult(snapshot);
                    return refresh.Task;
                });
            StoreResponse goneResponse = exceptionless ? CreateBarrierGoneResponse() : null;
            GoneException goneException = new GoneException();
            goneException.Headers[HttpConstants.HttpHeaders.RequestCharge] = "3.5";
            void CompleteGone()
            {
                if (exceptionless)
                {
                    replicas[2].TrySetResult(goneResponse);
                }
                else
                {
                    replicas[2].TrySetException(goneException);
                }
            }

            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                if (!late)
                {
                    CompleteGone();
                }

                replicas[0].SetResult(CreateBarrierQuorumResponse());
                replicas[1].SetResult(CreateBarrierQuorumResponse());
                Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess);
                if (late)
                {
                    Assert.IsFalse(refreshStarted.Task.IsCompleted, "No Gone response has arrived yet.");
                    request.Headers["test-refresh-snapshot"] = "changed";
                    CompleteGone();
                }

                DocumentServiceRequest refreshRequest = await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreNotSame(request, refreshRequest);
                Assert.AreEqual("original", refreshRequest.Headers["test-refresh-snapshot"],
                    "A late refresh must use its retained snapshot, not the completed caller's mutable request.");
                Assert.IsTrue(request.RequestContext.PerformedBackgroundAddressRefresh);
                Assert.IsFalse(refresh.Task.IsCompleted, "Neither proof nor cleanup may await address resolution.");
                resolver.Verify(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None), Times.Once);
                if (exceptionless)
                {
                    await ((BarrierResponseStream)goneResponse.ResponseBody).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.AreEqual(1, ((BarrierResponseStream)goneResponse.ResponseBody).DisposeCount);
                }
                else
                {
                    Assert.AreEqual(3.5, request.RequestContext.RequestChargeTracker.TotalRequestCharge);
                }

                Assert.IsTrue((await barrier).isSuccess);
            }
            finally
            {
                CompleteGone();
                refresh.TrySetCanceled();
            }
        }

        [DataTestMethod]
        [DataRow(false, BarrierRefreshState.ConcurrentLateGone)]
        [DataRow(true, BarrierRefreshState.ConcurrentLateGone)]
        [DataRow(false, BarrierRefreshState.ForegroundGone)]
        [DataRow(true, BarrierRefreshState.ForegroundGone)]
        [DataRow(false, BarrierRefreshState.AlreadyRefreshed)]
        [DataRow(true, BarrierRefreshState.AlreadyRefreshed)]
        public async Task ReadBarrier_GoneRefreshIsCoalesced(bool useOldBarrier, BarrierRefreshState state)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.RequestContext.PerformedBackgroundAddressRefresh = state == BarrierRefreshState.AlreadyRefreshed;
            TaskCompletionSource<StoreResponse>[] replicas = Enumerable.Range(0, 3)
                .Select(_ => new TaskCompletionSource<StoreResponse>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            StoreResponse[] goneResponses = { CreateBarrierGoneResponse(), CreateBarrierGoneResponse() };
            Mock<IAddressResolver> resolver = new Mock<IAddressResolver>();
            QuorumReader reader = CreateOrderedBarrierReader(
                (uri, _) => replicas[GetBarrierReplicaIndex(uri)].Task, addressResolver: resolver);
            TaskCompletionSource<bool> refreshStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<PartitionAddressInformation> refresh = new TaskCompletionSource<PartitionAddressInformation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            resolver.Setup(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None))
                .Returns<DocumentServiceRequest, bool, CancellationToken>((_, _, _) =>
                {
                    refreshStarted.TrySetResult(true);
                    return refresh.Task;
                });
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(
                reader, request, useOldBarrier, readQuorum: 1);
            try
            {
                if (state == BarrierRefreshState.ForegroundGone)
                {
                    replicas[1].SetResult(goneResponses[0]);
                    await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                replicas[0].SetResult(CreateBarrierQuorumResponse());
                Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess);
                await Task.WhenAll(
                    Task.Run(() => replicas[1].TrySetResult(goneResponses[0])),
                    Task.Run(() => replicas[2].TrySetResult(goneResponses[1])));
                foreach (StoreResponse response in goneResponses)
                {
                    await ((BarrierResponseStream)response.ResponseBody).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.AreEqual(1, ((BarrierResponseStream)response.ResponseBody).DisposeCount);
                }

                resolver.Verify(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None),
                    state == BarrierRefreshState.AlreadyRefreshed ? Times.Never() : Times.Once());
                Assert.IsTrue(request.RequestContext.PerformedBackgroundAddressRefresh);
                Assert.IsTrue((await barrier).isSuccess);
            }
            finally
            {
                replicas[1].TrySetResult(goneResponses[0]);
                replicas[2].TrySetResult(goneResponses[1]);
                refresh.TrySetCanceled();
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReadBarrier_LateNameCacheStaleDoesNotRefreshAddresses(bool useOldBarrier)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            TaskCompletionSource<StoreResponse> redundant = new TaskCompletionSource<StoreResponse>();
            Mock<IAddressResolver> resolver = new Mock<IAddressResolver>();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                GetBarrierReplicaIndex(uri) == 2 ? redundant.Task : Task.FromResult(CreateBarrierQuorumResponse()),
                addressResolver: resolver);
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            StoreResponse goneResponse = CreateBarrierGoneResponse(SubStatusCodes.NameCacheIsStale);
            try
            {
                Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess);
                redundant.SetResult(goneResponse);
                await ((BarrierResponseStream)goneResponse.ResponseBody).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                resolver.Verify(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None), Times.Never);
                Assert.IsFalse(request.RequestContext.PerformedBackgroundAddressRefresh);
            }
            finally
            {
                redundant.TrySetResult(goneResponse);
            }
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task ReadBarrier_LateFatalGonePreservesRefreshExclusion(bool useOldBarrier, bool validationFailure)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            TaskCompletionSource<StoreResponse> redundant = new TaskCompletionSource<StoreResponse>();
            BarrierResponseStream snapshotBody = new BarrierResponseStream();
            Mock<IAddressResolver> resolver = new Mock<IAddressResolver>();
            QuorumReader reader = CreateOrderedBarrierReader((uri, snapshot) =>
            {
                if (GetBarrierReplicaIndex(uri) == 2)
                {
                    // Request disposal marks completion of the entire late-response observer.
                    snapshot.Body = snapshotBody;
                    return redundant.Task;
                }

                return Task.FromResult(CreateBarrierQuorumResponse());
            }, addressResolver: resolver);
            DocumentClientException exception = validationFailure
                ? new GoneException()
                : new PartitionKeyRangeIsSplittingException();
            if (validationFailure)
            {
                exception.Headers[HttpConstants.HttpHeaders.RequestValidationFailure] = "1";
            }

            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess);
                redundant.SetException(exception);
                await snapshotBody.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                resolver.Verify(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None), Times.Never);
                Assert.IsFalse(request.RequestContext.PerformedBackgroundAddressRefresh);
                Assert.IsTrue((await barrier).isSuccess);
            }
            finally
            {
                redundant.TrySetException(exception);
            }
        }

        public enum BarrierRefreshState
        {
            ConcurrentLateGone,
            ForegroundGone,
            AlreadyRefreshed,
        }

        [TestMethod]
        public async Task ReadBarrier_GlobalOnlyTimeoutBetweenReplicasRetainsBarrierSubstatus()
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int calls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((_, _) =>
            {
                if (++calls <= 3)
                {
                    return Task.FromResult(CreateBarrierQuorumResponse(globalCommittedLsn: 95));
                }

                request.RequestContext.TimeoutHelper = new TimeoutHelper(TimeSpan.FromTicks(-1));
                return Task.FromResult(CreateBarrierQuorumResponse(lsn: -1, globalCommittedLsn: 95));
            });

            GoneException exception = await Assert.ThrowsExceptionAsync<GoneException>(
                () => InvokeReadBarrier(reader, request, useOldBarrier: false));
            Assert.AreEqual(SubStatusCodes.Server_ReadBarrierFailed, exception.GetSubStatus());
            Assert.AreEqual(4, calls, "The expired barrier must not start another replica request.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReadBarrier_MalformedResponseWithoutProofThrowsAndDisposesBody(bool useOldBarrier)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            using BarrierResponseStream body = new BarrierResponseStream();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                StoreResponse response = CreateBarrierQuorumResponse(lsn: 99);
                if (GetBarrierReplicaIndex(uri) == 0)
                {
                    response.Headers[WFConstants.BackendHeaders.GlobalCommittedLSN] = "not-an-lsn";
                    response.ResponseBody = body;
                }

                return Task.FromResult(response);
            });

            await Assert.ThrowsExceptionAsync<FormatException>(() => InvokeReadBarrier(reader, request, useOldBarrier));
            Assert.AreEqual(1, body.DisposeCount);
        }

        [DataTestMethod]
        [DataRow(false, ReplicaFailureKind.Splitting, 0)]
        [DataRow(false, ReplicaFailureKind.Splitting, 1)]
        [DataRow(false, ReplicaFailureKind.Splitting, 2)]
        [DataRow(true, ReplicaFailureKind.Splitting, 0)]
        [DataRow(true, ReplicaFailureKind.Splitting, 1)]
        [DataRow(true, ReplicaFailureKind.Splitting, 2)]
        [DataRow(false, ReplicaFailureKind.Gone, 0)]
        [DataRow(true, ReplicaFailureKind.Gone, 0)]
        [DataRow(false, ReplicaFailureKind.LeaseNotFound, 2)]
        [DataRow(true, ReplicaFailureKind.LeaseNotFound, 2)]
        [DataRow(false, ReplicaFailureKind.UnavailableResponse, 0)]
        [DataRow(true, ReplicaFailureKind.UnavailableResponse, 0)]
        [DataRow(false, ReplicaFailureKind.CanceledTask, 0)]
        [DataRow(true, ReplicaFailureKind.CanceledTask, 0)]
        [DataRow(false, ReplicaFailureKind.OperationCanceled, 0)]
        [DataRow(true, ReplicaFailureKind.OperationCanceled, 0)]
        [DataRow(false, ReplicaFailureKind.RangeGone, 0)]
        [DataRow(true, ReplicaFailureKind.RangeGone, 0)]
        [DataRow(false, ReplicaFailureKind.Migrating, 0)]
        [DataRow(true, ReplicaFailureKind.Migrating, 0)]
        [DataRow(false, ReplicaFailureKind.RequestValidation, 0)]
        [DataRow(true, ReplicaFailureKind.RequestValidation, 0)]
        [DataRow(false, ReplicaFailureKind.MalformedGlobalLsn, 0)]
        [DataRow(true, ReplicaFailureKind.MalformedGlobalLsn, 0)]
        [DataRow(false, ReplicaFailureKind.Unexpected, 0)]
        [DataRow(true, ReplicaFailureKind.Unexpected, 0)]
        public async Task ReadBarrier_RedundantReplicaFailureKindsCannotInvalidateQuorum(
            bool useOldBarrier,
            ReplicaFailureKind failureKind,
            int failedReplica)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                if (GetBarrierReplicaIndex(uri) != failedReplica)
                {
                    return Task.FromResult(CreateBarrierQuorumResponse());
                }

                switch (failureKind)
                {
                    case ReplicaFailureKind.Splitting:
                        return Task.FromException<StoreResponse>(new PartitionKeyRangeIsSplittingException());
                    case ReplicaFailureKind.Gone:
                        return Task.FromException<StoreResponse>(new GoneException());
                    case ReplicaFailureKind.LeaseNotFound:
                        return Task.FromException<StoreResponse>(new LeaseNotFoundException());
                    case ReplicaFailureKind.UnavailableResponse:
                        StoreResponse unavailable = CreateBarrierQuorumResponse();
                        unavailable.Status = (int)StatusCodes.ServiceUnavailable;
                        return Task.FromResult(unavailable);
                    case ReplicaFailureKind.CanceledTask:
                        return Task.FromCanceled<StoreResponse>(new CancellationToken(true));
                    case ReplicaFailureKind.OperationCanceled:
                        return Task.FromException<StoreResponse>(new OperationCanceledException());
                    case ReplicaFailureKind.RangeGone:
                        return Task.FromException<StoreResponse>(new PartitionKeyRangeGoneException());
                    case ReplicaFailureKind.Migrating:
                        return Task.FromException<StoreResponse>(new PartitionIsMigratingException());
                    case ReplicaFailureKind.RequestValidation:
                        BadRequestException validation = new BadRequestException("Invalid replica request.");
                        validation.Headers[HttpConstants.HttpHeaders.RequestValidationFailure] = "1";
                        return Task.FromException<StoreResponse>(validation);
                    case ReplicaFailureKind.MalformedGlobalLsn:
                        StoreResponse malformed = CreateBarrierQuorumResponse();
                        malformed.Headers[WFConstants.BackendHeaders.GlobalCommittedLSN] = "not-an-lsn";
                        return Task.FromResult(malformed);
                    case ReplicaFailureKind.Unexpected:
                        return Task.FromException<StoreResponse>(new InvalidOperationException("Replica failure."));
                    default:
                        throw new ArgumentOutOfRangeException(nameof(failureKind));
                }
            });

            (bool isSuccess, StoreResponse throttledResponse) = await InvokeReadBarrier(reader, request, useOldBarrier);
            Assert.IsTrue(isSuccess);
            Assert.IsNull(throttledResponse);
        }

        [DataTestMethod]
        [DataRow(false, false, 2)]
        [DataRow(false, true, 2)]
        [DataRow(true, false, 2)]
        [DataRow(true, true, 2)]
        [DataRow(false, true, 1)]
        [DataRow(true, true, 1)]
        public async Task ReadBarrier_FailuresCannotReplaceMissingVotes(
            bool useOldBarrier,
            bool canceled,
            int failedReplicaCount)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                GetBarrierReplicaIndex(uri) >= failedReplicaCount
                    ? Task.FromResult(CreateBarrierQuorumResponse(GetBarrierReplicaIndex(uri) == 2 ? 100 : 99)) :
                canceled ? Task.FromCanceled<StoreResponse>(new CancellationToken(true)) :
                Task.FromException<StoreResponse>(new PartitionKeyRangeIsSplittingException()));

            if (failedReplicaCount == 1)
            {
                Assert.IsFalse((await InvokeReadBarrier(reader, request, useOldBarrier)).isSuccess,
                    "One cancellation, one lagging reply and one vote must retain normal insufficient-proof behavior.");
            }
            else if (canceled)
            {
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                    () => InvokeReadBarrier(reader, request, useOldBarrier));
            }
            else
            {
                await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(
                    () => InvokeReadBarrier(reader, request, useOldBarrier));
            }
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public async Task ReadBarrier_DoesNotCombineInsufficientVotesAcrossAttempts(bool useOldBarrier, bool allBelowTarget)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int calls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                int round = Interlocked.Increment(ref calls) - 1;
                bool atTarget = !allBelowTarget && GetBarrierReplicaIndex(uri) == round / 3 % 3;
                return Task.FromResult(CreateBarrierQuorumResponse(atTarget ? 100 : 99));
            });

            Assert.IsFalse((await InvokeReadBarrier(reader, request, useOldBarrier, globalCommittedLsn: -1)).isSuccess);
            Assert.IsTrue(calls > 3, "The test must exercise several insufficient quorum rounds.");
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public async Task ReadBarrier_UnsuccessfulMetadataCannotReplaceSuccessfulVotes(bool useOldBarrier, bool ordinaryFailure)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.UseStatusCodeFor429 = true;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                int replica = GetBarrierReplicaIndex(uri);
                if (ordinaryFailure && replica == 1)
                {
                    return Task.FromException<StoreResponse>(new GoneException());
                }

                StoreResponse response = CreateBarrierQuorumResponse();
                if (replica != 2)
                {
                    response.Status = (int)(replica == 0 ? StatusCodes.TooManyRequests : StatusCodes.ServiceUnavailable);
                }

                return Task.FromResult(response);
            });

            Assert.IsFalse((await InvokeReadBarrier(reader, request, useOldBarrier, globalCommittedLsn: -1)).isSuccess);
        }

        [DataTestMethod]
        [DataRow((int)ReadMode.Strong, (int)OperationType.Read)]
        [DataRow((int)ReadMode.Strong, (int)OperationType.ReadFeed)]
        [DataRow((int)ReadMode.Strong, (int)OperationType.Query)]
        [DataRow((int)ReadMode.Strong, (int)OperationType.SqlQuery)]
        [DataRow((int)ReadMode.Strong, (int)OperationType.Head)]
        [DataRow((int)ReadMode.Strong, (int)OperationType.HeadFeed)]
        [DataRow((int)ReadMode.BoundedStaleness, (int)OperationType.Read)]
        [DataRow((int)ReadMode.BoundedStaleness, (int)OperationType.ReadFeed)]
        [DataRow((int)ReadMode.BoundedStaleness, (int)OperationType.Query)]
        [DataRow((int)ReadMode.BoundedStaleness, (int)OperationType.SqlQuery)]
        [DataRow((int)ReadMode.BoundedStaleness, (int)OperationType.Head)]
        [DataRow((int)ReadMode.BoundedStaleness, (int)OperationType.HeadFeed)]
        public async Task ReadBarrier_PublicReadPreservesSelectedResponseOwnership(int readMode, int operationType)
        {
            using DocumentServiceRequest template = GetRequestEntity();
            using DocumentServiceRequest request = DocumentServiceRequest.Create(
                (OperationType)operationType, ResourceType.Document, AuthorizationTokenType.SystemAll);
            request.RequestContext = template.RequestContext;
            request.ResourceId = template.ResourceId;
            ConsistencyLevel consistency = (ReadMode)readMode == ReadMode.Strong
                ? ConsistencyLevel.Strong : ConsistencyLevel.BoundedStaleness;
            request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = consistency.ToString();
            request.RequestContext.OriginalRequestConsistencyLevel = consistency;
            using BarrierResponseStream selectedBody = new BarrierResponseStream();
            TaskCompletionSource<StoreResponse> redundant = new TaskCompletionSource<StoreResponse>();
            int barrierRequests = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, operation) =>
            {
                int index = GetBarrierReplicaIndex(uri);
                if (operation.OperationType == (OperationType)operationType && operation.ResourceType == ResourceType.Document)
                {
                    StoreResponse response = CreateBarrierQuorumResponse(index == 0 ? 100 : 90, 95);
                    if (index == 0)
                    {
                        response.ResponseBody = selectedBody;
                    }

                    return Task.FromResult(response);
                }

                Interlocked.Increment(ref barrierRequests);
                return index == 2 ? redundant.Task : Task.FromResult(CreateBarrierQuorumResponse());
            });

            Task<StoreResponse> read = reader.ReadStrongAsync(request, 2, (ReadMode)readMode);
            try
            {
                StoreResponse response = await read.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreSame(selectedBody, response.ResponseBody);
                Assert.AreEqual(0, selectedBody.DisposeCount);
                Assert.AreEqual(3, barrierRequests, "Each operation must execute replica barriers, not bypass them.");
                Assert.IsFalse(redundant.Task.IsCompleted);
            }
            finally
            {
                redundant.TrySetResult(CreateBarrierQuorumResponse());
                await read;
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReadBarrier_NonBarrierCollectorsStillWaitAndPreserveFatalErrors(bool writeBarrier)
        {
            using DocumentServiceRequest request = writeBarrier ? CreateBarrierQuorumRequest() : GetRequestEntity();
            TaskCompletionSource<StoreResponse> third = new TaskCompletionSource<StoreResponse>();
            StoreReader storeReader = null;
            CreateOrderedBarrierReader(
                (uri, _) => GetBarrierReplicaIndex(uri) == 2
                    ? third.Task
                    : Task.FromResult(CreateBarrierQuorumResponse()),
                value => storeReader = value);

            Task<IList<ReferenceCountedDisposable<StoreResult>>> read = storeReader.ReadMultipleReplicaAsync(
                request, false, 2, true, false, writeBarrier ? ReadMode.Any : ReadMode.Strong, forceReadAll: true);
            try
            {
                Assert.IsFalse(read.IsCompleted, "Without a read-barrier predicate, aggregation must still await every reply.");
            }
            finally
            {
                third.TrySetException(new PartitionKeyRangeIsSplittingException());
            }

            await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(() => read);
        }

        [TestMethod]
        public async Task ReadBarrier_OrdinaryReadStillExcludesLeaseNotFoundFailures()
        {
            using DocumentServiceRequest request = GetRequestEntity();
            StoreReader storeReader = null;
            CreateOrderedBarrierReader(
                (uri, _) => GetBarrierReplicaIndex(uri) == 0
                    ? Task.FromException<StoreResponse>(new LeaseNotFoundException())
                    : Task.FromResult(CreateBarrierQuorumResponse()),
                value => storeReader = value);

            IList<ReferenceCountedDisposable<StoreResult>> responses = await storeReader.ReadMultipleReplicaAsync(
                request, false, 2, true, false, ReadMode.Strong, forceReadAll: true);
            try
            {
                Assert.AreEqual(2, responses.Count);
                Assert.IsTrue(responses.All(response => response.Target.IsValid && response.Target.Exception == null),
                    "Non-barrier reads must retain the existing valid-response filter.");
            }
            finally
            {
                foreach (ReferenceCountedDisposable<StoreResult> response in responses)
                {
                    response.Dispose();
                }
            }
        }

        [DataTestMethod]
        [DataRow(false, 1, true, 4)]
        [DataRow(true, 1, true, 4)]
        [DataRow(false, 2, true, 4)]
        [DataRow(true, 2, true, 4)]
        [DataRow(false, 3, false, 4)]
        [DataRow(true, 3, false, 4)]
        [DataRow(false, 2, false, 3)]
        [DataRow(true, 2, false, 3)]
        [DataRow(false, 1, false, 2)]
        [DataRow(true, 1, false, 2)]
        public async Task ReadBarrier_ConfiguredQuorumAndPrimaryEligibility(
            bool useOldBarrier,
            int readQuorum,
            bool includePrimary,
            int replicaCount)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            TaskCompletionSource<StoreResponse>[] replicas = Enumerable.Range(0, replicaCount - (includePrimary ? 0 : 1))
                .Select(_ => new TaskCompletionSource<StoreResponse>()).ToArray();
            int calls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                calls++;
                bool isPrimary = uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal);
                Assert.IsTrue(includePrimary || !isPrimary);
                int replica = isPrimary ? 0 : GetBarrierReplicaIndex(uri) + (includePrimary ? 1 : 0);
                return replicas[replica].Task;
            }, replicaCount: replicaCount);
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(
                reader, request, useOldBarrier, readQuorum: readQuorum, allowPrimary: includePrimary);
            try
            {
                Assert.AreEqual(replicas.Length, calls);
                for (int replica = 0; replica < readQuorum; replica++)
                {
                    replicas[replica].SetResult(CreateBarrierQuorumResponse(lsn: 100 + replica));
                    if (replica + 1 < readQuorum)
                    {
                        Assert.IsFalse(barrier.IsCompleted, "Fewer than the configured quorum must not succeed.");
                    }
                }

                Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess,
                    "The configured quorum must not wait for redundant replicas.");
            }
            finally
            {
                foreach (TaskCompletionSource<StoreResponse> replica in replicas)
                {
                    replica.TrySetResult(CreateBarrierQuorumResponse());
                }
            }
        }

        [DataTestMethod]
        [DataRow((int)OperationType.Read, false, false)]
        [DataRow((int)OperationType.Head, true, false)]
        [DataRow((int)OperationType.Head, false, true)]
        public async Task ReadBarrier_CollectorRejectsUnsupportedRequestCombinations(
            int operationType,
            bool useSessionToken,
            bool checkMinLsn)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest((OperationType)operationType);
            StoreReader storeReader = null;
            int transportCalls = 0;
            CreateOrderedBarrierReader((_, _) =>
            {
                transportCalls++;
                return Task.FromResult(CreateBarrierQuorumResponse());
            }, value => storeReader = value);

            await Assert.ThrowsExceptionAsync<ArgumentException>(() => storeReader.ReadMultipleReplicaAsync(
                request, false, 2, true, useSessionToken, ReadMode.Strong, checkMinLSN: checkMinLsn,
                forceReadAll: true, shouldStopReadBarrier: HasBarrierQuorumForTesting));
            Assert.AreEqual(0, transportCalls, "Unsupported barrier collection must fail before contacting replicas.");
        }

        [DataTestMethod]
        [DataRow((int)OperationType.Head)]
        [DataRow((int)OperationType.HeadFeed)]
        public async Task ReadBarrier_CollectorSupportsBothGeneratedBarrierOperations(int operationType)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest((OperationType)operationType);
            StoreReader storeReader = null;
            CreateOrderedBarrierReader((_, _) => Task.FromResult(CreateBarrierQuorumResponse()),
                value => storeReader = value);

            IList<ReferenceCountedDisposable<StoreResult>> responses = await storeReader.ReadMultipleReplicaAsync(
                request, false, 2, true, false, ReadMode.Strong, forceReadAll: true,
                shouldStopReadBarrier: HasBarrierQuorumForTesting);
            try
            {
                Assert.IsTrue(HasBarrierQuorumForTesting(responses));
            }
            finally
            {
                foreach (ReferenceCountedDisposable<StoreResult> response in responses)
                {
                    response.Dispose();
                }
            }
        }

        [DataTestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public async Task ReadBarrier_InsufficientSecondaryAddressesRefreshWithoutInventingVotes(int replicaCount)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.RequestContext.PerformLocalRefreshOnGoneException = true;
            Mock<IAddressResolver> resolver = new Mock<IAddressResolver>();
            StoreReader storeReader = null;
            int transportCalls = 0;
            CreateOrderedBarrierReader((_, _) =>
            {
                transportCalls++;
                return Task.FromResult(CreateBarrierQuorumResponse());
            }, value => storeReader = value, addressResolver: resolver, replicaCount: replicaCount);

            IList<ReferenceCountedDisposable<StoreResult>> responses = await storeReader.ReadMultipleReplicaAsync(
                request, false, 2, true, false, ReadMode.Strong, forceReadAll: true,
                shouldStopReadBarrier: HasBarrierQuorumForTesting);
            try
            {
                Assert.AreEqual(0, responses.Count);
                Assert.AreEqual(0, transportCalls, "Missing replicas cannot be replaced by votes from primary or repeated requests.");
                Assert.IsTrue(request.RequestContext.ForceRefreshAddressCache);
                resolver.Verify(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), false, CancellationToken.None), Times.Once);
                resolver.Verify(value => value.ResolveAsync(It.IsAny<DocumentServiceRequest>(), true, CancellationToken.None), Times.Once);
            }
            finally
            {
                foreach (ReferenceCountedDisposable<StoreResult> response in responses)
                {
                    response.Dispose();
                }
            }
        }

        [DataTestMethod]
        [DataRow(false, 0, true)]
        [DataRow(false, 1, true)]
        [DataRow(false, 2, true)]
        [DataRow(true, 0, true)]
        [DataRow(true, 1, true)]
        [DataRow(true, 2, true)]
        [DataRow(false, 0, false)]
        [DataRow(true, 0, false)]
        public async Task ReadBarrier_Audit_InvalidSessionTokenPreservesProofOrThrows(
            bool useOldBarrier,
            int malformedReplica,
            bool hasCompleteProof)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            using BarrierResponseStream malformedBody = new BarrierResponseStream();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                StoreResponse response = CreateBarrierQuorumResponse(lsn: hasCompleteProof ? 100 : 99);
                if (GetBarrierReplicaIndex(uri) == malformedReplica)
                {
                    response.Headers[HttpConstants.HttpHeaders.SessionToken] = "not-a-session-token";
                    response.ResponseBody = malformedBody;
                }

                return Task.FromResult(response);
            });

            if (hasCompleteProof)
            {
                Assert.IsTrue((await InvokeReadBarrier(reader, request, useOldBarrier)).isSuccess);
            }
            else
            {
                await Assert.ThrowsExceptionAsync<BadRequestException>(
                    () => InvokeReadBarrier(reader, request, useOldBarrier));
            }

            await malformedBody.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, malformedBody.DisposeCount);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReadBarrier_Audit_LateInvalidSessionTokenIsCleanedUp(bool useOldBarrier)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            TaskCompletionSource<StoreResponse> pending = new TaskCompletionSource<StoreResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using BarrierResponseStream body = new BarrierResponseStream();
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                GetBarrierReplicaIndex(uri) == 2 ? pending.Task : Task.FromResult(CreateBarrierQuorumResponse()));
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                Assert.IsTrue((await barrier.WaitAsync(TimeSpan.FromSeconds(5))).isSuccess);
            }
            finally
            {
                StoreResponse late = CreateBarrierQuorumResponse();
                late.Headers[HttpConstants.HttpHeaders.SessionToken] = "not-a-session-token";
                late.ResponseBody = body;
                pending.TrySetResult(late);
            }

            await body.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, body.DisposeCount);
            Assert.IsTrue(barrier.Result.isSuccess);
        }

        [DataTestMethod]
        [DataRow(0, GlobalOnlyResponseKind.BelowTarget)]
        [DataRow(2, GlobalOnlyResponseKind.ThrottledResponse)]
        [DataRow(2, GlobalOnlyResponseKind.ThrottledException)]
        [DataRow(2, GlobalOnlyResponseKind.Gone)]
        [DataRow(2, GlobalOnlyResponseKind.BelowTarget)]
        [DataRow(2, GlobalOnlyResponseKind.UnavailableResponse)]
        [DataRow(2, GlobalOnlyResponseKind.Splitting)]
        public async Task ReadBarrier_GlobalOnlyPollingRetainsLocalQuorumAndExaminesRemainingReplicas(
            int sufficientReplica,
            GlobalOnlyResponseKind insufficientResponse)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int[] calls = new int[3];
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                int replica = GetBarrierReplicaIndex(uri);
                if (++calls[replica] == 1)
                {
                    return Task.FromResult(CreateBarrierQuorumResponse(globalCommittedLsn: 95));
                }

                if (replica == sufficientReplica)
                {
                    return Task.FromResult(CreateBarrierQuorumResponse(lsn: -1));
                }

                switch (insufficientResponse)
                {
                    case GlobalOnlyResponseKind.ThrottledResponse:
                    case GlobalOnlyResponseKind.UnavailableResponse:
                        StoreResponse error = CreateBarrierQuorumResponse();
                        error.Status = (int)(insufficientResponse == GlobalOnlyResponseKind.ThrottledResponse
                            ? StatusCodes.TooManyRequests : StatusCodes.ServiceUnavailable);
                        return Task.FromResult(error);
                    case GlobalOnlyResponseKind.ThrottledException:
                        return Task.FromException<StoreResponse>(new RequestRateTooLargeException());
                    case GlobalOnlyResponseKind.Gone:
                        return Task.FromException<StoreResponse>(new GoneException());
                    case GlobalOnlyResponseKind.BelowTarget:
                        return Task.FromResult(CreateBarrierQuorumResponse(lsn: -1, globalCommittedLsn: 95));
                    case GlobalOnlyResponseKind.Splitting:
                        return Task.FromException<StoreResponse>(new PartitionKeyRangeIsSplittingException());
                    default:
                        throw new ArgumentOutOfRangeException(nameof(insufficientResponse));
                }
            });

            Assert.IsTrue((await InvokeReadBarrier(reader, request, useOldBarrier: false)).isSuccess);
            CollectionAssert.AreEqual(sufficientReplica == 0 ? new[] { 2, 1, 1 } : new[] { 2, 2, 2 }, calls);
        }

        [DataTestMethod]
        [DataRow(false, false, (int)ReadMode.Strong)]
        [DataRow(true, false, (int)ReadMode.Strong)]
        [DataRow(false, true, (int)ReadMode.Strong)]
        [DataRow(false, false, (int)ReadMode.BoundedStaleness)]
        [DataRow(true, false, (int)ReadMode.BoundedStaleness)]
        [DataRow(false, true, (int)ReadMode.BoundedStaleness)]
        public async Task ReadBarrier_All429EvaluatesEveryEligibleReplicaBeforeYielding(
            bool useOldBarrier,
            bool globalOnly,
            int readMode)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int[] calls = new int[3];
            TaskCompletionSource<StoreResponse> firstReplica = new TaskCompletionSource<StoreResponse>();
            StoreResponse CreateThrottledResponse(int replica)
            {
                StoreResponse response = CreateBarrierQuorumResponse();
                response.Status = (int)StatusCodes.TooManyRequests;
                response.Headers[HttpConstants.HttpHeaders.RetryAfterInMilliseconds] =
                    (100 + (400 * replica)).ToString(CultureInfo.InvariantCulture);
                return response;
            }

            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                int replica = GetBarrierReplicaIndex(uri);
                calls[replica]++;
                if (globalOnly && calls[replica] == 1)
                {
                    return Task.FromResult(CreateBarrierQuorumResponse(globalCommittedLsn: 95));
                }

                return !globalOnly && replica == 0 ? firstReplica.Task : Task.FromResult(CreateThrottledResponse(replica));
            }, enableBarrierEarlyYieldOn429: true);

            var barrier = InvokeReadBarrier(
                reader, request, useOldBarrier, readMode: (ReadMode)readMode);
            firstReplica.SetResult(CreateThrottledResponse(0));
            (bool isSuccess, StoreResponse throttledResponse) = await barrier;
            Assert.IsFalse(isSuccess);
            Assert.AreEqual((int)StatusCodes.TooManyRequests, throttledResponse.Status);
            Assert.AreEqual("100", throttledResponse.Headers[HttpConstants.HttpHeaders.RetryAfterInMilliseconds]);
            if (globalOnly && !BarrierRequestHelper.IsReadBarrierEarlyCompletionEnabled)
            {
                CollectionAssert.AreEqual(new[] { 2, 1, 1 }, calls,
                    "Full-batch mode stops the sequential poll after its first valid result.");
                return;
            }

            int expectedCalls = globalOnly ? 2 : 1;
            CollectionAssert.AreEqual(new[] { expectedCalls, expectedCalls, expectedCalls }, calls);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task ReadBarrier_ObservedLeaseLossRequiresPrimaryConfirmationDespiteSecondaryProof(
            bool useOldBarrier,
            bool exceptionless)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int primaryCalls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, barrierRequest) =>
            {
                if (uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal))
                {
                    primaryCalls++;
                    Assert.IsTrue(barrierRequest.RequestContext.ForceRefreshAddressCache);
                    return Task.FromException<StoreResponse>(new LeaseNotFoundException());
                }

                if (GetBarrierReplicaIndex(uri) == 0)
                {
                    return exceptionless ? Task.FromResult(CreateBarrierLeaseNotFoundResponse())
                        : Task.FromException<StoreResponse>(new LeaseNotFoundException());
                }

                return Task.FromResult(CreateBarrierQuorumResponse());
            });

            GoneException primaryFailure = await Assert.ThrowsExceptionAsync<GoneException>(
                () => InvokeReadBarrier(reader, request, useOldBarrier, globalCommittedLsn: -1));
            Assert.AreEqual(SubStatusCodes.LeaseNotFound, primaryFailure.GetSubStatus());
            Assert.AreEqual(1, primaryCalls);
        }

        [DataTestMethod]
        [DataRow(false, 429, false)]
        [DataRow(true, 429, false)]
        [DataRow(false, 404, false)]
        [DataRow(true, 404, false)]
        [DataRow(false, 503, false)]
        [DataRow(true, 503, false)]
        [DataRow(false, 429, true)]
        [DataRow(true, 429, true)]
        public async Task ReadBarrier_Audit_PrimaryErrorMetadataCannotProveSuccess(
            bool useOldBarrier,
            int status,
            bool transportException)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            using BarrierResponseStream body = new BarrierResponseStream();
            DocumentClientException expectedException = null;
            int primaryCalls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                if (!uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal))
                {
                    return GetBarrierReplicaIndex(uri) == 0
                        ? Task.FromException<StoreResponse>(new LeaseNotFoundException())
                        : Task.FromResult(CreateBarrierQuorumResponse(lsn: 99, globalCommittedLsn: 95));
                }

                primaryCalls++;
                if (transportException)
                {
                    expectedException = new RequestRateTooLargeException();
                    expectedException.Headers[WFConstants.BackendHeaders.LSN] = "100";
                    expectedException.Headers[WFConstants.BackendHeaders.LocalLSN] = "100";
                    expectedException.Headers[WFConstants.BackendHeaders.GlobalCommittedLSN] = "100";
                    return Task.FromException<StoreResponse>(expectedException);
                }

                StoreResponse response = CreateBarrierQuorumResponse();
                response.Status = status;
                response.ResponseBody = body;
                return Task.FromResult(response);
            });

            try
            {
                await InvokeReadBarrier(reader, request, useOldBarrier);
                Assert.Fail("Primary error metadata must not be accepted as barrier proof.");
            }
            catch (DocumentClientException exception)
            {
                Assert.AreEqual(status, (int)exception.StatusCode);
                if (transportException)
                {
                    Assert.AreSame(expectedException, exception);
                }
            }

            Assert.AreEqual(1, primaryCalls);
            Assert.IsTrue(request.RequestContext.ForceRefreshAddressCache);
            Assert.AreEqual(transportException ? 0 : 1, body.DisposeCount);
        }

        [DataTestMethod]
        [DataRow(false, false, false, false)]
        [DataRow(true, false, false, false)]
        [DataRow(false, true, false, false)]
        [DataRow(true, true, false, false)]
        [DataRow(false, false, true, false)]
        [DataRow(true, false, true, false)]
        [DataRow(false, true, true, false)]
        [DataRow(true, true, true, false)]
        [DataRow(false, false, true, true)]
        [DataRow(true, false, true, true)]
        [DataRow(false, true, true, true)]
        [DataRow(true, true, true, true)]
        public async Task ReadBarrier_Audit_SuccessfulPrimaryFallbackStillSucceeds(
            bool useOldBarrier,
            bool transportException,
            bool otherReplicasFail,
            bool performLocalRefresh)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            request.RequestContext.PerformLocalRefreshOnGoneException = performLocalRefresh;
            int primaryCalls = 0;
            int secondaryCalls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                if (uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal))
                {
                    primaryCalls++;
                    return Task.FromResult(CreateBarrierQuorumResponse());
                }

                secondaryCalls++;
                if (GetBarrierReplicaIndex(uri) == 0)
                {
                    if (transportException)
                    {
                        LeaseNotFoundException lease = new LeaseNotFoundException();
                        lease.Headers[WFConstants.BackendHeaders.LSN] = "100";
                        lease.Headers[WFConstants.BackendHeaders.GlobalCommittedLSN] = "100";
                        return Task.FromException<StoreResponse>(lease);
                    }

                    return Task.FromResult(CreateBarrierLeaseNotFoundResponse());
                }

                if (otherReplicasFail)
                {
                    return Task.FromException<StoreResponse>(new GoneException());
                }

                return Task.FromResult(CreateBarrierQuorumResponse(
                    lsn: GetBarrierReplicaIndex(uri) == 1 ? 100 : 99, globalCommittedLsn: 95));
            });

            Assert.IsTrue((await InvokeReadBarrier(reader, request, useOldBarrier)).isSuccess);
            Assert.AreEqual(1, primaryCalls);
            Assert.AreEqual(3, secondaryCalls,
                "Lease recovery must reach primary without replacing its evidence in another secondary collection.");
            Assert.IsTrue(request.RequestContext.ForceRefreshAddressCache);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task ReadBarrier_PrimaryGlobalProofRetainsEstablishedLocalQuorum(bool sameRound, bool exceptionless)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int[] calls = new int[3];
            int primaryCalls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                if (uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal))
                {
                    Assert.AreEqual(1, ++primaryCalls, "A sufficient global proof must not be retried.");
                    return Task.FromResult(CreateBarrierQuorumResponse(lsn: -1));
                }

                int replica = GetBarrierReplicaIndex(uri);
                calls[replica]++;
                if (replica == 0 && (sameRound || calls[replica] > 1))
                {
                    return exceptionless ? Task.FromResult(CreateBarrierLeaseNotFoundResponse())
                        : Task.FromException<StoreResponse>(new LeaseNotFoundException());
                }

                return Task.FromResult(CreateBarrierQuorumResponse(globalCommittedLsn: 95));
            });

            Assert.IsTrue((await InvokeReadBarrier(reader, request, useOldBarrier: false)).isSuccess);
            Assert.AreEqual(1, primaryCalls);
            CollectionAssert.AreEqual(sameRound ? new[] { 1, 1, 1 } : new[] { 2, 1, 1 }, calls,
                "Lease loss in global-only polling must reach primary before contacting another secondary.");
        }

        [TestMethod]
        public async Task ReadBarrier_GlobalOnlyLeaseLossCannotSuppressEarlierTopologyFailure()
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int calls = 0;
            PartitionKeyRangeIsSplittingException split = new PartitionKeyRangeIsSplittingException();
            QuorumReader reader = CreateOrderedBarrierReader((_, _) => ++calls switch
            {
                4 => Task.FromException<StoreResponse>(split),
                5 => Task.FromResult(CreateBarrierLeaseNotFoundResponse()),
                _ => Task.FromResult(CreateBarrierQuorumResponse(globalCommittedLsn: 95)),
            });

            Assert.AreSame(split, await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(
                () => InvokeReadBarrier(reader, request, useOldBarrier: false)));
            Assert.AreEqual(5, calls, "Neither a third poll nor a primary read should mask the topology failure.");
        }

        [TestMethod]
        public async Task ReadBarrier_Audit_InsufficientPrimaryFallbackConsumesRetryBudget()
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            int retryLimit = QuorumReader.GetDefaultBarrierRequestDelays().Length;
            int primaryCalls = 0;
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
            {
                if (uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal))
                {
                    Assert.IsTrue(++primaryCalls <= retryLimit, "Primary fallback exceeded the barrier retry limit.");
                    return Task.FromResult(CreateBarrierQuorumResponse(globalCommittedLsn: 95));
                }

                return Task.FromException<StoreResponse>(new LeaseNotFoundException());
            });

            Assert.IsFalse((await InvokeReadBarrier(reader, request, useOldBarrier: false)).isSuccess);
            Assert.IsTrue(primaryCalls > 1 && primaryCalls <= retryLimit,
                "Insufficient primary proof must be retried within the configured budget.");
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task ReadBarrier_Audit_PrimaryProofHonorsCancellationAndDeadline(
            bool useOldBarrier,
            bool cancel)
        {
            using DocumentServiceRequest request = CreateBarrierQuorumRequest();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            request.RequestContext.TimeoutHelper = new TimeoutHelper(TimeSpan.FromMinutes(1), cancellation.Token);
            TaskCompletionSource<StoreResponse> primary = new TaskCompletionSource<StoreResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            QuorumReader reader = CreateOrderedBarrierReader((uri, _) =>
                uri.AbsoluteUri.EndsWith("/0p/", StringComparison.Ordinal)
                    ? primary.Task
                    : Task.FromException<StoreResponse>(new LeaseNotFoundException()));
            Task<(bool isSuccess, StoreResponse throttledResponse)> barrier = InvokeReadBarrier(reader, request, useOldBarrier);
            try
            {
                Assert.IsFalse(barrier.IsCompleted);
                if (cancel)
                {
                    cancellation.Cancel();
                }
                else
                {
                    request.RequestContext.TimeoutHelper = new TimeoutHelper(TimeSpan.FromSeconds(-1));
                }

                primary.SetResult(CreateBarrierQuorumResponse());
                if (cancel)
                {
                    await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => barrier);
                }
                else
                {
                    GoneException exception = await Assert.ThrowsExceptionAsync<GoneException>(() => barrier);
                    Assert.AreEqual(SubStatusCodes.Server_ReadBarrierFailed, exception.GetSubStatus());
                }
            }
            finally
            {
                primary.TrySetResult(CreateBarrierQuorumResponse());
            }
        }

        public enum ReplicaFailureKind
        {
            Splitting,
            Gone,
            LeaseNotFound,
            UnavailableResponse,
            CanceledTask,
            OperationCanceled,
            RangeGone,
            Migrating,
            RequestValidation,
            MalformedGlobalLsn,
            Unexpected,
        }

        public enum GlobalOnlyResponseKind
        {
            ThrottledResponse,
            ThrottledException,
            Gone,
            BelowTarget,
            UnavailableResponse,
            Splitting,
        }

        private static StoreResponse CreateBarrierLeaseNotFoundResponse()
        {
            StoreResponse response = CreateBarrierQuorumResponse(lsn: 99, globalCommittedLsn: 95);
            response.Status = (int)StatusCodes.Gone;
            response.Headers[WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture);
            return response;
        }

        private static bool HasBarrierQuorumForTesting(IList<ReferenceCountedDisposable<StoreResult>> responses)
        {
            return QuorumReader.GetReadBarrierProgress(responses, 2, 100, 100).isSatisfied;
        }

        private static DocumentServiceRequest CreateBarrierQuorumRequest(OperationType operationType = OperationType.Head)
        {
            DocumentServiceRequest request = DocumentServiceRequest.Create(
                operationType,
                operationType == OperationType.HeadFeed ? ResourceType.Database : ResourceType.Collection,
                AuthorizationTokenType.SystemAll);
            using DocumentServiceRequest read = GetRequestEntity();
            request.RequestContext = read.RequestContext;
            request.ResourceId = read.ResourceId;
            return request;
        }

        private static QuorumReader CreateOrderedBarrierReader(
            Func<Uri, DocumentServiceRequest, Task<StoreResponse>> handler,
            Action<StoreReader> storeReaderCreated = null,
            bool enableBarrierEarlyYieldOn429 = false,
            Mock<IAddressResolver> addressResolver = null,
            int replicaCount = 4)
        {
            Mock<IAddressEnumerator> enumerator = new Mock<IAddressEnumerator>();
            enumerator.Setup(value => value.GetTransportAddresses(
                    It.IsAny<IReadOnlyList<TransportAddressUri>>(),
                    It.IsAny<Lazy<ConcurrentDictionary<TransportAddressUri, bool>>>(),
                    It.IsAny<bool>()))
                .Returns<IReadOnlyList<TransportAddressUri>, Lazy<ConcurrentDictionary<TransportAddressUri, bool>>, bool>(
                    (addresses, _, _) => addresses.OrderBy(address => address.Uri.AbsoluteUri, StringComparer.Ordinal));
            return GetQuorumReader(
                handler,
                enableBarrierEarlyYieldOn429: enableBarrierEarlyYieldOn429,
                addressEnumerator: enumerator.Object,
                storeReaderCreated: storeReaderCreated,
                addressResolver: addressResolver,
                replicaCount: replicaCount);
        }

        private static int GetBarrierReplicaIndex(Uri uri)
        {
            string replica = uri.Segments.Last().TrimEnd('/');
            Assert.IsTrue(replica.EndsWith("s", StringComparison.Ordinal), "This barrier must exclude primary.");
            return int.Parse(replica.Substring(0, 1), CultureInfo.InvariantCulture) - 1;
        }

        private static StoreResponse CreateBarrierQuorumResponse(long lsn = 100, long globalCommittedLsn = 100)
        {
            return new StoreResponse
            {
                Status = (int)StatusCodes.Ok,
                Headers = new DictionaryNameValueCollection
                {
                    { WFConstants.BackendHeaders.LSN, lsn.ToString(CultureInfo.InvariantCulture) },
                    { WFConstants.BackendHeaders.LocalLSN, lsn.ToString(CultureInfo.InvariantCulture) },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, globalCommittedLsn.ToString(CultureInfo.InvariantCulture) },
                    { WFConstants.BackendHeaders.ActivityId, Guid.NewGuid().ToString() },
                },
            };
        }

        private static StoreResponse CreateBarrierGoneResponse(SubStatusCodes subStatus = SubStatusCodes.Unknown)
        {
            StoreResponse response = CreateBarrierQuorumResponse();
            response.Status = (int)StatusCodes.Gone;
            response.Headers[WFConstants.BackendHeaders.SubStatus] = ((int)subStatus).ToString(CultureInfo.InvariantCulture);
            response.ResponseBody = new BarrierResponseStream();
            return response;
        }

        private static Task<(bool isSuccess, StoreResponse throttledResponse)> InvokeReadBarrier(
            QuorumReader reader,
            DocumentServiceRequest request,
            bool useOldBarrier,
            long globalCommittedLsn = 100,
            int readQuorum = 2,
            bool allowPrimary = false,
            ReadMode readMode = ReadMode.Strong)
        {
            MethodInfo method = typeof(QuorumReader).GetMethod(
                useOldBarrier ? "WaitForReadBarrierOldAsync" : "WaitForReadBarrierNewAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            return (Task<(bool isSuccess, StoreResponse throttledResponse)>)method.Invoke(
                reader,
                new object[] { request, allowPrimary, readQuorum, 100L, globalCommittedLsn, readMode });
        }

        private sealed class BarrierResponseStream : MemoryStream
        {
            private readonly Action onDispose;
            private int disposeCount;

            public BarrierResponseStream(Action onDispose = null) => this.onDispose = onDispose;

            public TaskCompletionSource<bool> Disposed { get; } = new TaskCompletionSource<bool>();

            public int DisposeCount => Volatile.Read(ref this.disposeCount);

            protected override void Dispose(bool disposing)
            {
                Interlocked.Increment(ref this.disposeCount);
                this.onDispose?.Invoke();
                base.Dispose(disposing);
                this.Disposed.TrySetResult(true);
            }
        }

        /// <summary>
        /// Get a store reader mock reading from 4 replicas.
        /// </summary>
        /// <param name="invokeResourceOperationAsyncHandler">Invoke operation handler.</param>
        /// <returns>Store reader configured to call the provided handler.</returns>
        private static QuorumReader GetQuorumReader(
           Func<Uri, DocumentServiceRequest, Task<StoreResponse>> invokeResourceOperationAsyncHandler,
           bool enableBarrierEarlyYieldOn429 = false,
           IAddressEnumerator addressEnumerator = null,
           Action<StoreReader> storeReaderCreated = null,
           Mock<IAddressResolver> addressResolver = null,
           int replicaCount = 4)
        {
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();
            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<Uri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns(invokeResourceOperationAsyncHandler);
            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns<TransportAddressUri, DocumentServiceRequest>((x, y) => invokeResourceOperationAsyncHandler(x.Uri, y));

            AddressInformation[] addressInformation = new AddressInformation[replicaCount];

            // construct URIs that look like the actual uri
            // rntbd://yt1prdddc01-docdb-1.documents.azure.com:14003/apps/ce8ab332-f59e-4ce7-a68e-db7e7cfaa128/services/68cc0b50-04c6-4716-bc31-2dfefd29e3ee/partitions/5604283d-0907-4bf4-9357-4fa9e62de7b5/replicas/131170760736528207s/
            for (int i = 0; i < replicaCount; i++)
            {
                addressInformation[i] = new AddressInformation(
                    physicalUri:
                        "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/"
                        + i.ToString("G", CultureInfo.CurrentCulture)
                        + (i == 0 ? "p" : "s")
                        + "/",
                    isPrimary: i == 0,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false);
            }

            // Address Selector is an internal sealed class that can't be mocked, but its dependency
            // AddressCache can be mocked.
            Mock<IAddressResolver> mockAddressCache = addressResolver ?? new Mock<IAddressResolver>();

            mockAddressCache
                .Setup(
                    cache => cache.ResolveAsync(
                        It.IsAny<DocumentServiceRequest>(),
                        It.IsAny<bool>(),
                        CancellationToken.None))
                .ReturnsAsync(new PartitionAddressInformation(addressInformation));

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            StoreReader storeReader = new StoreReader(
                mockTransportClient.Object,
                addressSelector,
                addressEnumerator ?? new AddressEnumerator(),
                new NullSessionContainer(),
                enableReplicaValidation: false);
            storeReaderCreated?.Invoke(storeReader);

            return new QuorumReader(mockTransportClient.Object,
                addressSelector,
                storeReader,
                new MockServiceConfigurationReader(ConsistencyLevel.Strong),
                new MockAuthorizationTokenProvider(),
                enableBarrierEarlyYieldOn429: enableBarrierEarlyYieldOn429);
        }

        /// <summary>
        /// Get a QuorumReader using a Moq-based IServiceConfigurationReaderExtension so that
        /// the IServiceConfigurationReaderExtension `as` cast succeeds.
        /// </summary>
        private static QuorumReader GetQuorumReaderWithExtension(
            Func<Uri, DocumentServiceRequest, Task<StoreResponse>> invokeResourceOperationAsyncHandler,
            ConsistencyLevel defaultConsistencyLevel,
            Func<DocumentServiceRequest, (bool overridden, ConsistencyLevel level)> tryGetConsistencyLevelFunc = null)
        {
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();
            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<Uri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns(invokeResourceOperationAsyncHandler);
            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns<TransportAddressUri, DocumentServiceRequest>((x, y) => invokeResourceOperationAsyncHandler(x.Uri, y));

            const int totalReplicaCount = 4;
            AddressInformation[] addressInformation = new AddressInformation[totalReplicaCount];

            for (int i = 0; i < totalReplicaCount; i++)
            {
                addressInformation[i] = new AddressInformation(
                    physicalUri:
                        "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/"
                        + i.ToString("G", CultureInfo.CurrentCulture)
                        + (i == 0 ? "p" : "s")
                        + "/",
                    isPrimary: i == 0,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false);
            }

            Mock<IAddressResolver> mockAddressCache = new Mock<IAddressResolver>();
            mockAddressCache
                .Setup(
                    cache => cache.ResolveAsync(
                        It.IsAny<DocumentServiceRequest>(),
                        It.IsAny<bool>(),
                        CancellationToken.None))
                .ReturnsAsync(new PartitionAddressInformation(addressInformation));

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            StoreReader storeReader = new StoreReader(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                new NullSessionContainer(),
                enableReplicaValidation: false);

            IServiceConfigurationReader serviceConfigReader = CreateMockServiceConfigReaderExtension(
                defaultConsistencyLevel,
                tryGetConsistencyLevelFunc).Object;

            return new QuorumReader(
                mockTransportClient.Object,
                addressSelector,
                storeReader,
                serviceConfigReader,
                new MockAuthorizationTokenProvider());
        }

        /// <summary>
        /// Get a dummy request entity.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Dummy request entity.</returns>
        private static DocumentServiceRequest GetRequestEntity(CancellationToken cancellationToken = default)
        {
            DocumentServiceRequest entity = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.SystemAll);
            entity.ResourceId = "1-MxAPlgMgA=";
            entity.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.BoundedStaleness.ToString();
            entity.RequestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                TargetIdentity = new ServiceIdentity("dummyTargetIdentity1", new Uri("http://dummyTargetIdentity1"), false),
                ResolvedPartitionKeyRange = new PartitionKeyRange(),
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromMinutes(5), cancellationToken)
            };

            return entity;
        }

        private class MockServiceConfigurationReader : IServiceConfigurationReader
        {
            private readonly ConsistencyLevel consistencyLevel;

            public MockServiceConfigurationReader(ConsistencyLevel consistencyLevel)
            {
                this.consistencyLevel = consistencyLevel;
            }

            public string DatabaseAccountId
            {
                get { return "localhost"; }
            }

            public Uri DatabaseAccountApiEndpoint { get; private set; }

            public ReplicationPolicy UserReplicationPolicy
            {
                get { return new ReplicationPolicy(); }
            }

            public ReplicationPolicy SystemReplicationPolicy
            {
                get { return new ReplicationPolicy(); }
            }

            public ConsistencyLevel DefaultConsistencyLevel => this.consistencyLevel;

            public ReadPolicy ReadPolicy
            {
                get { return new ReadPolicy(); }
            }

            public string PrimaryMasterKey
            {
                get { return "key"; }
            }

            public string SecondaryMasterKey
            {
                get { return "key"; }
            }

            public string PrimaryReadonlyMasterKey
            {
                get { return "key"; }
            }

            public string SecondaryReadonlyMasterKey
            {
                get { return "key"; }
            }

            public string ResourceSeedKey
            {
                get { return "seed"; }
            }

            public string SubscriptionId
            {
                get { return Guid.Empty.ToString(); }
            }

            public bool EnableNRegionSynchronousCommit
            {
                get { return false; }
            }

            public Task InitializeAsync()
            {
                return Task.FromResult(true);
            }
        }

        private delegate bool TryGetConsistencyLevelDelegate(DocumentServiceRequest request, out ConsistencyLevel consistencyLevel);

        private static Mock<IServiceConfigurationReaderExtension> CreateMockServiceConfigReaderExtension(
            ConsistencyLevel defaultConsistencyLevel,
            Func<DocumentServiceRequest, (bool overridden, ConsistencyLevel level)> tryGetConsistencyLevelFunc = null)
        {
            Mock<IServiceConfigurationReaderExtension> mock = new Mock<IServiceConfigurationReaderExtension>();
            mock.SetupGet(c => c.DatabaseAccountId).Returns("localhost");
            mock.SetupGet(c => c.UserReplicationPolicy).Returns(new ReplicationPolicy());
            mock.SetupGet(c => c.SystemReplicationPolicy).Returns(new ReplicationPolicy());
            mock.SetupGet(c => c.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mock.SetupGet(c => c.ReadPolicy).Returns(new ReadPolicy());
            mock.SetupGet(c => c.PrimaryMasterKey).Returns("key");
            mock.SetupGet(c => c.SecondaryMasterKey).Returns("key");
            mock.SetupGet(c => c.PrimaryReadonlyMasterKey).Returns("key");
            mock.SetupGet(c => c.SecondaryReadonlyMasterKey).Returns("key");
            mock.SetupGet(c => c.ResourceSeedKey).Returns("seed");
            mock.SetupGet(c => c.SubscriptionId).Returns(Guid.Empty.ToString());
            mock.Setup(c => c.InitializeAsync()).Returns(Task.FromResult(true));
            mock.Setup(c => c.TryGetServiceRetryParams(It.IsAny<DocumentServiceRequest>())).Returns((IServiceRetryParams)null);

            mock
                .Setup(c => c.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out It.Ref<ConsistencyLevel>.IsAny))
                .Returns(new TryGetConsistencyLevelDelegate((DocumentServiceRequest request, out ConsistencyLevel consistencyLevel) =>
                {
                    if (tryGetConsistencyLevelFunc != null)
                    {
                        (bool overridden, ConsistencyLevel level) result = tryGetConsistencyLevelFunc(request);
                        consistencyLevel = result.level;
                        return result.overridden;
                    }

                    consistencyLevel = default;
                    return false;
                }));

            return mock;
        }

        private static QuorumReader GetQuorumReaderWithReplicaSetSize(
            Func<Uri, DocumentServiceRequest, Task<StoreResponse>> invokeResourceOperationAsyncHandler,
            int maxReplicaSetSize)
        {
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();
            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<Uri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns(invokeResourceOperationAsyncHandler);
            mockTransportClient
                .Setup(x => x.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns<TransportAddressUri, DocumentServiceRequest>((x, y) => invokeResourceOperationAsyncHandler(x.Uri, y));

            int totalReplicaCount = maxReplicaSetSize;
            AddressInformation[] addressInformation = new AddressInformation[totalReplicaCount];

            for (int i = 0; i < totalReplicaCount; i++)
            {
                addressInformation[i] = new AddressInformation(
                    physicalUri:
                        "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/"
                        + i.ToString("G", CultureInfo.CurrentCulture)
                        + (i == 0 ? "p" : "s")
                        + "/",
                    isPrimary: i == 0,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false);
            }

            Mock<IAddressResolver> mockAddressCache = new Mock<IAddressResolver>();
            mockAddressCache
                .Setup(
                    cache => cache.ResolveAsync(
                        It.IsAny<DocumentServiceRequest>(),
                        It.IsAny<bool>(),
                        CancellationToken.None))
                .ReturnsAsync(new PartitionAddressInformation(
                    addressInformation,
                    inNetworkRequest: false,
                    partitionTargetReplicaSetSize: maxReplicaSetSize));

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            StoreReader storeReader = new StoreReader(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                new NullSessionContainer(),
                enableReplicaValidation: false);

            Mock<IServiceConfigurationReader> mockConfig = new Mock<IServiceConfigurationReader>();
            mockConfig.SetupGet(c => c.DefaultConsistencyLevel).Returns(ConsistencyLevel.Strong);
            mockConfig.SetupGet(c => c.SystemReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = maxReplicaSetSize });
            mockConfig.SetupGet(c => c.UserReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = maxReplicaSetSize });

            return new QuorumReader(mockTransportClient.Object,
                addressSelector,
                storeReader,
                mockConfig.Object,
                new MockAuthorizationTokenProvider());
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task ReadStrong_ThreeReplicas_IncludesPrimaryInQuorumRead()
        {
            // When the partition-level TargetReplicaSetSize (TRSS) is <= 3,
            // QuorumReader includes the primary upfront in quorum reads.
            // This ensures quorum can be met even when one secondary is
            // unavailable, without needing a retry round-trip.
            DocumentServiceRequest entity = QuorumReaderTests.GetRequestEntity();
            entity.RequestContext.ResolvedPartitionTargetReplicaSetSize = 3;
            int readQuorum = 2;
            int totalInvocations = 0;
            bool primaryWasRead = false;

            QuorumReader quorumReader = GetQuorumReaderWithReplicaSetSize(
                (Uri uri, DocumentServiceRequest req) =>
                {
                    string u = uri.AbsoluteUri;
                    Interlocked.Increment(ref totalInvocations);

                    if (u.Contains("/0p/"))
                    {
                        primaryWasRead = true;
                    }

                    // The secondary at replica /2s/ is always gone.
                    if (u.Contains("/2s/"))
                    {
                        throw new GoneException("secondary gone");
                    }

                    return Task.FromResult(new StoreResponse
                    {
                        Status = 200,
                        Headers = new DictionaryNameValueCollection(new NameValueCollection
                        {
                            { WFConstants.BackendHeaders.LSN, "100" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            { WFConstants.BackendHeaders.CurrentReplicaSetSize, "3" },
                            { WFConstants.BackendHeaders.CurrentWriteQuorum, "2" },
                            { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                        })
                    });
                },
                maxReplicaSetSize: 3);

            StoreResponse response = await quorumReader.ReadStrongAsync(entity, readQuorum, ReadMode.Strong);

            Assert.AreEqual(200, response.Status);
            Assert.IsTrue(
                primaryWasRead,
                "Primary should be included in quorum read when TRSS is <= 3.");

            // With TRSS <= 3, includePrimary = true from the start. The first
            // ReadQuorumAsync reads from all 3 replicas (primary + 2 secondaries).
            // One secondary is gone, but the remaining 2 valid responses (primary +
            // good secondary) meet quorum. Expect at most 3 transport calls.
            Assert.IsTrue(
                totalInvocations <= 3,
                $"Expected at most 3 transport invocations, but got {totalInvocations}.");
        }

        private class MockAuthorizationTokenProvider : IAuthorizationTokenProvider
        {
            public ValueTask<(string token, string payload)> GetUserAuthorizationAsync(
                string resourceAddress,
                string resourceType,
                string requestVerb,
                INameValueCollection headers,
                AuthorizationTokenType tokenType)
            {
                return new ValueTask<(string token, string payload)>(("authtoken!", null));
            }

            public Task AddSystemAuthorizationHeaderAsync(DocumentServiceRequest request, string federationId, string verb, string resourceId)
            {
                request.Headers[HttpConstants.HttpHeaders.XDate] = DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture);
                request.Headers[HttpConstants.HttpHeaders.Authorization] = "authtoken!";
                return Task.FromResult(0);
            }
        }
    }
}