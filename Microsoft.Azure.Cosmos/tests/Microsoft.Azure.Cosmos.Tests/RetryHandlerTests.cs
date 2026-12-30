//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using global::Azure;
    using Microsoft.Azure.Cosmos.Handlers;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class RetryHandlerTests
    {
        private static readonly Uri TestUri = new Uri("https://dummy.documents.azure.com:443/dbs");

        [TestMethod]
        [Timeout(10000)]
        public async Task CosmosClient_WriteForbidden_RefreshesAccountAndRetriesOnNewWriteRegion()
        {
            const string accountName = "writeforbidden";
            const string region1 = "https://writeforbidden-eastus.documents.azure.com/";
            const string region2 = "https://writeforbidden-westus.documents.azure.com/";
            List<AccountRegion> regions = new()
            {
                new AccountRegion { Name = Regions.EastUS, Endpoint = region1 },
                new AccountRegion { Name = Regions.WestUS, Endpoint = region2 }
            };
            Mock<IHttpHandler> http = new(MockBehavior.Strict);
            List<Uri> writes = new();
            int accountRefreshesAfterFailure = 0;
            bool failedWrite = false;
            http.Setup(h => h.SendAsync(
                It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Get && r.RequestUri.AbsolutePath == "/"),
                It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>((request, token) =>
                {
                    if (failedWrite)
                    {
                        accountRefreshesAfterFailure++;
                    }

                    return Task.FromResult(MockSetupsHelper.CreateAccount(
                        accountName,
                        new List<AccountRegion> { regions[failedWrite ? 1 : 0] },
                        regions,
                        shouldEnablePPAF: false,
                        consistencyLevel: Cosmos.ConsistencyLevel.Session));
                });
            MockSetupsHelper.SetupContainerProperties(http, region1.TrimEnd('/'), "db", "coll", "ccZ1ANCszwk=");

            http.Setup(h => h.SendAsync(
                It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Post && r.RequestUri.AbsolutePath == "/dbs/db/colls/coll/docs"),
                It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>((request, token) =>
                {
                    writes.Add(new Uri(request.RequestUri.GetLeftPart(UriPartial.Authority)));
                    if (request.RequestUri.Host == new Uri(region1).Host)
                    {
                        failedWrite = true;
                        HttpResponseMessage forbidden = new(HttpStatusCode.Forbidden)
                        {
                            Content = new StringContent("{\"code\":\"Forbidden\",\"message\":\"Write region changed\"}")
                        };
                        forbidden.Headers.Add(WFConstants.BackendHeaders.SubStatus, "3");
                        return Task.FromResult(forbidden);
                    }

                    Assert.AreEqual(new Uri(region2).Host, request.RequestUri.Host);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                    {
                        Content = new StringContent("{\"id\":\"item\",\"pk\":\"pk\"}")
                    });
                });

            using CosmosClient client = new(
                $"https://{accountName}.documents.azure.com/",
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions
                {
                    ConnectionMode = ConnectionMode.Gateway,
                    HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(http.Object))
                });
            using MemoryStream payload = new(Encoding.UTF8.GetBytes("{\"id\":\"item\",\"pk\":\"pk\"}"));
            using ResponseMessage response = await client.GetContainer("db", "coll").CreateItemStreamAsync(
                payload,
                new Cosmos.PartitionKey("pk"));

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            CollectionAssert.AreEqual(new[] { new Uri(region1), new Uri(region2) }, writes);
            Assert.AreEqual(1, accountRefreshesAfterFailure);
            CollectionAssert.AreEquivalent(
                new[] { Regions.EastUS, Regions.WestUS },
                response.Diagnostics.GetContactedRegions().Select(r => r.regionName).ToArray());
            http.VerifyAll();
        }

        private sealed class RetryPolicyFactoryDocumentClient : MockDocumentClient
        {
            private readonly IRetryPolicyFactory retryPolicyFactory;

            public RetryPolicyFactoryDocumentClient(IRetryPolicyFactory retryPolicyFactory)
            {
                this.retryPolicyFactory = retryPolicyFactory;
            }

            internal override IRetryPolicyFactory ResetSessionTokenRetryPolicy => this.retryPolicyFactory;
        }

        [TestMethod]
        public async Task ValidateQueryPlanDoesNotThrowExceptionForOverlappingRanges()
        {
            await this.ValidateOverlappingRangesBehaviorAsync(
                operationType: OperationType.QueryPlan,
                shouldThrowGoneException: false);
        }

        [TestMethod]
        public async Task ValidateQueryThrowsGoneExceptionForOverlappingRanges()
        {
            await this.ValidateOverlappingRangesBehaviorAsync(
                operationType: OperationType.Query,
                shouldThrowGoneException: true);
        }

        private async Task ValidateOverlappingRangesBehaviorAsync(
            OperationType operationType,
            bool shouldThrowGoneException)
        {
            // Create overlapping ranges for the test
            List<PartitionKeyRange> overlappingRanges = new List<PartitionKeyRange>
            {
                new PartitionKeyRange { Id = "0", MinInclusive = "0D4DC2CD8F49C65A8E0C5306B61B4343", MaxExclusive = "0DCEB8CE51C6BFE84F4BD9409F69B9BB2164DEBD78C50C850E0C1E3E3F0579ED" },
                new PartitionKeyRange { Id = "1", MinInclusive = "0DCEB8CE51C6BFE84F4BD9409F69B9BB2164DEBD78C50C850E0C1E3E3F0579ED", MaxExclusive = "1080F600C27CF98DC13F8639E94E7676" }
            };

            // Create a custom document client with our TestPartitionKeyRangeCache
            var testPartitionKeyRangeCache = new TestPartitionKeyRangeCache(overlappingRanges);
            var customDocClient = new CustomMockDocumentClient(testPartitionKeyRangeCache);

            // Create CosmosClient with our custom document client
            using CosmosClient client = new CosmosClient(
                "https://localhost:8081",
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                customDocClient);

            // Create mock container 
            Mock<ContainerInternal> containerMock = MockCosmosUtil.CreateMockContainer("testDb", "testColl");

            // Setup container properties
            ContainerProperties containerProps = new ContainerProperties("testColl", "/pk");
            var resourceIdProperty = typeof(ContainerProperties).GetProperty(
                "ResourceId",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            resourceIdProperty.SetValue(containerProps, "testCollRid");

            // Set up additional mocks as needed
            containerMock.Setup(c => c.GetCachedContainerPropertiesAsync(
                It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(containerProps);

            Mock<Cosmos.Database> databaseMock = new Mock<Cosmos.Database>();
            databaseMock.Setup(d => d.Id).Returns("testDb");
            containerMock.Setup(c => c.Database).Returns(databaseMock.Object);

            // FeedRangeEpk for the test - use a range that overlaps both partition key ranges
            FeedRangeEpk feedRange = new FeedRangeEpk(new Documents.Routing.Range<string>(
                "0DCEB8CE51C6BFE84F4BD9409F69B9BB",
                "0DCEB8CE51C6BFE84F4BD9409F69B9BBFF", 
                true, false));

            RequestInvokerHandler invoker = new RequestInvokerHandler(client, null, null, null, null)
            {
                InnerHandler = new TestHandler((request, token) => TestHandler.ReturnSuccess())
            };

            // Act
            ResponseMessage response = await invoker.SendAsync(
                "dbs/testDb/colls/testColl",
                ResourceType.Document,
                operationType,
                null,
                containerMock.Object,
                feedRange,
                null,
                null,
                NoOpTrace.Singleton,
                CancellationToken.None);

            // Assert
            Assert.IsNotNull(response, "Response should not be null.");

            if (shouldThrowGoneException)
            {
                Assert.IsFalse(response.IsSuccessStatusCode, "Expected a failure status code for Query operation.");
                Assert.AreEqual(HttpStatusCode.Gone, response.StatusCode, "Expected a 410 Gone status code.");
                Assert.AreEqual((int)SubStatusCodes.PartitionKeyRangeGone, (int)response.Headers.SubStatusCode, "Expected PartitionKeyRangeGone sub-status code.");
            }
            else
            {
                Assert.IsTrue(response.IsSuccessStatusCode, $"Expected a successful status code, but got {response.StatusCode}.");
            }
        }

        // Custom MockDocumentClient that allows injecting our TestPartitionKeyRangeCache
        private class CustomMockDocumentClient : MockDocumentClient
        {
            private readonly TestPartitionKeyRangeCache testPartitionKeyRangeCache;

            public CustomMockDocumentClient(TestPartitionKeyRangeCache testPartitionKeyRangeCache)
                : base(new ConnectionPolicy())
            {
                this.testPartitionKeyRangeCache = testPartitionKeyRangeCache;
            }

            internal override Task<PartitionKeyRangeCache> GetPartitionKeyRangeCacheAsync(ITrace trace)
            {
                return Task.FromResult<PartitionKeyRangeCache>(this.testPartitionKeyRangeCache);
            }
        }

        private class TestPartitionKeyRangeCache : PartitionKeyRangeCache
        {
            private readonly IReadOnlyList<PartitionKeyRange> overlappingRanges;

            public TestPartitionKeyRangeCache(IReadOnlyList<PartitionKeyRange> overlappingRanges)
                : base(null, null, null, null, false, false) // Pass nulls or mocks as needed for base constructor
            {
                this.overlappingRanges = overlappingRanges;
            }

            public override Task<IReadOnlyList<PartitionKeyRange>> TryGetOverlappingRangesAsync(
                string collectionRid,
                Documents.Routing.Range<string> range,
                ITrace trace,
                bool forceRefresh)
            {
                return Task.FromResult(this.overlappingRanges);
            }
        }


        [TestMethod]
        public async Task RetryHandlerDoesNotRetryOnSuccess()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            RetryHandler retryHandler = new RetryHandler(client);
            int handlerCalls = 0;
            int expectedHandlerCalls = 1;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                handlerCalls++;
                return TestHandler.ReturnSuccess();
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Delete, RetryHandlerTests.TestUri);
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            await invoker.SendAsync(requestMessage, new CancellationToken());
            Assert.AreEqual(expectedHandlerCalls, handlerCalls);
        }

        [TestMethod]
        public async Task RetryHandlerRetriesOn429()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            RetryHandler retryHandler = new RetryHandler(client);
            int handlerCalls = 0;
            int expectedHandlerCalls = 2;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                if (handlerCalls == 0)
                {
                    handlerCalls++;
                    return TestHandler.ReturnStatusCode((HttpStatusCode)StatusCodes.TooManyRequests);
                }

                handlerCalls++;
                return TestHandler.ReturnSuccess();
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Delete, RetryHandlerTests.TestUri);
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            await invoker.SendAsync(requestMessage, new CancellationToken());
            Assert.AreEqual(expectedHandlerCalls, handlerCalls);
        }

        [TestMethod]
        [ExpectedException(typeof(Exception))]
        public async Task RetryHandlerDoesNotRetryOnException()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            RetryHandler retryHandler = new RetryHandler(client);
            int handlerCalls = 0;
            int expectedHandlerCalls = 2;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                handlerCalls++;
                if (handlerCalls == expectedHandlerCalls)
                {
                    Assert.Fail("Should not retry on exception.");
                }

                throw new Exception("You shall not retry.");
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"));
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task RetryHandlerHttpClientExceptionRefreshesLocations()
        {
            using DocumentClient dc = new MockDocumentClient(RetryHandlerTests.TestUri, MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey);
            using CosmosClient client = new CosmosClient(
                RetryHandlerTests.TestUri.OriginalString,
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                dc);

            Mock<IDocumentClientRetryPolicy> mockClientRetryPolicy = new Mock<IDocumentClientRetryPolicy>();

            mockClientRetryPolicy.Setup(m => m.ShouldRetryAsync(It.IsAny<Exception>(), It.IsAny<CancellationToken>()))
                .Returns<Exception, CancellationToken>((ex, tooken) => Task.FromResult(ShouldRetryResult.RetryAfter(TimeSpan.FromMilliseconds(1))));

            Mock<IRetryPolicyFactory> mockRetryPolicy = new Mock<IRetryPolicyFactory>();
            mockRetryPolicy.Setup(m => m.GetRequestPolicy())
                .Returns(() => mockClientRetryPolicy.Object);

            RetryHandler retryHandler = new RetryHandler(client);
            int handlerCalls = 0;
            int expectedHandlerCalls = 2;
            TestHandler testHandler = new TestHandler((request, response) =>
            {
                handlerCalls++;
                if (handlerCalls == expectedHandlerCalls)
                {
                    return TestHandler.ReturnSuccess();
                }

                throw new HttpRequestException("DNS or some other network issue");
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"));
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            await invoker.SendAsync(requestMessage, new CancellationToken());
            Assert.AreEqual(expectedHandlerCalls, handlerCalls);
        }

        [TestMethod]
        public async Task GetRetryPolicyAsync_RequestWithoutDispatchTracker_UsesDefaultFactoryOverload()
        {
            Mock<IDocumentClientRetryPolicy> retryPolicy = new();
            Mock<IRetryPolicyFactory> retryPolicyFactory = new();
            retryPolicyFactory.Setup(factory => factory.GetRequestPolicy()).Returns(retryPolicy.Object);

            using DocumentClient documentClient = new RetryPolicyFactoryDocumentClient(retryPolicyFactory.Object);
            using CosmosClient client = new CosmosClient(
                RetryHandlerTests.TestUri.OriginalString,
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                documentClient);

            RetryHandler retryHandler = new(client);

            IDocumentClientRetryPolicy actual = await retryHandler.GetRetryPolicyAsync(new RequestMessage());

            Assert.AreSame(retryPolicy.Object, actual);
            retryPolicyFactory.Verify(factory => factory.GetRequestPolicy(), Times.Once);
            retryPolicyFactory.Verify(
                factory => factory.GetRequestPolicy(It.IsAny<DistributedTransactionDispatchTracker>()),
                Times.Never);
        }

        [TestMethod]
        public async Task GetRetryPolicyAsync_RequestWithDispatchTracker_UsesDtxFactoryOverload()
        {
            DistributedTransactionDispatchTracker dispatchTracker = new DistributedTransactionDispatchTracker(Guid.NewGuid());
            Mock<IDocumentClientRetryPolicy> retryPolicy = new();
            Mock<IRetryPolicyFactory> retryPolicyFactory = new();
            retryPolicyFactory
                .Setup(factory => factory.GetRequestPolicy(dispatchTracker))
                .Returns(retryPolicy.Object);

            using DocumentClient documentClient = new RetryPolicyFactoryDocumentClient(retryPolicyFactory.Object);
            using CosmosClient client = new CosmosClient(
                RetryHandlerTests.TestUri.OriginalString,
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                documentClient);

            RetryHandler retryHandler = new(client);
            using RequestMessage request = new RequestMessage
            {
                DistributedTransactionDispatchTracker = dispatchTracker
            };

            IDocumentClientRetryPolicy actual = await retryHandler.GetRetryPolicyAsync(request);

            Assert.AreSame(retryPolicy.Object, actual);
            retryPolicyFactory.Verify(factory => factory.GetRequestPolicy(dispatchTracker), Times.Once);
            retryPolicyFactory.Verify(factory => factory.GetRequestPolicy(), Times.Never);
        }

        [TestMethod]
        public async Task RetryHandler_DistributedTransactionTracker_ComposesIntoDispatchHeaders()
        {
            using MockDocumentClient documentClient = new();
            documentClient.MockGlobalEndpointManager
                .Setup(manager => manager.GetExactLocation(It.IsAny<Uri>()))
                .Returns("location1");

            using CosmosClient client = new CosmosClient(
                RetryHandlerTests.TestUri.OriginalString,
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                documentClient);

            List<(string IsRetry, string IsCrossRegionRedirect)> dispatchHeaders = new();
            RetryHandler retryHandler = new RetryHandler(client)
            {
                InnerHandler = new TestHandler((request, cancellationToken) =>
                {
                    DocumentServiceRequest serviceRequest = request.ToDocumentServiceRequest();
                    dispatchHeaders.Add((
                        serviceRequest.Headers[DistributedTransactionConstants.IsDtxRetry],
                        serviceRequest.Headers[DistributedTransactionConstants.IsDtxCrossRegionRedirect]));
                    return TestHandler.ReturnSuccess();
                })
            };

            DistributedTransactionDispatchTracker tracker = new DistributedTransactionDispatchTracker(Guid.NewGuid());
            using (RequestMessage request = RetryHandlerTests.CreateDtxRequestMessage(tracker))
            {
                await retryHandler.SendAsync(request, CancellationToken.None);
                await retryHandler.SendAsync(request, CancellationToken.None);
            }

            using (RequestMessage request = RetryHandlerTests.CreateDtxRequestMessage(
                new DistributedTransactionDispatchTracker(Guid.NewGuid())))
            {
                await retryHandler.SendAsync(request, CancellationToken.None);
            }

            using (RequestMessage request = RetryHandlerTests.CreateDtxRequestMessage(dispatchTracker: null, isRead: true))
            {
                await retryHandler.SendAsync(request, CancellationToken.None);
            }

            CollectionAssert.AreEqual(
                new List<(string IsRetry, string IsCrossRegionRedirect)>
                {
                    (bool.FalseString, bool.FalseString),
                    (bool.TrueString, bool.FalseString),
                    (bool.FalseString, bool.FalseString),
                    (null, null),
                },
                dispatchHeaders);
        }

        [TestMethod]
        public async Task RetryHandler_DistributedTransaction_AwaitsDispatchBeforeReusingRequest()
        {
            using MockDocumentClient documentClient = new();
            documentClient.MockGlobalEndpointManager
                .Setup(manager => manager.GetExactLocation(It.IsAny<Uri>()))
                .Returns("location1");
            using CosmosClient client = new(
                RetryHandlerTests.TestUri.OriginalString,
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                documentClient);
            using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
            using ResponseMessage retryResponse = new(HttpStatusCode.TooManyRequests);
            TaskCompletionSource<bool> firstDispatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> releaseFirstDispatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<DocumentServiceRequest> serviceRequests = new();
            List<(string IsRetry, string IsCrossRegionRedirect)> dispatchHeaders = new();
            int activeDispatches = 0;
            int dispatchCount = 0;
            RetryHandler retryHandler = new(client)
            {
                InnerHandler = new TestHandler(async (request, cancellationToken) =>
                {
                    Assert.AreEqual(1, Interlocked.Increment(ref activeDispatches));
                    try
                    {
                        int attempt = Interlocked.Increment(ref dispatchCount);
                        DocumentServiceRequest serviceRequest = request.ToDocumentServiceRequest();
                        serviceRequests.Add(serviceRequest);
                        dispatchHeaders.Add((
                            serviceRequest.Headers[DistributedTransactionConstants.IsDtxRetry],
                            serviceRequest.Headers[DistributedTransactionConstants.IsDtxCrossRegionRedirect]));
                        if (attempt == 1)
                        {
                            firstDispatchStarted.TrySetResult(true);
                            await releaseFirstDispatch.Task.WaitAsync(cancellationToken);
                            return retryResponse;
                        }

                        return await TestHandler.ReturnSuccess();
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeDispatches);
                    }
                })
            };

            using RequestMessage request = CreateDtxRequestMessage(
                new DistributedTransactionDispatchTracker(Guid.NewGuid()));
            Task<ResponseMessage> send = retryHandler.SendAsync(request, cancellation.Token);
            try
            {
                await firstDispatchStarted.Task.WaitAsync(cancellation.Token);
                Assert.AreEqual(1, Volatile.Read(ref dispatchCount));
                Assert.AreEqual(1, Volatile.Read(ref activeDispatches));
                Assert.IsFalse(send.IsCompleted);
            }
            finally
            {
                releaseFirstDispatch.TrySetResult(true);
                using ResponseMessage response = await send.WaitAsync(cancellation.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.AreEqual(0, activeDispatches);
            Assert.AreEqual(2, serviceRequests.Count);
            Assert.AreSame(serviceRequests[0], serviceRequests[1], "Sequential retries reuse the service request.");
            CollectionAssert.AreEqual(
                new[] { (bool.FalseString, bool.FalseString), (bool.TrueString, bool.FalseString) },
                dispatchHeaders);
        }

        [TestMethod]
        public async Task RetryHandlerNoRetryOnAuthError()
        {
            // Every send returns 401: exactly one send proves no retry (a retry would show 2+).
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.Unauthorized, SubStatusCodes.Unknown, OperationType.Read, errorCalls: int.MaxValue);
            Assert.AreEqual(1, calls);
            Assert.AreEqual(HttpStatusCode.Unauthorized, final);
        }

        [TestMethod]
        public async Task RetryHandlerRetriesOnceOnWriteForbiddenThenSucceeds()
        {
            // 403/3 triggers endpoint rediscovery and a retry; it is not a no-retry status.
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.Forbidden, SubStatusCodes.WriteForbidden, OperationType.Create, errorCalls: 1);
            Assert.AreEqual(2, calls);
            Assert.AreEqual(HttpStatusCode.OK, final);
        }

        [TestMethod]
        public async Task RetryHandlerSessionNotAvailableSingleMasterRetriesTwiceThenSurfaces404()
        {
            // Single-master 404/1002: 1 send + MaxSessionTokenRetryCount (2) retries, then the 404 surfaces.
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.NotFound, SubStatusCodes.ReadSessionNotAvailable, OperationType.Read, errorCalls: int.MaxValue);
            Assert.AreEqual(3, calls);
            Assert.AreEqual(HttpStatusCode.NotFound, final);
        }

        [TestMethod]
        public async Task RetryHandlerRetriesOnWriteForbidden()
        {
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.Forbidden, SubStatusCodes.WriteForbidden, OperationType.Read, errorCalls: 1);
            Assert.AreEqual(2, calls);
            Assert.AreEqual(HttpStatusCode.OK, final);
        }

        [TestMethod]
        public async Task RetryHandlerRetriesOnSessionNotAvailable()
        {
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.NotFound, SubStatusCodes.ReadSessionNotAvailable, OperationType.Read, errorCalls: 1);
            Assert.AreEqual(2, calls);
            Assert.AreEqual(HttpStatusCode.OK, final);
        }

        [TestMethod]
        public async Task RetryHandlerRetriesOnDatabaseAccountNotFound()
        {
            // 403/1008 on a single-master write is not retried.
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.Forbidden, SubStatusCodes.DatabaseAccountNotFound, OperationType.Create, errorCalls: int.MaxValue);
            Assert.AreEqual(1, calls);
            Assert.AreEqual(HttpStatusCode.Forbidden, final);
        }

        [TestMethod]
        public async Task RetryHandlerDatabaseAccountNotFoundOnReadRetriesThenSucceeds()
        {
            // Contrast with the write case: 403/1008 on a read fails over to the next preferred region.
            (int calls, HttpStatusCode final) = await this.SendWithErrorForFirstCallsAsync(
                HttpStatusCode.Forbidden, SubStatusCodes.DatabaseAccountNotFound, OperationType.Read, errorCalls: 1);
            Assert.AreEqual(2, calls);
            Assert.AreEqual(HttpStatusCode.OK, final);
        }

        private async Task<(int calls, HttpStatusCode finalStatus)> SendWithErrorForFirstCallsAsync(
                HttpStatusCode statusCode,
                SubStatusCodes subStatusCode,
                OperationType operationType,
                int errorCalls)
        {
            int handlerCalls = 0;
            TestHandler testHandler = new TestHandler((request, response) =>
            {
                request.OnBeforeSendRequestActions(request.ToDocumentServiceRequest());
                handlerCalls++;

                if (handlerCalls <= errorCalls)
                {
                    return TestHandler.ReturnStatusCode(statusCode, subStatusCode);
                }

                return TestHandler.ReturnSuccess();
            });

            AccountProperties account = new AccountProperties
            {
                ReadLocationsInternal = new System.Collections.ObjectModel.Collection<AccountRegion>
                {
                    new AccountRegion { Name = "East US", Endpoint = "https://dummy-eastus.documents.azure.com/" },
                    new AccountRegion { Name = "West US", Endpoint = "https://dummy-westus.documents.azure.com/" }
                },
                WriteLocationsInternal = new System.Collections.ObjectModel.Collection<AccountRegion>
                {
                    new AccountRegion { Name = "East US", Endpoint = "https://dummy-eastus.documents.azure.com/" }
                }
            };
            Mock<IDocumentClientInternal> owner = new();
            owner.SetupGet(c => c.ServiceEndpoint).Returns(new Uri("https://dummy.documents.azure.com/"));
            owner.Setup(c => c.GetDatabaseAccountInternalAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>())).ReturnsAsync(account);
            using GlobalEndpointManager endpoints = new(owner.Object, new ConnectionPolicy());
            endpoints.InitializeAccountPropertiesAndStartBackgroundRefresh(account);
            Mock<IRetryPolicyFactory> factory = new();
            factory.Setup(f => f.GetRequestPolicy()).Returns(() => new ClientRetryPolicy(
                endpoints,
                GlobalPartitionEndpointManagerNoOp.Instance,
                new RetryOptions(),
                enableEndpointDiscovery: true,
                isThinClientEnabled: false));
            using RetryPolicyFactoryDocumentClient documentClient = new(factory.Object);
            using CosmosClient client = new(
                "https://dummy.documents.azure.com/",
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions(),
                documentClient);
            RetryHandler retryHandler = new RetryHandler(client)
            {
                InnerHandler = testHandler
            };

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            using RequestMessage requestMessage = new RequestMessage(
                operationType == OperationType.Read ? HttpMethod.Get : HttpMethod.Post,
                RetryHandlerTests.TestUri);
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = operationType;
            using ResponseMessage response = await invoker.SendAsync(requestMessage, CancellationToken.None);
            return (handlerCalls, response.StatusCode);
        }

        [TestMethod]
        public async Task InvalidPartitionExceptionRetryHandlerDoesNotRetryOnSuccess()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            NamedCacheRetryHandler retryHandler = new NamedCacheRetryHandler();
            int handlerCalls = 0;
            int expectedHandlerCalls = 1;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                handlerCalls++;
                return TestHandler.ReturnSuccess();
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(
                HttpMethod.Get,
                new Uri("https://dummy.documents.azure.com:443/dbs"));
            await invoker.SendAsync(requestMessage, new CancellationToken());
            Assert.AreEqual(expectedHandlerCalls, handlerCalls);
        }

        [TestMethod]
        public async Task InvalidPartitionExceptionRetryHandlerRetriesOnceOn410NameCacheStaleThenSucceeds()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            NamedCacheRetryHandler retryHandler = new NamedCacheRetryHandler();
            List<bool> forceNameCacheRefreshPerCall = new List<bool>();
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                DocumentServiceRequest dsr = request.ToDocumentServiceRequest();
                forceNameCacheRefreshPerCall.Add(dsr.ForceNameCacheRefresh);
                request.OnBeforeSendRequestActions(dsr);
                return forceNameCacheRefreshPerCall.Count == 1
                    ? TestHandler.ReturnStatusCode((HttpStatusCode)StatusCodes.Gone, SubStatusCodes.NameCacheIsStale)
                    : TestHandler.ReturnSuccess();
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new Uri("https://dummy.documents.azure.com:443/dbs"));

            ResponseMessage response = await invoker.SendAsync(requestMessage, new CancellationToken());
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            CollectionAssert.AreEqual(new[] { false, true }, forceNameCacheRefreshPerCall, "Retry must force a name-cache refresh");
        }

        [TestMethod]
        public async Task InvalidPartitionExceptionRetryHandlerDoesNotRetrySecond410NameCacheStale()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            NamedCacheRetryHandler retryHandler = new NamedCacheRetryHandler();
            int handlerCalls = 0;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                handlerCalls++;
                request.OnBeforeSendRequestActions(request.ToDocumentServiceRequest());
                return TestHandler.ReturnStatusCode((HttpStatusCode)StatusCodes.Gone, SubStatusCodes.NameCacheIsStale);
            });

            retryHandler.InnerHandler = testHandler;
            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = retryHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new Uri("https://dummy.documents.azure.com:443/dbs"));

            ResponseMessage response = await invoker.SendAsync(requestMessage, new CancellationToken());
            Assert.AreEqual(2, handlerCalls, "410/1000 is retried exactly once");
            Assert.AreEqual(HttpStatusCode.Gone, response.StatusCode);
            Assert.AreEqual(SubStatusCodes.NameCacheIsStale, response.Headers.SubStatusCode);
        }

        private static RequestMessage CreateDtxRequestMessage(
            DistributedTransactionDispatchTracker dispatchTracker,
            bool isRead = false)
        {
            return new RequestMessage(HttpMethod.Post, RetryHandlerTests.TestUri)
            {
                ResourceType = ResourceType.DistributedTransactionBatch,
                OperationType = isRead ? OperationType.Read : OperationType.CommitDistributedTransaction,
                DistributedTransactionDispatchTracker = dispatchTracker,
            };
        }
    }
}