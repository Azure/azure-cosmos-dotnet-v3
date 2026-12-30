//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Handlers;
    using Microsoft.Azure.Cosmos.Scripts;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;

    [TestClass]
    public class HandlerTests
    {

        [TestMethod]
        public void HandlerOrder()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            Type[] types = new Type[]
            {
                typeof(RequestInvokerHandler),
                typeof(DiagnosticsHandler),
                typeof(TelemetryHandler),
                typeof(RetryHandler),
                typeof(RouterHandler)
            };

            RequestHandler handler = client.RequestHandler;
            foreach (Type type in types)
            {
                Assert.IsTrue(type.Equals(handler.GetType()));
                handler = handler.InnerHandler;
            }

            Assert.IsNull(handler);
        }

        [TestMethod]
        public void GetHttpMethod_ReadDistributedTransaction_ReturnsPost()
        {
            // A DistributedReadTransaction is dispatched as OperationType.Read but carries a
            // request body (the batch of read operations), so it must be sent as POST — not the
            // GET that a plain Read would use. A regression to GET would drop the body.
            Assert.AreEqual(
                HttpMethod.Post,
                RequestInvokerHandler.GetHttpMethod(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.Read));

            // Symmetry: a DistributedWriteTransaction (CommitDistributedTransaction) is also POST.
            Assert.AreEqual(
                HttpMethod.Post,
                RequestInvokerHandler.GetHttpMethod(
                    ResourceType.DistributedTransactionBatch,
                    OperationType.CommitDistributedTransaction));
        }

        [TestMethod]
        public void GetHttpMethod_PlainPointRead_ReturnsGet()
        {
            // Negative control: a normal point read (Read + Document) must remain a GET so the
            // DTX-specific POST classification does not leak into the regular read path.
            Assert.AreEqual(
                HttpMethod.Get,
                RequestInvokerHandler.GetHttpMethod(
                    ResourceType.Document,
                    OperationType.Read));
        }

        [TestMethod]
        public async Task TestPreProcessingHandler()
        {
            RequestHandler preProcessHandler = new PreProcessingTestHandler();
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient((builder) => builder.AddCustomHandlers(preProcessHandler));

            Assert.IsTrue(typeof(RequestInvokerHandler).Equals(client.RequestHandler.GetType()));
            Assert.IsTrue(typeof(PreProcessingTestHandler).Equals(client.RequestHandler.InnerHandler.GetType()));

            Container container = client.GetDatabase("testdb")
                                        .GetContainer("testcontainer");

            HttpStatusCode[] testHttpStatusCodes = new HttpStatusCode[]
                                {
                                    HttpStatusCode.OK
                                };

            // User operations
            foreach (HttpStatusCode code in testHttpStatusCodes)
            {
                ItemRequestOptions options = new ItemRequestOptions
                {
                    Properties = new Dictionary<string, object>()
                {
                    { PreProcessingTestHandler.StatusCodeName, code },
                }
                };

                ItemResponse<object> response = await container.ReadItemAsync<object>("id1", new Cosmos.PartitionKey("pk1"), options);
                Console.WriteLine($"Got status code {response.StatusCode}");
                Assert.AreEqual(code, response.StatusCode);
            }

            // Meta-data operations
            foreach (HttpStatusCode code in testHttpStatusCodes)
            {
                ContainerRequestOptions options = new ContainerRequestOptions
                {
                    Properties = new Dictionary<string, object>()
                {
                    { PreProcessingTestHandler.StatusCodeName, code }
                }
                };

                ContainerResponse response = await container.DeleteContainerAsync(options);

                Console.WriteLine($"Got status code {response.StatusCode}");
                Assert.AreEqual(code, response.StatusCode);

            }
        }

        [TestMethod]
        public async Task RequestOptionsHandlerCanHandleRequestOptions()
        {
            const string PropertyKey = "propkey";
            const string Condition = "*";
            object propertyValue = Encoding.UTF8.GetBytes("test");
            RequestOptions options = new ItemRequestOptions
            {
                Properties = new Dictionary<string, object>(new List<KeyValuePair<string, object>> {
                    new KeyValuePair<string, object>(PropertyKey, propertyValue)
                }),
                IfMatchEtag = Condition,
            };

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(propertyValue, request.Properties[PropertyKey]);
                Assert.AreEqual(Condition, request.Headers.GetValues(HttpConstants.HttpHeaders.IfMatch).First());
                return TestHandler.ReturnSuccess();
            });

            CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"));
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = options;

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [DataTestMethod]
        [DataRow(ConnectionMode.Direct, 0, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 0, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, 1, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 1, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, 2, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 2, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 3, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 4, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, 5, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 5, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, 6, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 6, (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, 0, (int)OperationType.ReadFeed)]
        [DataRow(ConnectionMode.Gateway, 1, (int)OperationType.ReadFeed)]
        [DataRow(ConnectionMode.Gateway, 0, (int)OperationType.QueryPlan)]
        public async Task RoutingPrefixPreservesFallbackAndNecessarySlicesAsync(ConnectionMode mode, int rangeRelation, int operation)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(builder =>
            {
                if (mode == ConnectionMode.Gateway)
                {
                    builder.WithConnectionModeGateway();
                }
            });
            ContainerProperties properties = ContainerProperties.CreateWithResourceId("testCollRid");
            properties.Id = "testColl";
            properties.PartitionKeyPaths = new[] { "/tenantId", "/id" };
            Cosmos.PartitionKey prefix = new PartitionKeyBuilder().Add("abc").Build();
            Documents.Routing.Range<string> prefixRange = prefix.InternalKey.GetEPKRangeForPrefixPartitionKey(properties.PartitionKey);
            Documents.Routing.Range<string> requested = rangeRelation switch
            {
                0 => prefixRange,
                1 => new Documents.Routing.Range<string>(prefixRange.Min + "40", prefixRange.Min + "80", true, false),
                2 => new Documents.Routing.Range<string>("", prefixRange.Max + "FF", true, false),
                3 => new Documents.Routing.Range<string>(prefixRange.Min + "80", prefixRange.Max + "FF", true, false),
                4 => new Documents.Routing.Range<string>("", prefixRange.Min, true, false),
                5 => new Documents.Routing.Range<string>(prefixRange.Min + "80", prefixRange.Max, true, false),
                6 => new Documents.Routing.Range<string>(prefixRange.Min + "40", prefixRange.Min + "80", true, false),
                _ => throw new ArgumentOutOfRangeException(nameof(rangeRelation)),
            };
            Mock.Get(await client.DocumentClient.GetPartitionKeyRangeCacheAsync(NoOpTrace.Singleton))
                .Setup(cache => cache.TryGetOverlappingRangesAsync(
                    It.IsAny<string>(), It.IsAny<Documents.Routing.Range<string>>(), It.IsAny<ITrace>(), It.IsAny<bool>()))
                .ReturnsAsync(new[]
                {
                    new PartitionKeyRange
                    {
                        Id = "7",
                        MinInclusive = rangeRelation is 5 or 6 ? requested.Min : "",
                        MaxExclusive = rangeRelation == 6 ? requested.Max : "FF",
                    },
                });
            Mock<ContainerInternal> container = MockCosmosUtil.CreateMockContainer("testDb", "testColl");
            container.Setup(value => value.GetCachedContainerPropertiesAsync(
                It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).ReturnsAsync(properties);
            Mock<Cosmos.Database> database = new Mock<Cosmos.Database>();
            database.Setup(value => value.Id).Returns("testDb");
            container.Setup(value => value.Database).Returns(database.Object);
            bool sent = false;
            RequestInvokerHandler invoker = new RequestInvokerHandler(client, null, null, null, null)
            {
                InnerHandler = new TestHandler((request, token) =>
                {
                    sent = true;
                    bool isPlan = (OperationType)operation == OperationType.QueryPlan;
                    bool isQuery = (OperationType)operation == OperationType.Query;
                    bool needsEpk = !isPlan;
                    Documents.Routing.Range<string> expectedRange = isQuery && rangeRelation is 0 or 2 or 5 or 6 ? prefixRange : requested;
                    Assert.AreEqual(isPlan ? null : "7", request.PartitionKeyRangeId?.PartitionKeyRangeId);
                    Assert.IsNull(request.Headers.PartitionKey);
                    Assert.AreEqual(isQuery ? "[\"abc\"]" : null, request.Headers["x-ms-documentdb-partialpartitionkey"]);
                    Assert.AreEqual(needsEpk ? expectedRange.Min : null, request.Headers.StartEpk);
                    Assert.AreEqual(needsEpk ? expectedRange.Max : null, request.Headers.EndEpk);
                    Assert.AreEqual(needsEpk ? "EffectivePartitionKeyRange" : null, request.Headers.ReadFeedKeyType);
                    return TestHandler.ReturnSuccess();
                }),
            };
            using ResponseMessage response = await invoker.SendAsync(
                "dbs/testDb/colls/testColl", ResourceType.Document, (OperationType)operation,
                new QueryRequestOptions { PartitionKey = prefix }, container.Object, new FeedRangeEpk(requested),
                streamPayload: null, requestEnricher: null, NoOpTrace.Singleton, CancellationToken.None);
            Assert.IsTrue(response.IsSuccessStatusCode);
            Assert.IsTrue(sent);
        }

        [DataTestMethod]
        [DataRow(ConnectionMode.Gateway, true, "[\"tenant\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, false, "[\"tenant\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, true, "[\"tenant\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, false, "[\"tenant\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, true, "[\"tenant\",\"user\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, false, "[\"tenant\",\"user\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, true, "[\"tenant\",\"user\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Direct, false, "[\"tenant\",\"user\"]", (int)OperationType.Query)]
        [DataRow(ConnectionMode.Gateway, true, "[\"tenant\"]", (int)OperationType.ReadFeed)]
        public async Task PrefixHeaderPreservesPhysicalPartitionRouting(ConnectionMode connectionMode, bool exactRange, string prefixJson, int operation)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(builder =>
            {
                if (connectionMode == ConnectionMode.Gateway)
                {
                    builder.WithConnectionModeGateway();
                }
                else
                {
                    builder.WithConnectionModeDirect();
                }
            });

            ContainerProperties properties = ContainerProperties.CreateWithResourceId("testCollRid");
            properties.Id = "testColl";
            properties.PartitionKeyPaths = new[] { "/tenant", "/user", "/session" };
            Assert.IsTrue(Cosmos.PartitionKey.TryParseJsonString(prefixJson, out Cosmos.PartitionKey partitionKey));
            Documents.Routing.Range<string> prefixRange = partitionKey.InternalKey.GetEPKRangeForPrefixPartitionKey(properties.PartitionKey);
            Documents.Routing.Range<string> requested = exactRange
                ? prefixRange
                : new Documents.Routing.Range<string>(prefixRange.Min + "40", prefixRange.Min + "80", true, false);
            IReadOnlyList<PartitionKeyRange> overlappingRanges = new[]
            {
                new PartitionKeyRange
                {
                    Id = "1",
                    MinInclusive = exactRange ? requested.Min : "",
                    MaxExclusive = exactRange ? requested.Max : "FF"
                }
            };

            Mock.Get(await client.DocumentClient.GetPartitionKeyRangeCacheAsync(NoOpTrace.Singleton))
                .Setup(cache => cache.TryGetOverlappingRangesAsync(
                    It.IsAny<string>(), It.IsAny<Documents.Routing.Range<string>>(), It.IsAny<ITrace>(), It.IsAny<bool>()))
                .ReturnsAsync(overlappingRanges);
            Mock<ContainerInternal> container = MockCosmosUtil.CreateMockContainer("testDb", "testColl");
            container.Setup(c => c.GetCachedContainerPropertiesAsync(
                It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).ReturnsAsync(properties);
            Mock<Cosmos.Database> database = new Mock<Cosmos.Database>();
            database.Setup(d => d.Id).Returns("testDb");
            container.Setup(c => c.Database).Returns(database.Object);

            bool sent = false;
            RequestInvokerHandler invoker = new RequestInvokerHandler(client, null, null, null, null)
            {
                InnerHandler = new TestHandler((request, token) =>
                {
                    sent = true;
                    Assert.AreEqual("1", request.PartitionKeyRangeId.PartitionKeyRangeId);
                    Assert.IsNull(request.Headers.PartitionKey);
                    string expectedHeader = (OperationType)operation == OperationType.Query ? prefixJson : null;
                    Assert.AreEqual(expectedHeader, request.Headers["x-ms-documentdb-partialpartitionkey"]);
                    Assert.AreEqual(expectedHeader, request.ToDocumentServiceRequest().Headers["x-ms-documentdb-partialpartitionkey"]);
                    bool needsEpk = !exactRange || expectedHeader != null;
                    Assert.AreEqual(needsEpk ? requested.Min : null, request.Headers.StartEpk);
                    Assert.AreEqual(needsEpk ? requested.Max : null, request.Headers.EndEpk);
                    return TestHandler.ReturnSuccess();
                })
            };

            using ResponseMessage response = await invoker.SendAsync(
                "dbs/testDb/colls/testColl",
                ResourceType.Document,
                (OperationType)operation,
                new QueryRequestOptions
                {
                    PartitionKey = partitionKey
                },
                container.Object,
                new FeedRangeEpk(requested),
                streamPayload: null,
                requestEnricher: null,
                NoOpTrace.Singleton,
                CancellationToken.None);
            Assert.IsTrue(response.IsSuccessStatusCode);
            Assert.IsTrue(sent);
            container.Verify(c => c.GetCachedContainerPropertiesAsync(
                false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task RequestOptionsConsistencyLevel()
        {
            List<Cosmos.ConsistencyLevel> cosmosLevels = Enum.GetValues(typeof(Cosmos.ConsistencyLevel)).Cast<Cosmos.ConsistencyLevel>().ToList();
            List<Documents.ConsistencyLevel> documentLevels = Enum.GetValues(typeof(Documents.ConsistencyLevel)).Cast<Documents.ConsistencyLevel>().ToList();
            CollectionAssert.AreEqual(cosmosLevels, documentLevels, new EnumComparer(), "Document consistency level is different from cosmos consistency level");

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong);

            foreach (Cosmos.ConsistencyLevel level in cosmosLevels)
            {
                List<RequestOptions> requestOptions = new List<RequestOptions>
                {
                    new ItemRequestOptions
                    {
                        ConsistencyLevel = level
                    },

                    new QueryRequestOptions
                    {
                        ConsistencyLevel = level
                    },

                    new StoredProcedureRequestOptions
                    {
                        ConsistencyLevel = level
                    }
                };

                foreach (RequestOptions option in requestOptions)
                {
                    TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                    {
                        Assert.AreEqual(level.ToString(), request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel]);
                        return TestHandler.ReturnSuccess();
                    });

                    RequestInvokerHandler invoker = new RequestInvokerHandler(
                        client,
                        requestedClientConsistencyLevel: null,
                        requestedClientReadConsistencyStrategy: null,
                        requestedClientPriorityLevel: null,
                        requestedClientThroughputBucket: null)
                    {
                        InnerHandler = testHandler
                    };

                    RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
                    {
                        ResourceType = ResourceType.Document
                    };
                    requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
                    requestMessage.OperationType = OperationType.Read;
                    requestMessage.RequestOptions = option;

                    await invoker.SendAsync(requestMessage, new CancellationToken());
                }
            }
        }

        [DataTestMethod]
        [DataRow(null, false, "[]")]
        [DataRow("/_partitionKey", true, "[]")]
        [DataRow("/pk", false, "[{}]")]
        public async Task PartitionKeyNone_SerializesHeaderPerContainerShape(string path, bool systemKey, string expected)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            ContainerProperties properties = ContainerProperties.CreateWithResourceId("testRid");
            properties.Id = "c";
            properties.PartitionKey = new PartitionKeyDefinition { IsSystemKey = systemKey };
            if (path != null)
            {
                properties.PartitionKey.Paths.Add(path);
            }

            Mock.Get(await client.DocumentClient.GetCollectionCacheAsync(NoOpTrace.Singleton))
                .Setup(cache => cache.ResolveByNameAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<ITrace>(),
                    It.IsAny<IClientSideRequestStatistics>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(properties);
            bool sent = false;
            client.RequestHandler.InnerHandler = new TestHandler((request, token) =>
            {
                sent = true;
                Assert.AreEqual(expected, request.Headers.PartitionKey);
                return TestHandler.ReturnSuccess();
            });
            using Stream payload = new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"id\"}"));
            using ResponseMessage response = await client.GetContainer("db", "c")
                .CreateItemStreamAsync(payload, Cosmos.PartitionKey.None);
            Assert.IsTrue(sent);
            Assert.IsTrue(response.IsSuccessStatusCode);
        }

        [DataTestMethod]
        [DataRow(Cosmos.ConsistencyLevel.Strong, false, false)]
        [DataRow(Cosmos.ConsistencyLevel.BoundedStaleness, false, false)]
        [DataRow(Cosmos.ConsistencyLevel.Strong, true, false)]
        [DataRow(Cosmos.ConsistencyLevel.BoundedStaleness, true, false)]
        [DataRow(Cosmos.ConsistencyLevel.Strong, false, true)]
        [DataRow(Cosmos.ConsistencyLevel.Strong, true, true)]
        public async Task StrongerThanAccountConsistency_IsValidatedBeforeTransport(
            Cosmos.ConsistencyLevel requested, bool clientLevel, bool localQuorum)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Session);
            client.ClientOptions.EnableUpgradeConsistencyToLocalQuorum = localQuorum;
            int calls = 0;
            RequestInvokerHandler invoker = new RequestInvokerHandler(client, clientLevel ? requested : null, null, null, null)
            {
                InnerHandler = new TestHandler((request, token) =>
                {
                    calls++;
                    Assert.AreEqual("Strong", request.Headers.ConsistencyLevel);
                    return TestHandler.ReturnSuccess();
                })
            };
            using RequestMessage message = new RequestMessage(HttpMethod.Get, new Uri("dbs/db/colls/c/docs/id", UriKind.Relative))
            {
                ResourceType = ResourceType.Document,
                OperationType = OperationType.Read,
                RequestOptions = clientLevel ? null : new ItemRequestOptions { ConsistencyLevel = requested }
            };
            message.Headers.PartitionKey = "[\"pk\"]";
            if (localQuorum)
            {
                using ResponseMessage response = await invoker.SendAsync(message, CancellationToken.None);
                Assert.IsTrue(response.IsSuccessStatusCode);
                Assert.AreEqual(1, calls);
            }
            else
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => invoker.SendAsync(message, CancellationToken.None));
                Assert.AreEqual(0, calls);
            }
        }

        [TestMethod]
        public async Task QueryRequestOptionsDedicatedGatewayRequestOptions()
        {
            TimeSpan maxStaleness = TimeSpan.FromMinutes(5);

            DedicatedGatewayRequestOptions dedicatedGatewayRequestOptions = new DedicatedGatewayRequestOptions
            {
                MaxIntegratedCacheStaleness = maxStaleness
            };

            List<RequestOptions> requestOptions = new List<RequestOptions>
            {
                new ItemRequestOptions
                {
                    DedicatedGatewayRequestOptions = dedicatedGatewayRequestOptions
                },
                new QueryRequestOptions
                {
                    DedicatedGatewayRequestOptions = dedicatedGatewayRequestOptions
                },
            };

            foreach (RequestOptions option in requestOptions)
            {
                TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                {
                    Assert.AreEqual(maxStaleness.TotalMilliseconds.ToString(CultureInfo.InvariantCulture), request.Headers[HttpConstants.HttpHeaders.DedicatedGatewayPerRequestCacheStaleness]);

                    return TestHandler.ReturnSuccess();
                });

                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

                RequestInvokerHandler invoker = new RequestInvokerHandler(
                    client,
                    requestedClientConsistencyLevel: null,
                    requestedClientReadConsistencyStrategy: null,
                    requestedClientPriorityLevel: null,
                    requestedClientThroughputBucket: null)
                {
                    InnerHandler = testHandler
                };
                RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"));
                requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
                requestMessage.ResourceType = ResourceType.Document;
                requestMessage.OperationType = OperationType.Read;
                requestMessage.RequestOptions = option;
                await invoker.SendAsync(requestMessage, new CancellationToken());
            }
        }

        [TestMethod]
        public async Task QueryRequestOptionsSessionToken()
        {
            const string SessionToken = "SessionToken";
            ItemRequestOptions options = new ItemRequestOptions
            {
                SessionToken = SessionToken
            };

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(SessionToken, request.Headers.GetValues(HttpConstants.HttpHeaders.SessionToken).First());
                return TestHandler.ReturnSuccess();
            });

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"));
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = options;
            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task ConsistencyLevelClient()
        {
            List<Cosmos.ConsistencyLevel> cosmosLevels = Enum.GetValues(typeof(Cosmos.ConsistencyLevel)).Cast<Cosmos.ConsistencyLevel>().ToList();
            foreach (Cosmos.ConsistencyLevel clientLevel in cosmosLevels)
            {
                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                   accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong,
                   customizeClientBuilder: builder => builder.WithConsistencyLevel(clientLevel));

                TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                {
                    Assert.AreEqual(clientLevel.ToString(), request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel]);
                    return TestHandler.ReturnSuccess();
                });

                RequestInvokerHandler invoker = new RequestInvokerHandler(
                    client,
                    requestedClientConsistencyLevel: client.ClientOptions.ConsistencyLevel,
                    requestedClientReadConsistencyStrategy: null,
                    requestedClientPriorityLevel: null,
                    requestedClientThroughputBucket: null)
                {
                    InnerHandler = testHandler
                };

                RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
                {
                    ResourceType = ResourceType.Document
                };
                requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
                requestMessage.OperationType = OperationType.Read;

                await invoker.SendAsync(requestMessage, new CancellationToken());
            }
        }

        [TestMethod]
        public async Task PriorityLevelClient()
        {
            List<Cosmos.PriorityLevel> cosmosLevels = Enum.GetValues(typeof(Cosmos.PriorityLevel)).Cast<Cosmos.PriorityLevel>().ToList();
            foreach (Cosmos.PriorityLevel clientLevel in cosmosLevels)
            {
                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                   accountConsistencyLevel: null,
                   customizeClientBuilder: builder => builder.WithPriorityLevel(clientLevel));

                TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                {
                    Assert.AreEqual(clientLevel.ToString(), request.Headers[HttpConstants.HttpHeaders.PriorityLevel]);
                    return TestHandler.ReturnSuccess();
                });

                RequestInvokerHandler invoker = new RequestInvokerHandler(
                    client,
                    requestedClientConsistencyLevel: null,
                    requestedClientReadConsistencyStrategy: null,
                    requestedClientPriorityLevel: client.ClientOptions.PriorityLevel,
                    requestedClientThroughputBucket: null)
                {
                    InnerHandler = testHandler
                };

                RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
                {
                    ResourceType = ResourceType.Document
                };
                requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
                requestMessage.OperationType = OperationType.Read;

                await invoker.SendAsync(requestMessage, new CancellationToken());
            }
        }

        [TestMethod]
        public async Task TestRequestPriorityLevelTakesPrecedence()
        {
            Cosmos.PriorityLevel clientLevel = Cosmos.PriorityLevel.Low;
            Cosmos.PriorityLevel requestLevel = Cosmos.PriorityLevel.High;

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
               accountConsistencyLevel: null,
               customizeClientBuilder: builder => builder.WithPriorityLevel(clientLevel));

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(requestLevel.ToString(), request.Headers[HttpConstants.HttpHeaders.PriorityLevel]);
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: client.ClientOptions.PriorityLevel,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new RequestOptions
            {
                PriorityLevel = requestLevel
            };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        public async Task ThroughputBucketClientOptionsHelper(bool allowBulkExecution)
        {
            List<int> throughputBuckets = Enumerable.Range(1, 5).ToList();

            foreach (int throughputBucket in throughputBuckets)
            {
                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                   accountConsistencyLevel: null,
                   customizeClientBuilder: builder => builder.WithThroughputBucket(throughputBucket).WithBulkExecution(allowBulkExecution));

                TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                {
                    Assert.AreEqual(throughputBucket.ToString(), request.Headers[HttpConstants.HttpHeaders.ThroughputBucket]);
                    return TestHandler.ReturnSuccess();
                });

                RequestInvokerHandler invoker = new RequestInvokerHandler(
                    client: client,
                    requestedClientConsistencyLevel: null,
                    requestedClientReadConsistencyStrategy: null,
                    requestedClientPriorityLevel: null,
                    requestedClientThroughputBucket: throughputBucket)
                {
                    InnerHandler = testHandler
                };

                RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
                {
                    ResourceType = ResourceType.Document
                };
                requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
                requestMessage.OperationType = OperationType.Read;

                await invoker.SendAsync(requestMessage, new CancellationToken());
            }
        }

        [TestMethod]
        public async Task TestThroughputBucketClientOptions()
        {
            await this.ThroughputBucketClientOptionsHelper(allowBulkExecution: true);
            await this.ThroughputBucketClientOptionsHelper(allowBulkExecution: false);
        }

        [TestMethod]
        public async Task TestRequestThroughputBucketTakesPrecedence()
        {
            int clientBucket = 3;
            int requestBucket = 5;

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
               accountConsistencyLevel: null,
               customizeClientBuilder: builder => builder.WithThroughputBucket(clientBucket));

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(requestBucket.ToString(), request.Headers[HttpConstants.HttpHeaders.ThroughputBucket]);
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: client.ClientOptions.ThroughputBucket)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new RequestOptions
            {
                ThroughputBucket = requestBucket
            };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task TestRequestThroughputBucketWithBulkExecution()
        {
            // Regression guard for the removed handler-level guard: previously RequestInvokerHandler
            // threw when a request-level ThroughputBucket was set while AllowBulkExecution was true.
            // That guard fired in the wrong place - item point operations never reach the handler under
            // bulk (they are batched and rejected earlier in BatchAsyncContainerExecutor), while everything
            // that does reach the handler (queries, change feed, stored procs, batch, container/DB ops)
            // was thrown incorrectly. This test drives the handler directly with bulk enabled and verifies
            // it now sets the header to the request-level value instead of throwing.
            int requestBucket = 1;

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
               accountConsistencyLevel: null,
               customizeClientBuilder: builder => builder.WithBulkExecution(true));

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(requestBucket.ToString(), request.Headers[HttpConstants.HttpHeaders.ThroughputBucket]);
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new RequestOptions
            {
                ThroughputBucket = requestBucket
            };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task ConsistencyLevelClientAndRequestOption()
        {
            Cosmos.ConsistencyLevel requestOptionLevel = Cosmos.ConsistencyLevel.BoundedStaleness;
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong,
                customizeClientBuilder: builder => builder.WithConsistencyLevel(Cosmos.ConsistencyLevel.Eventual));

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(requestOptionLevel.ToString(), request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel]);
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new ItemRequestOptions() { ConsistencyLevel = requestOptionLevel };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        // G-OPTIONS-006: request-level consistency must beat a non-null client-level consistency;
        // the client-level value applies only when the request does not set one.
        [TestMethod]
        public async Task RequestConsistencyLevelOverridesNonNullClientConsistencyLevel()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong,
                customizeClientBuilder: builder => builder.WithConsistencyLevel(Cosmos.ConsistencyLevel.Eventual));
            Assert.AreEqual(Cosmos.ConsistencyLevel.Eventual, client.ClientOptions.ConsistencyLevel);

            List<string> sentHeaders = new List<string>();
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                sentHeaders.Add(request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel]);
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: client.ClientOptions.ConsistencyLevel,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            static RequestMessage CreateRead(RequestOptions options)
            {
                RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
                {
                    ResourceType = ResourceType.Document,
                    OperationType = OperationType.Read,
                    RequestOptions = options,
                };
                requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
                return requestMessage;
            }

            await invoker.SendAsync(CreateRead(new ItemRequestOptions { ConsistencyLevel = Cosmos.ConsistencyLevel.Session }), CancellationToken.None);
            await invoker.SendAsync(CreateRead(new ItemRequestOptions()), CancellationToken.None);
            await invoker.SendAsync(CreateRead(null), CancellationToken.None);

            CollectionAssert.AreEqual(
                new[] { Cosmos.ConsistencyLevel.Session.ToString(), Cosmos.ConsistencyLevel.Eventual.ToString(), Cosmos.ConsistencyLevel.Eventual.ToString() },
                sentHeaders,
                "Inner handler must be invoked exactly once per send, with request > client precedence.");
        }

        [TestMethod]
        [DataRow((int)Cosmos.ConsistencyLevel.Session, (int)Cosmos.ConsistencyLevel.BoundedStaleness, false, DisplayName = "Session account, client BoundedStaleness -> rejected")]
        [DataRow((int)Cosmos.ConsistencyLevel.Session, (int)Cosmos.ConsistencyLevel.Strong, false, DisplayName = "Session account, client Strong -> rejected")]
        [DataRow((int)Cosmos.ConsistencyLevel.Eventual, (int)Cosmos.ConsistencyLevel.Session, true, DisplayName = "Eventual account, client Session -> allowed")]
        [DataRow((int)Cosmos.ConsistencyLevel.BoundedStaleness, (int)Cosmos.ConsistencyLevel.ConsistentPrefix, true, DisplayName = "Bounded account, client Prefix -> allowed")]
        [DataRow((int)Cosmos.ConsistencyLevel.Strong, (int)Cosmos.ConsistencyLevel.BoundedStaleness, true, DisplayName = "Strong account, client Bounded -> allowed")]
        public async Task ClientConsistencyLevel_ValidatedAgainstAccountBeforeTransport(int accountLevel, int clientLevel, bool allowed)
        {
            (int innerCalls, string header, ArgumentException error) = await SendDocumentReadWithClientConsistencyAsync(
                (Cosmos.ConsistencyLevel)accountLevel,
                (Cosmos.ConsistencyLevel)clientLevel,
                allowLocalQuorum: false,
                OperationType.Read);

            if (allowed)
            {
                Assert.IsNull(error, error?.ToString());
                Assert.AreEqual(1, innerCalls);
                Assert.AreEqual(((Cosmos.ConsistencyLevel)clientLevel).ToString(), header);
            }
            else
            {
                Assert.IsNotNull(error, "Stronger-than-account client consistency must be rejected");
                Assert.AreEqual(0, innerCalls, "Rejected consistency must fail before any transport call");
            }
        }

        [TestMethod]
        public async Task ClientStrongConsistency_LocalQuorumUpgrade_AllowsDocumentReadsOnly()
        {
            (int readCalls, string readHeader, ArgumentException readError) = await SendDocumentReadWithClientConsistencyAsync(
                Cosmos.ConsistencyLevel.Eventual, Cosmos.ConsistencyLevel.Strong, allowLocalQuorum: true, OperationType.Read);
            Assert.IsNull(readError, readError?.ToString());
            Assert.AreEqual(1, readCalls);
            Assert.AreEqual(Cosmos.ConsistencyLevel.Strong.ToString(), readHeader);

            // Negative control 1: same read without the upgrade flag is rejected before transport.
            (int noFlagCalls, _, ArgumentException noFlagError) = await SendDocumentReadWithClientConsistencyAsync(
                Cosmos.ConsistencyLevel.Eventual, Cosmos.ConsistencyLevel.Strong, allowLocalQuorum: false, OperationType.Read);
            Assert.IsNotNull(noFlagError);
            Assert.AreEqual(0, noFlagCalls);

            // Negative control 2: the flag does not upgrade writes.
            (int writeCalls, _, ArgumentException writeError) = await SendDocumentReadWithClientConsistencyAsync(
                Cosmos.ConsistencyLevel.Eventual, Cosmos.ConsistencyLevel.Strong, allowLocalQuorum: true, OperationType.Create);
            Assert.IsNotNull(writeError);
            Assert.AreEqual(0, writeCalls);
        }

        private static async Task<(int innerCalls, string header, ArgumentException error)> SendDocumentReadWithClientConsistencyAsync(
            Cosmos.ConsistencyLevel accountLevel,
            Cosmos.ConsistencyLevel clientLevel,
            bool allowLocalQuorum,
            OperationType operationType)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                accountConsistencyLevel: accountLevel,
                customizeClientBuilder: builder =>
                {
                    builder.WithConsistencyLevel(clientLevel);
                    if (allowLocalQuorum)
                    {
                        builder.AllowUpgradeConsistencyToLocalQuorum();
                    }
                });
            Assert.AreEqual(allowLocalQuorum, client.ClientOptions.EnableUpgradeConsistencyToLocalQuorum);

            int innerCalls = 0;
            string header = null;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                innerCalls++;
                header = request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel];
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: client.ClientOptions.ConsistencyLevel,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(
                operationType == OperationType.Create ? HttpMethod.Post : HttpMethod.Get,
                new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document,
                OperationType = operationType,
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            if (operationType == OperationType.Create)
            {
                requestMessage.Content = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"id\":\"1\"}"));
            }

            try
            {
                await invoker.SendAsync(requestMessage, CancellationToken.None);
                return (innerCalls, header, null);
            }
            catch (ArgumentException ex)
            {
                return (innerCalls, header, ex);
            }
        }

        [TestMethod]
        public async Task RequestOptionsHandlerCanHandleDataPlaneRequestOptions()
        {
            const string Condition = "*";
            const string SessionToken = "test";
            ItemRequestOptions options = new ItemRequestOptions
            {
                IfNoneMatchEtag = Condition,
                ConsistencyLevel = (Cosmos.ConsistencyLevel)ConsistencyLevel.Eventual,
                SessionToken = SessionToken
            };

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(Condition, request.Headers.GetValues(HttpConstants.HttpHeaders.IfNoneMatch).First());
                Assert.AreEqual(ConsistencyLevel.Eventual.ToString(), request.Headers.GetValues(HttpConstants.HttpHeaders.ConsistencyLevel).First());
                Assert.AreEqual(SessionToken, request.Headers.GetValues(HttpConstants.HttpHeaders.SessionToken).First());
                return TestHandler.ReturnSuccess();
            });

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };
            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"));
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.ResourceType = ResourceType.Document;
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = options;
            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task Test()
        {
            SomePayload t = new SomePayload()
            {
                V1 = "Value1",
                V2 = "Value2",
            };

            JsonSerializer js = new JsonSerializer();
            using (MemoryStream ms = new MemoryStream())
            {
                StreamWriter sw = new StreamWriter(ms);
                JsonTextWriter tw = new JsonTextWriter(sw);
                js.Serialize(tw, t);

                ms.Seek(0, SeekOrigin.Begin);

                HttpMethod method = HttpMethod.Get;
                string ep = "https://httpbin.org/put";
                HttpRequestMessage hrm = new HttpRequestMessage(method, ep)
                {
                    Content = new StreamContent(ms)
                };

                for (int i = 0; i < 5; i++)
                {
                    using (MemoryStream msCopy = new MemoryStream())
                    {
                        await hrm.Content.CopyToAsync(msCopy);
                    }
                }
            }
        }

        [TestMethod]
        public void TestAggregateExceptionConverter()
        {
            string errorMessage = "BadRequest message";
            IEnumerable<Exception> exceptions = new List<Exception>()
            {
                new DocumentClientException(errorMessage, innerException: null, statusCode: HttpStatusCode.BadRequest)
            };

            AggregateException ae = new AggregateException(message: "Test AE message", innerExceptions: exceptions);

            ResponseMessage response = TransportHandler.AggregateExceptionConverter(ae, null);
            Assert.IsNotNull(response);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.IsTrue(response.ErrorMessage.Contains(errorMessage));
        }

        [TestMethod]
        public async Task TestResolveFeedRangeBasedOnPrefixWithFeedRangePartitionKeyAndMultiHashContainerAsync()
        {
            dynamic item = new { id = Guid.NewGuid().ToString(), city = "Redmond", state = "WA", zipCode = "98502" };
            Cosmos.PartitionKey partitionKey = new PartitionKeyBuilder()
                .Add(item.city)
                .Add(item.state)
                .Build();

            await HandlerTests.TestResolveFeedRangeBasedOnPrefixAsync<FeedRangeEpk>(
                partitionKeyDefinition: new PartitionKeyDefinition()
                {
                    Kind = PartitionKind.MultiHash,
                    Paths = new Collection<string>(new List<string>() { "/city", "/state", "/zipCode" })
                },
                inputFeedRange: new FeedRangePartitionKey(partitionKey),
                expectedFeedRange: new FeedRangeEpk(new Documents.Routing.Range<string>(
                    min: "01620B162169497AFD85FA66E99F73760845FB119899DE50766A2C4CEFC2FA73",
                    max: "01620B162169497AFD85FA66E99F73760845FB119899DE50766A2C4CEFC2FA73FF",
                    isMinInclusive: true,
                    isMaxInclusive: default)),
                getPartitionKeyDefinitionAsyncExecutions: Moq.Times.Once());
        }

        [TestMethod]
        public async Task TestResolveFeedRangeBasedOnPrefixWithFeedRangePartitionKeyOnHashContainerAsync()
        {
            dynamic item = new { id = Guid.NewGuid().ToString(), city = "Redmond" };
            Cosmos.PartitionKey partitionKey = new PartitionKeyBuilder()
                .Add(item.city)
                .Build();

            await HandlerTests.TestResolveFeedRangeBasedOnPrefixAsync<FeedRangePartitionKey>(
                partitionKeyDefinition: new PartitionKeyDefinition()
                {
                    Kind = PartitionKind.Hash,
                    Paths = new Collection<string>(new List<string>() { "/city" })
                },
                inputFeedRange: new FeedRangePartitionKey(partitionKey),
                expectedFeedRange: new FeedRangePartitionKey(partitionKey),
                getPartitionKeyDefinitionAsyncExecutions: Moq.Times.Once());
        }

        [TestMethod]
        public async Task TestResolveFeedRangeBasedOnPrefixWithFeedRangePartitionKeyOnRangeContainerAsync()
        {
            dynamic item = new { id = Guid.NewGuid().ToString(), city = "Redmond" };
            Cosmos.PartitionKey partitionKey = new PartitionKeyBuilder()
                .Add(item.city)
                .Build();

            await HandlerTests.TestResolveFeedRangeBasedOnPrefixAsync<FeedRangePartitionKey>(
                partitionKeyDefinition: new PartitionKeyDefinition()
                {
                    Kind = PartitionKind.Range,
                    Paths = new Collection<string>(new List<string>() { "/city" })
                },
                inputFeedRange: new FeedRangePartitionKey(partitionKey),
                expectedFeedRange: new FeedRangePartitionKey(partitionKey),
                getPartitionKeyDefinitionAsyncExecutions: Moq.Times.Once());
        }

        [TestMethod]
        public async Task TestResolveFeedRangeBasedOnPrefixWithFeedRangeEpkOnMultiHashContainerAsync()
        {
            await HandlerTests.TestResolveFeedRangeBasedOnPrefixAsync<FeedRangeEpk>(
                partitionKeyDefinition: new PartitionKeyDefinition()
                {
                    Kind = PartitionKind.MultiHash,
                    Paths = new Collection<string>(new List<string>() { "/city", "/state", "/zipCode" })
                },
                inputFeedRange: FeedRangeEpk.FullRange,
                expectedFeedRange: FeedRangeEpk.FullRange,
                getPartitionKeyDefinitionAsyncExecutions: Moq.Times.Never());
        }

        [TestMethod]
        public async Task TestResolveFeedRangeBasedOnPrefixWithFeedRangeEpkOnHashContainerAsync()
        {
            await HandlerTests.TestResolveFeedRangeBasedOnPrefixAsync<FeedRangeEpk>(
                partitionKeyDefinition: new PartitionKeyDefinition()
                {
                    Kind = PartitionKind.Hash,
                    Paths = new Collection<string>(new List<string>() { "/city" })
                },
                inputFeedRange: FeedRangeEpk.FullRange,
                expectedFeedRange: FeedRangeEpk.FullRange,
                getPartitionKeyDefinitionAsyncExecutions: Moq.Times.Never());
        }

        [TestMethod]
        public async Task TestResolveFeedRangeBasedOnPrefixWithFeedRangeEpkOnRangeContainerAsync()
        {
            await HandlerTests.TestResolveFeedRangeBasedOnPrefixAsync<FeedRangeEpk>(
                partitionKeyDefinition: new PartitionKeyDefinition()
                {
                    Kind = PartitionKind.Range,
                    Paths = new Collection<string>(new List<string>() { "/city" })
                },
                inputFeedRange: FeedRangeEpk.FullRange,
                expectedFeedRange: FeedRangeEpk.FullRange,
                getPartitionKeyDefinitionAsyncExecutions: Moq.Times.Never());
        }

        private static async Task TestResolveFeedRangeBasedOnPrefixAsync<TFeedRange>(
            PartitionKeyDefinition partitionKeyDefinition,
            FeedRangeInternal inputFeedRange,
            FeedRangeInternal expectedFeedRange,
            Moq.Times getPartitionKeyDefinitionAsyncExecutions)
            where TFeedRange : FeedRangeInternal
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong,
                customizeClientBuilder: builder => builder.WithConsistencyLevel(Cosmos.ConsistencyLevel.Eventual));

            Moq.Mock<ContainerInternal> mockContainer = MockCosmosUtil.CreateMockContainer(
                dbName: Guid.NewGuid().ToString(),
                containerName: Guid.NewGuid().ToString());

            CancellationToken cancellationToken = CancellationToken.None;

            mockContainer
                .Setup(container => container.GetPartitionKeyDefinitionAsync(cancellationToken))
                .Returns(Task.FromResult(partitionKeyDefinition));

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null);

            Cosmos.FeedRange feedRange = await RequestInvokerHandler.ResolveFeedRangeBasedOnPrefixContainerAsync(
                feedRange: inputFeedRange,
                cosmosContainerCore: mockContainer.Object,
                cancellationToken: cancellationToken);

            mockContainer.Verify(x => x.GetPartitionKeyDefinitionAsync(Moq.It.IsAny<CancellationToken>()), getPartitionKeyDefinitionAsyncExecutions);

            Assert.IsNotNull(feedRange, "FeedRange did not initialize");

            Assert.IsInstanceOfType(
                value: feedRange,
                expectedType: typeof(TFeedRange));

            Assert.AreEqual(
                expected: expectedFeedRange.ToJsonString(),
                actual: feedRange.ToJsonString());
        }

        private class SomePayload
        {
            public string V1 { get; set; }
            public string V2 { get; set; }
        }

        private class EnumComparer : IComparer
        {
            public int Compare(object x, object y)
            {
                if ((int)x == (int)y &&
                    string.Equals(x.ToString(), y.ToString()))
                {
                    return 0;
                }

                return 1;
            }
        }

        [TestMethod]
        [DataRow("Eventual")]
        [DataRow("Session")]
        [DataRow("LatestCommitted")]
        [DataRow("GlobalStrong")]
        [DataRow("LastCommittedSingleWriteRegion")]
        public async Task ReadConsistencyStrategyRequestOptionSetsHeaders(string strategyName)
        {
            Cosmos.ReadConsistencyStrategy strategy = Enum.Parse<Cosmos.ReadConsistencyStrategy>(strategyName);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                if (strategy == Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion)
                {
                    // LastCommittedSingleWriteRegion maps to LatestCommitted on the wire + hub header
                    Assert.AreEqual(
                        Cosmos.ReadConsistencyStrategy.LatestCommitted.ToString(),
                        request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                        "ReadConsistencyStrategy header should be LatestCommitted for LastCommittedSingleWriteRegion");
                    Assert.AreEqual(bool.TrueString, request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        "Hub region header should be set for LastCommittedSingleWriteRegion on a read operation");
                }
                else
                {
                    Assert.AreEqual(strategy.ToString(), request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy]);
                    Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        $"Hub region header should NOT be set for {strategyName} strategy");
                }

                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel],
                    "ConsistencyLevel header should not be set when ReadConsistencyStrategy is used");

                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new ItemRequestOptions { ReadConsistencyStrategy = strategy };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        [DataRow("Query", DisplayName = "Query sets hub header")]
        [DataRow("SqlQuery", DisplayName = "SqlQuery sets hub header")]
        [DataRow("ReadFeed", DisplayName = "ReadFeed (ChangeFeed) sets hub header")]
        public async Task LastCommittedSingleWriteRegionSetsHubHeaderForNonPointReadOperations(string operationTypeName)
        {
            OperationType operationType = Enum.Parse<OperationType>(operationTypeName);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(
                    Cosmos.ReadConsistencyStrategy.LatestCommitted.ToString(),
                    request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                    "ReadConsistencyStrategy header should be LatestCommitted for LastCommittedSingleWriteRegion");
                Assert.AreEqual(
                    bool.TrueString,
                    request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                    $"Hub region header should be set for LastCommittedSingleWriteRegion on {operationTypeName}");

                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = operationType;
            requestMessage.RequestOptions = new ItemRequestOptions
            {
                ReadConsistencyStrategy = Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion
            };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        [DataRow("LatestCommitted")]
        [DataRow("LastCommittedSingleWriteRegion")]
        public async Task ReadConsistencyStrategyClientLevelApplied(string strategyName)
        {
            // Verify client-level ReadConsistencyStrategy is applied when no request-level is set.
            Cosmos.ReadConsistencyStrategy strategy = Enum.Parse<Cosmos.ReadConsistencyStrategy>(strategyName);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong,
                customizeClientBuilder: builder => builder.WithReadConsistencyStrategy(strategy));

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                if (strategy == Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion)
                {
                    // LastCommittedSingleWriteRegion maps to LatestCommitted on the wire + hub header
                    Assert.AreEqual(
                        Cosmos.ReadConsistencyStrategy.LatestCommitted.ToString(),
                        request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                        "ReadConsistencyStrategy header should be LatestCommitted for LastCommittedSingleWriteRegion");
                    Assert.AreEqual(bool.TrueString, request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        "Hub region header should be set when client-level LastCommittedSingleWriteRegion is used on a read");
                }
                else
                {
                    Assert.AreEqual(strategy.ToString(), request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy]);
                    Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        $"Hub region header should NOT be set for {strategyName} strategy");
                }

                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel],
                    "ConsistencyLevel header should not be set when ReadConsistencyStrategy is used");

                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: client.ClientOptions.ReadConsistencyStrategy,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        [DataRow("Session", false, DisplayName = "Session + ConsistencyLevel = no hub header")]
        [DataRow("LastCommittedSingleWriteRegion", true, DisplayName = "LastCommittedSingleWriteRegion + ConsistencyLevel = hub header set")]
        public async Task ReadConsistencyStrategyAndConsistencyLevelBothSet(string strategyName, bool expectHubHeader)
        {
            // When both ConsistencyLevel and ReadConsistencyStrategy are set on the same request,
            // both headers are passed through to the service. The service may reject this combination.
            Cosmos.ReadConsistencyStrategy strategy = Enum.Parse<Cosmos.ReadConsistencyStrategy>(strategyName);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                if (expectHubHeader)
                {
                    // LastCommittedSingleWriteRegion maps to LatestCommitted on the wire + hub header
                    Assert.AreEqual(
                        Cosmos.ReadConsistencyStrategy.LatestCommitted.ToString(),
                        request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                        "ReadConsistencyStrategy header should be LatestCommitted for LastCommittedSingleWriteRegion");
                    Assert.AreEqual(bool.TrueString, request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        "Hub region header should be set for LastCommittedSingleWriteRegion on a read");
                }
                else
                {
                    Assert.AreEqual(strategy.ToString(), request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                        "ReadConsistencyStrategy header should be set");
                    Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        $"Hub region header should NOT be set for {strategyName} strategy");
                }

                // Both headers are sent — if the service rejects the combination, that is by design.
                Assert.AreEqual(
                    Cosmos.ConsistencyLevel.Eventual.ToString(),
                    request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel],
                    "ConsistencyLevel header should remain when customer explicitly sets it");

                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new ItemRequestOptions
            {
                ConsistencyLevel = Cosmos.ConsistencyLevel.Eventual,
                ReadConsistencyStrategy = strategy
            };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        [DataRow("Session", "Eventual", false, DisplayName = "Session overrides Eventual client = no hub header")]
        [DataRow("LastCommittedSingleWriteRegion", "Eventual", true, DisplayName = "LastCommittedSingleWriteRegion overrides Eventual client = hub header set")]
        public async Task ReadConsistencyStrategyRequestLevelOverridesClientLevel(string requestStrategyName, string clientStrategyName, bool expectHubHeader)
        {
            // Request-level ReadConsistencyStrategy should override client-level.
            Cosmos.ReadConsistencyStrategy requestStrategy = Enum.Parse<Cosmos.ReadConsistencyStrategy>(requestStrategyName);
            Cosmos.ReadConsistencyStrategy clientStrategy = Enum.Parse<Cosmos.ReadConsistencyStrategy>(clientStrategyName);

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong,
                customizeClientBuilder: builder => builder.WithReadConsistencyStrategy(clientStrategy));

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                if (expectHubHeader)
                {
                    // LastCommittedSingleWriteRegion maps to LatestCommitted on the wire + hub header
                    Assert.AreEqual(
                        Cosmos.ReadConsistencyStrategy.LatestCommitted.ToString(),
                        request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                        "ReadConsistencyStrategy header should be LatestCommitted for LastCommittedSingleWriteRegion");
                    Assert.AreEqual(bool.TrueString, request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        "Hub region header should be set when request-level LastCommittedSingleWriteRegion overrides client-level");
                }
                else
                {
                    Assert.AreEqual(requestStrategy.ToString(), request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy]);
                    Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                        $"Hub region header should NOT be set for {requestStrategyName} strategy");
                }

                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel],
                    "ConsistencyLevel header should not be set when no ConsistencyLevel was specified");

                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: client.ClientOptions.ReadConsistencyStrategy,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new ItemRequestOptions { ReadConsistencyStrategy = requestStrategy };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task LastCommittedSingleWriteRegionOnWriteOperation_NoHubHeader()
        {
            // LastCommittedSingleWriteRegion on a write operation should NOT set the hub region header.
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Strong);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                // LastCommittedSingleWriteRegion never sends the ReadConsistencyStrategy header
                // (it's a client-side-only strategy). On writes, the hub header is also not set.
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                    "ReadConsistencyStrategy header should NOT be sent for LastCommittedSingleWriteRegion");
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                    "Hub region header should NOT be set for write operations even with LastCommittedSingleWriteRegion");
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Post, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Create;
            requestMessage.RequestOptions = new ItemRequestOptions { ReadConsistencyStrategy = Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion };

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task NoReadConsistencyStrategy_HubRegionHeaderNotSet()
        {
            // Verify hub region header is NOT set when ReadConsistencyStrategy is not specified.
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Session);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                    "ReadConsistencyStrategy header should not be set");
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                    "Hub region header should not be set when ReadConsistencyStrategy is not used");
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: Cosmos.ConsistencyLevel.Session,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        public async Task LastCommittedSingleWriteRegion_ThrowsForMultiMasterAccount()
        {
            // LastCommittedSingleWriteRegion is only valid for single-master accounts.
            // Multi-master accounts have no single hub region, so the strategy must be rejected.
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Session);

            // Use reflection to simulate a multi-master account (UseMultipleWriteLocations = true).
            System.Reflection.PropertyInfo prop = typeof(DocumentClient).GetProperty(
                "UseMultipleWriteLocations",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop.SetValue(client.DocumentClient, true);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.Fail("Request should not reach the handler — validation must throw before this.");
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new ItemRequestOptions
            {
                ReadConsistencyStrategy = Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion
            };

            ArgumentException ex = await Assert.ThrowsExceptionAsync<ArgumentException>(
                () => invoker.SendAsync(requestMessage, new CancellationToken()));

            Assert.IsTrue(ex.Message.Contains("multi-master"),
                $"Exception message should mention multi-master, got: {ex.Message}");
            Assert.IsTrue(ex.Message.Contains("LastCommittedSingleWriteRegion"),
                $"Exception message should mention LastCommittedSingleWriteRegion, got: {ex.Message}");
        }

        [TestMethod]
        [DataRow("Session")]
        [DataRow("Eventual")]
        [DataRow("LatestCommitted")]
        [DataRow("GlobalStrong")]
        public async Task OtherStrategies_AllowedForMultiMasterAccount(string strategyName)
        {
            // Non-LastCommittedSingleWriteRegion strategies should work fine with multi-master accounts.
            Cosmos.ReadConsistencyStrategy strategy = Enum.Parse<Cosmos.ReadConsistencyStrategy>(strategyName);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Session);

            System.Reflection.PropertyInfo prop = typeof(DocumentClient).GetProperty(
                "UseMultipleWriteLocations",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop.SetValue(client.DocumentClient, true);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.AreEqual(
                    strategy.ToString(),
                    request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy]);
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                    $"Hub region header should not be set for {strategyName} strategy on multi-master");
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: null,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = ResourceType.Document
            };
            requestMessage.Headers.Add(HttpConstants.HttpHeaders.PartitionKey, "[]");
            requestMessage.OperationType = OperationType.Read;
            requestMessage.RequestOptions = new ItemRequestOptions
            {
                ReadConsistencyStrategy = strategy
            };

            // Should NOT throw
            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

        [TestMethod]
        [DataRow("Database")]
        [DataRow("Collection")]
        [DataRow("DatabaseAccount")]
        [DataRow("StoredProcedure")]
        public async Task LastCommittedSingleWriteRegion_DoesNotThrowForNonDocumentResourceTypesOnMultiMaster(string resourceTypeName)
        {
            ResourceType resourceType = (ResourceType)Enum.Parse(typeof(ResourceType), resourceTypeName);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(accountConsistencyLevel: Cosmos.ConsistencyLevel.Session);

            System.Reflection.PropertyInfo prop = typeof(DocumentClient).GetProperty(
                "UseMultipleWriteLocations",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop.SetValue(client.DocumentClient, true);

            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ReadConsistencyStrategy],
                    $"ReadConsistencyStrategy header should not be set for non-document resource type {resourceTypeName}");
                Assert.IsNull(request.Headers[HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion],
                    $"Hub region header should not be set for non-document resource type {resourceTypeName}");
                return TestHandler.ReturnSuccess();
            });

            RequestInvokerHandler invoker = new RequestInvokerHandler(
                client,
                requestedClientConsistencyLevel: null,
                requestedClientReadConsistencyStrategy: Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion,
                requestedClientPriorityLevel: null,
                requestedClientThroughputBucket: null)
            {
                InnerHandler = testHandler
            };

            RequestMessage requestMessage = new RequestMessage(HttpMethod.Get, new System.Uri("https://dummy.documents.azure.com:443/dbs"))
            {
                ResourceType = resourceType
            };
            requestMessage.OperationType = OperationType.Read;

            await invoker.SendAsync(requestMessage, new CancellationToken());
        }

    }
}
