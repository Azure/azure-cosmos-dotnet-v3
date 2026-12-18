//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.IO;
    using System.IO.Compression;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Fluent;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class CosmosItemUnitTests
    {
        [DataTestMethod]
        [Timeout(10000)]
        [DataRow((int)OperationType.Create)]
        [DataRow((int)OperationType.Upsert)]
        [DataRow((int)OperationType.Replace)]
        [DataRow((int)OperationType.Delete)]
        [DataRow((int)OperationType.Read)]
        [DataRow((int)OperationType.Patch)]
        public async Task PublicPointOperationRejectsThroughputBucketOnlyWithBulk(int operationValue)
        {
            OperationType operation = (OperationType)operationValue;
            foreach (bool bulk in new[] { true, false })
            {
                int requests = 0;
                TestHandler transport = new TestHandler((request, cancellationToken) =>
                {
                    requests++;
                    Assert.AreEqual(operation, request.OperationType);
                    Assert.AreEqual("1", request.Headers[HttpConstants.HttpHeaders.ThroughputBucket]);
                    return Task.FromResult(new ResponseMessage(HttpStatusCode.OK));
                });
                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                    builder => builder.WithBulkExecution(bulk).AddCustomHandlers(transport));
                Container container = client.GetContainer("db", "coll");
                ItemRequestOptions options = new ItemRequestOptions { ThroughputBucket = 1 };
                Cosmos.PartitionKey pk = new Cosmos.PartitionKey("pk");
                object item = new { id = "item", pk = "pk" };
                Func<Task> execute = operation switch
                {
                    OperationType.Create => async () => await container.CreateItemAsync(item, pk, options),
                    OperationType.Upsert => async () => await container.UpsertItemAsync(item, pk, options),
                    OperationType.Replace => async () => await container.ReplaceItemAsync(item, "item", pk, options),
                    OperationType.Delete => async () => await container.DeleteItemAsync<object>("item", pk, options),
                    OperationType.Read => async () => await container.ReadItemAsync<object>("item", pk, options),
                    OperationType.Patch => async () => await container.PatchItemAsync<object>("item", pk,
                        new[] { PatchOperation.Set("/value", 1) }, new PatchItemRequestOptions { ThroughputBucket = 1 }),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                };
                if (bulk)
                {
                    InvalidOperationException error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(execute);
                    Assert.AreEqual(ClientResources.UnsupportedBulkRequestOptions, error.Message);
                    Assert.AreEqual(0, requests);
                }
                else
                {
                    await execute();
                    Assert.AreEqual(1, requests);
                }
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CreateItem_PkMismatch_RefreshesAndRetriesOnce(bool alwaysMismatch)
        {
            PkMismatchDocumentClient documentClient = new PkMismatchDocumentClient();
            using CosmosClient client = new CosmosClientBuilder("http://localhost", MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey)
                .Build(documentClient);
            List<string> keys = new List<string>();
            var item = new { id = "id", field1 = "v1", field2 = "v2" };
            client.RequestHandler.InnerHandler = new TestHandler((request, token) =>
            {
                keys.Add(request.Headers.PartitionKey);
                bool mismatch = keys.Count == 1 || alwaysMismatch;
                ResponseMessage response = new ResponseMessage(
                    mismatch ? HttpStatusCode.BadRequest : HttpStatusCode.Created, request)
                {
                    Content = MockCosmosUtil.Serializer.ToStream(item)
                };
                response.Headers.SubStatusCode = mismatch ? SubStatusCodes.PartitionKeyMismatch : SubStatusCodes.Unknown;
                return Task.FromResult(response);
            });
            Container container = client.GetContainer("db", "c");
            if (alwaysMismatch)
            {
                CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(() => container.CreateItemAsync(item));
                Assert.AreEqual(HttpStatusCode.BadRequest, exception.StatusCode);
                Assert.AreEqual(1001, exception.SubStatusCode);
            }
            else
            {
                ItemResponse<object> response = await container.CreateItemAsync<object>(item);
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            }

            CollectionAssert.AreEqual(new[] { "[\"v1\"]", "[\"v2\"]" }, keys);
            Assert.AreEqual(2, documentClient.CollectionCache.ReadCount, "Initial metadata read plus one refresh.");
        }

        private sealed class PkMismatchDocumentClient : MockDocumentClient
        {
            public PkMismatchCollectionCache CollectionCache { get; } = new PkMismatchCollectionCache();

            internal override Task<ClientCollectionCache> GetCollectionCacheAsync(ITrace trace)
            {
                return Task.FromResult<ClientCollectionCache>(this.CollectionCache);
            }
        }

        private sealed class PkMismatchCollectionCache : ClientCollectionCache
        {
            public PkMismatchCollectionCache()
                : base(null, Mock.Of<IStoreModel>(), null, null, null, false)
            {
            }

            public int ReadCount { get; private set; }

            protected override Task<ContainerProperties> GetByNameAsync(
                string apiVersion, string resourceAddress, ITrace trace,
                IClientSideRequestStatistics statistics, CancellationToken cancellationToken)
            {
                this.ReadCount++;
                ContainerProperties properties = ContainerProperties.CreateWithResourceId("testRid");
                properties.PartitionKey.Paths = new Collection<string> { this.ReadCount == 1 ? "/field1" : "/field2" };
                return Task.FromResult(properties);
            }
        }

        [TestMethod]
        [DataRow(false, true, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding is disabled at client level and enabled in container level.")]
        [DataRow(true, true, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding is enabled at client level and enabled in container level.")]
        [DataRow(false, false, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding iis disabled at client level and disabled in container level.")]
        [DataRow(true, false, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding is enabled at client level and disabled in container level.")]
        [DataRow(false, true, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding is disabled at client level and enabled in container level.")]
        [DataRow(true, true, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding is enabled at client level and enabled in container level.")]
        [DataRow(false, false, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding iis disabled at client level and disabled in container level.")]
        [DataRow(true, false, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding is enabled at client level and disabled in container level.")]
        public async Task TestItemPartitionKeyTypes(
            bool binaryEncodingEnabledInClient,
            bool binaryEncodingEnabledInContainer,
            bool useStjSerializer)
        {
            dynamic item = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };
            await VerifyItemOperations(
                new Cosmos.PartitionKey(item.pk),
                "[\"FF627B77-568E-4541-A47E-041EAC10E46F\"]",
                item,
                binaryEncodingEnabledInClient,
                binaryEncodingEnabledInContainer,
                useStjSerializer);

            item = new
            {
                id = Guid.NewGuid().ToString(),
                pk = 4567,
            };
            await VerifyItemOperations(
                new Cosmos.PartitionKey(item.pk),
                "[4567.0]",
                item,
                binaryEncodingEnabledInClient,
                binaryEncodingEnabledInContainer,
                useStjSerializer);

            item = new
            {
                id = Guid.NewGuid().ToString(),
                pk = 4567.1234,
            };
            await VerifyItemOperations(
                new Cosmos.PartitionKey(item.pk),
                "[4567.1234]",
                item,
                binaryEncodingEnabledInClient,
                binaryEncodingEnabledInContainer,
                useStjSerializer);

            item = new
            {
                id = Guid.NewGuid().ToString(),
                pk = true,
            };
            await VerifyItemOperations(
                new Cosmos.PartitionKey(item.pk),
                "[true]",
                item,
                binaryEncodingEnabledInClient,
                binaryEncodingEnabledInContainer,
                useStjSerializer);
        }

        [TestMethod]
        [DataRow(false, true, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding is disabled at client level and enabled in container level.")]
        [DataRow(true, true, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding is enabled at client level and enabled in container level.")]
        [DataRow(false, false, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding iis disabled at client level and disabled in container level.")]
        [DataRow(true, false, false, DisplayName = "Test scenario with CosmosJsonDotNetSerializer when binary encoding is enabled at client level and disabled in container level.")]
        [DataRow(false, true, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding is disabled at client level and enabled in container level.")]
        [DataRow(true, true, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding is enabled at client level and enabled in container level.")]
        [DataRow(false, false, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding iis disabled at client level and disabled in container level.")]
        [DataRow(true, false, true, DisplayName = "Test scenario with CosmosSystemTextJsonSerializer when binary encoding is enabled at client level and disabled in container level.")]
        public async Task TestNullItemPartitionKeyFlag(
            bool binaryEncodingEnabledInClient,
            bool binaryEncodingEnabledInContainer,
            bool useStjSerializer)
        {
            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString()
            };

            await VerifyItemOperations(new Cosmos.PartitionKey(Undefined.Value), "[{}]", testItem, binaryEncodingEnabledInClient, binaryEncodingEnabledInContainer, useStjSerializer);
        }

        [TestMethod]
        public async Task TestNullItemPartitionKeyBehavior()
        {
            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString()
            };

            await VerifyItemNullPartitionKeyExpectations(testItem, null);

            ItemRequestOptions requestOptions = new ItemRequestOptions();
            await VerifyItemNullPartitionKeyExpectations(testItem, requestOptions);
        }

        [TestMethod]
        public async Task TestBinaryResponseOnItemStreamOperations()
        {
            dynamic item = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            ItemRequestOptions requestOptions = new ItemRequestOptions()
            {
                EnableContentResponseOnWrite = true,
                EnableBinaryResponseOnPointOperations = true
            };

            await VerifyItemOperations(
                new Cosmos.PartitionKey(item.pk),
                "[\"FF627B77-568E-4541-A47E-041EAC10E46F\"]",
                item,
                true,
                true,
                false,
                requestOptions);
        }

        [TestMethod]
        [DataRow(true, DisplayName = "Test scenario when binary encoding is enabled at client level.")]
        [DataRow(false, DisplayName = "Test scenario when binary encoding is disabled at client level.")]
        public async Task CreateItemAsync_WithNonSeekableStream_ShouldConvertToClonnableStream(bool binaryEncodingEnabledInClient)
        {
            try
            {
                if (binaryEncodingEnabledInClient)
                {
                    Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, "True");
                }

                dynamic item = new
                {
                    id = Guid.NewGuid().ToString(),
                    pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
                };

                ItemRequestOptions options = new();

                ResponseMessage response = null;
                HttpStatusCode httpStatusCode = HttpStatusCode.OK;
                int testHandlerHitCount = 0;
                string itemResponseString = "{\r\n    \\\"id\\\": \\\"60362d85-ce1e-4ceb-9af3-f2ddfebf4547\\\",\r\n    \\\"pk\\\": \\\"pk\\\",\r\n    \\\"name\\\": \\\"1856531480\\\",\r\n    " +
                    "\\\"email\\\": \\\"dkunda@test.com\\\",\r\n    \\\"body\\\": \\\"This document is intended for binary encoding test.\\\",\r\n    \\\"_rid\\\": \\\"fIsUAKsjjj0BAAAAAAAAAA==\\\",\r\n    " +
                    "\\\"_self\\\": \\\"dbs/fIsUAA==/colls/fIsUAKsjjj0=/docs/fIsUAKsjjj0BAAAAAAAAAA==/\\\",\r\n    \\\"_etag\\\": \\\"\\\\\"510096bc-0000-0d00-0000-66ccf70b0000\\\\\"\\\",\r\n    " +
                    "\\\"_attachments\\\": \\\"attachments/\\\",\r\n    \\\"_ts\\\": 1724708619\r\n}";

                TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                {
                    Assert.IsTrue(request.RequestUri.OriginalString.StartsWith(@"dbs/testdb/colls/testcontainer"));
                    Assert.AreEqual(options, request.RequestOptions);
                    Assert.AreEqual(ResourceType.Document, request.ResourceType);
                    Assert.IsNotNull(request.Headers.PartitionKey);
                    // Assert.AreEqual("\"[4567.1234]\"", request.Headers.PartitionKey);
                    testHandlerHitCount++;

                    bool shouldReturnBinaryResponse = request.Headers[HttpConstants.HttpHeaders.SupportedSerializationFormats] != null
                        && request.Headers[HttpConstants.HttpHeaders.SupportedSerializationFormats].Equals(SerializationFormatUtil.BinaryFormatWithSupportedFeatures);

                    Assert.AreEqual(binaryEncodingEnabledInClient, shouldReturnBinaryResponse);

                    response = new ResponseMessage(httpStatusCode, request, errorMessage: null)
                    {
                        Content = shouldReturnBinaryResponse
                        ? CosmosSerializerUtils.ConvertInputToNonSeekableBinaryStream(
                            itemResponseString,
                            JsonSerializer.Create())
                        : CosmosSerializerUtils.ConvertInputToTextStream(
                            itemResponseString,
                            JsonSerializer.Create())
                    };
                    return Task.FromResult(response);
                });

                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                    (builder) => builder.AddCustomHandlers(testHandler));

                Container container = client.GetDatabase("testdb")
                                            .GetContainer("testcontainer");

                ItemResponse<dynamic> itemResponse = await container.CreateItemAsync<dynamic>(
                    item: item,
                    requestOptions: options);

                Assert.IsNotNull(itemResponse);
                Assert.AreEqual(httpStatusCode, itemResponse.StatusCode);
                Assert.AreEqual(itemResponseString, itemResponse.Resource.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, null);
            }
        }

        [TestMethod]
        [DataRow(true, DisplayName = "Test scenario when binary encoding is enabled at client level.")]
        [DataRow(false, DisplayName = "Test scenario when binary encoding is disabled at client level.")]
        public async Task TestGetPartitionKeyValueFromStreamAsync(bool binaryEncodingEnabledInClient)
        {
            try
            {
                if (binaryEncodingEnabledInClient)
                {
                    Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, "True");
                }

                ContainerInternal mockContainer = (ContainerInternal)MockCosmosUtil.CreateMockCosmosClient().GetContainer("TestDb", "Test");
                Mock<ContainerInternal> containerMock = new Mock<ContainerInternal>();
                ContainerInternal container = containerMock.Object;

                containerMock.Setup(e => e.GetPartitionKeyPathTokensAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                    .Returns(Task.FromResult((IReadOnlyList<IReadOnlyList<string>>)new List<IReadOnlyList<string>> { new List<string> { "pk" } }));
                containerMock
                    .Setup(
                        x => x.GetPartitionKeyValueFromStreamAsync(
                            It.IsAny<Stream>(),
                            It.IsAny<ITrace>(),
                            It.IsAny<CancellationToken>()))
                    .Returns<Stream, ITrace, CancellationToken>(
                    (stream, trace, cancellationToken) => mockContainer.GetPartitionKeyValueFromStreamAsync(
                        stream,
                        trace,
                        cancellationToken));

                DateTime dateTime = new DateTime(2019, 05, 15, 12, 1, 2, 3, DateTimeKind.Utc);
                DateTimeOffset dateTimeOffset = new DateTimeOffset(2019, 05, 15, 12, 1, 2, 3, TimeSpan.Zero);
                Guid guid = Guid.NewGuid();

                //Test supported types
                List<dynamic> supportedTypesToTest = new List<dynamic> {
                    new { pk = true },
                    new { pk = false },
                    new { pk = byte.MaxValue },
                    new { pk = sbyte.MaxValue },
                    new { pk = short.MaxValue },
                    new { pk = ushort.MaxValue },
                    new { pk = int.MaxValue },
                    new { pk = uint.MaxValue },
                    new { pk = long.MaxValue },
                    new { pk = ulong.MaxValue },
                    new { pk = float.MaxValue },
                    new { pk = double.MaxValue },
                    new { pk = decimal.MaxValue },
                    new { pk = char.MaxValue },
                    new { pk = "test" },
                    new { pk = dateTime },
                    new { pk = dateTimeOffset},
                    new { pk = guid },
                };

                foreach (dynamic poco in supportedTypesToTest)
                {
                    Stream stream = MockCosmosUtil.Serializer.ToStream(poco);
                    object pk = await container.GetPartitionKeyValueFromStreamAsync(
                        stream,
                        NoOpTrace.Singleton,
                        default);
                    if (pk is bool boolValue)
                    {
                        Assert.AreEqual(poco.pk, boolValue);
                    }
                    else if (pk is double doubleValue)
                    {
                        if (poco.pk is float)
                        {
                            Assert.AreEqual(poco.pk, Convert.ToSingle(pk));
                        }
                        else if (poco.pk is double)
                        {
                            Assert.AreEqual(poco.pk, Convert.ToDouble(pk));
                        }
                        else if (poco.pk is decimal)
                        {
                            Assert.AreEqual(Convert.ToDouble(poco.pk), (double)pk);
                        }
                    }
                    else if (pk is string stringValue)
                    {
                        if (poco.pk is DateTime)
                        {
                            Assert.AreEqual(poco.pk.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), stringValue);
                        }
                        else if (poco.pk is DateTimeOffset)
                        {
                            Assert.AreEqual(poco.pk.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), stringValue);
                        }
                        else
                        {
                            Assert.AreEqual(poco.pk.ToString(), (string)pk);
                        }
                    }
                }

                //Unsupported types should throw
                List<dynamic> unsupportedTypesToTest = new List<dynamic> {
                new { pk = new { test = "test" } },
                new { pk = new int[]{ 1, 2, 3 } },
                new { pk = new ArraySegment<byte>(new byte[]{ 0 }) },
            };

                foreach (dynamic poco in unsupportedTypesToTest)
                {
                    await Assert.ThrowsExceptionAsync<ArgumentException>(async () => await container.GetPartitionKeyValueFromStreamAsync(
                        MockCosmosUtil.Serializer.ToStream(poco),
                        NoOpTrace.Singleton,
                        default(CancellationToken)));
                }

                //null should return null
                object pkValue = await container.GetPartitionKeyValueFromStreamAsync(
                    MockCosmosUtil.Serializer.ToStream(new { pk = (object)null }),
                    NoOpTrace.Singleton,
                    default);
                Assert.AreEqual(Cosmos.PartitionKey.Null, pkValue);
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, null);
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_CreateStream()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
            {
                ItemRequestOptions itemRequestOptions = new ItemRequestOptions();
                Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
                using (ResponseMessage streamResponse = await container.CreateItemStreamAsync(
                    partitionKey: partitionKey,
                    streamPayload: itemStream))
                {
                    mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
                }
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_UpsertStream()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
            {
                ItemRequestOptions itemRequestOptions = new ItemRequestOptions();
                Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
                using (ResponseMessage streamResponse = await container.UpsertItemStreamAsync(
                    partitionKey: partitionKey,
                    streamPayload: itemStream))
                {
                    mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
                }
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_ReplaceStream()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
            {
                ItemRequestOptions itemRequestOptions = new ItemRequestOptions();
                Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
                using (ResponseMessage streamResponse = await container.ReplaceItemStreamAsync(
                    partitionKey: partitionKey,
                    id: testItem.id,
                    streamPayload: itemStream))
                {
                    mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
                }
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_ReadStream()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
            {
                ItemRequestOptions itemRequestOptions = new ItemRequestOptions();
                Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
                using (ResponseMessage streamResponse = await container.ReadItemStreamAsync(
                    partitionKey: partitionKey,
                    id: testItem.id))
                {
                    mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
                }
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_DeleteStream()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            ItemRequestOptions itemRequestOptions = new ItemRequestOptions();
            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            using (ResponseMessage streamResponse = await container.DeleteItemStreamAsync(
                partitionKey: partitionKey,
                id: testItem.id))
            {
                mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_PatchStream()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            List<PatchOperation> patch = new List<PatchOperation>()
            {
                PatchOperation.Add("/new", "patched")
            };

            ItemRequestOptions itemRequestOptions = new ItemRequestOptions();
            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            using (ResponseMessage streamResponse = await container.PatchItemStreamAsync(
                partitionKey: partitionKey,
                id: testItem.id,
                patchOperations: patch))
            {
                mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_Create()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            ItemResponse<dynamic> response = await container.CreateItemAsync<dynamic>(
                testItem,
                partitionKey: partitionKey);
            mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_Upsert()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            ItemResponse<dynamic> response = await container.UpsertItemAsync<dynamic>(
                testItem,
                partitionKey: partitionKey);
            mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_Replace()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            ItemResponse<dynamic> response = await container.ReplaceItemAsync<dynamic>(
                testItem,
                testItem.id);
            mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_Read()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            ItemResponse<dynamic> response = await container.ReadItemAsync<dynamic>(
                id: testItem.id,
                partitionKey: partitionKey);
            mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_Delete()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            ItemResponse<dynamic> response = await container.DeleteItemAsync<dynamic>(
                partitionKey: partitionKey,
                id: testItem.id);

            mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task AllowBatchingRequestsSendsToExecutor_Patch()
        {
            (ContainerInternal container, Mock<BatchAsyncContainerExecutor> mockedExecutor) = this.CreateMockBulkCosmosClientContext();

            dynamic testItem = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };

            List<PatchOperation> patch = new List<PatchOperation>()
            {
                PatchOperation.Add("/new", "patched")
            };

            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(testItem.pk);
            ItemResponse<dynamic> response = await container.PatchItemAsync<dynamic>(
                testItem.id,
                partitionKey,
                patch);

            mockedExecutor.Verify(c => c.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task PartitionKeyDeleteUnitTest()
        {
            dynamic item = new
            {
                id = Guid.NewGuid().ToString(),
                pk = "FF627B77-568E-4541-A47E-041EAC10E46F",
            };
            await this.VerifyPartitionKeyDeleteOperation(new Cosmos.PartitionKey(item.pk), "[\"FF627B77-568E-4541-A47E-041EAC10E46F\"]");
        }

        [TestMethod]
        public async Task TestNestedPartitionKeyValueFromStreamAsync()
        {
            ContainerInternal originalContainer = (ContainerInternal)MockCosmosUtil.CreateMockCosmosClient().GetContainer("TestDb", "Test");

            Mock<ContainerCore> mockedContainer = new Mock<ContainerCore>(
                originalContainer.ClientContext,
                (DatabaseInternal)originalContainer.Database,
                originalContainer.Id,
                null)
            {
                CallBase = true
            };

            mockedContainer.Setup(e => e.GetPartitionKeyPathTokensAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult((IReadOnlyList<IReadOnlyList<string>>)new List<IReadOnlyList<string>> { new List<string> { "a", "b", "c" } }));

            ContainerInternal containerWithMockPartitionKeyPath = mockedContainer.Object;

            List<dynamic> invalidNestedItems = new List<dynamic>
            {
                new // a/b/d (leaf invalid)
                {
                    id = Guid.NewGuid().ToString(),
                    a = new
                    {
                        b = new
                        {
                            d = "pk1",
                        }
                    }
                },
                new // a/d/c (middle invalid)
                {
                    id = Guid.NewGuid().ToString(),
                    a = new
                    {
                        d = new
                        {
                            c = "pk1",
                        }
                    }
                },
                new // nested/a/b/c (root invalid)
                {
                    id = Guid.NewGuid().ToString(),
                    nested = new
                    {
                        a = new
                        {
                            b = new
                            {
                                c = "pk1",
                            }
                        }
                    }
                },
                new // nested/a/b/c/d (root & tail invalid)
                {
                    id = Guid.NewGuid().ToString(),
                    nested = new
                    {
                        a = new
                        {
                            b = new
                            {
                                c = new
                                {
                                    d = "pk1"
                                }
                            }
                        }
                    }
                }
            };

            foreach (dynamic poco in invalidNestedItems)
            {
                object pk = await containerWithMockPartitionKeyPath.GetPartitionKeyValueFromStreamAsync(
                    MockCosmosUtil.Serializer.ToStream(poco),
                    NoOpTrace.Singleton,
                    default(CancellationToken));
                Assert.IsTrue(object.Equals(Cosmos.PartitionKey.None, pk));
            }
        }

        [TestMethod]
        public async Task TestMultipleNestedPartitionKeyValueFromStreamAsync()
        {
            ContainerInternal originalContainer = (ContainerInternal)MockCosmosUtil.CreateMockCosmosClient().GetContainer("TestDb", "Test");

            Mock<ContainerCore> mockedContainer = new Mock<ContainerCore>(
                originalContainer.ClientContext,
                (DatabaseInternal)originalContainer.Database,
                originalContainer.Id,
                null)
            {
                CallBase = true
            };

            mockedContainer.Setup(e => e.GetPartitionKeyPathTokensAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult((IReadOnlyList<IReadOnlyList<string>>)new List<IReadOnlyList<string>> { new List<string> { "a", "b", "c" }, new List<string> { "a", "e", "f" } }));

            ContainerInternal containerWithMockPartitionKeyPath = mockedContainer.Object;

            List<dynamic> validNestedItems = new List<dynamic>
            {
                (
                    new // a/b/c (Specify only one partition key)
                    {
                        id = Guid.NewGuid().ToString(),
                        a = new
                        {
                            b = new
                            {
                                c = 10,
                            }
                        }
                    },
                    "[10.0,{}]"
                ),
                (
                    new // 
                    {
                        id = Guid.NewGuid().ToString(),
                        a = new
                        {
                            b = new
                            {
                                c = 10,
                            },
                            e = new
                            {
                                f = 15,
                            }
                        }
                    },
                    "[10.0,15.0]"
                ),
                (
                    new
                    {
                        id = Guid.NewGuid().ToString(),
                        a = new
                        {
                            b = new
                            {
                                c = 10,
                            },
                            e = new
                            {
                                f = default(string), //null
                            }
                        }
                    },
                    "[10.0,null]"
                ),
                (
                    new
                    {
                        id = Guid.NewGuid().ToString(),
                        a = new
                        {
                            e = new
                            {
                                f = 10,
                            }
                        }
                    },
                    "[{},10.0]"
                ),
                (
                    new
                    {
                        id = Guid.NewGuid().ToString(),
                        a = new
                        {
                            e = 10,
                            b = new
                            {
                                k = 10,
                            }
                        }

                    },
                    "[{},{}]"
                )
            };

            foreach (dynamic poco in validNestedItems)
            {
                Cosmos.PartitionKey pk = await containerWithMockPartitionKeyPath.GetPartitionKeyValueFromStreamAsync(
                    MockCosmosUtil.Serializer.ToStream(poco.Item1),
                    NoOpTrace.Singleton,
                    default(CancellationToken));
                string partitionKeyString = pk.InternalKey.ToJsonString();
                Assert.AreEqual(poco.Item2, partitionKeyString);
            }

        }

        private (ContainerInternal, Mock<BatchAsyncContainerExecutor>) CreateMockBulkCosmosClientContext()
        {
            CosmosClientContext context = MockCosmosUtil.CreateMockCosmosClient(
                builder => builder.WithBulkExecution(true)).ClientContext;
            Mock<CosmosClientContext> mockContext = new Mock<CosmosClientContext>();
            mockContext.Setup(x => x.CreateLink(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns<string, string, string>((x, y, z) => context.CreateLink(x, y, z));
            mockContext.Setup(x => x.ClientOptions).Returns(context.ClientOptions);
            mockContext.Setup(x => x.ResponseFactory).Returns(context.ResponseFactory);
            mockContext.Setup(x => x.SerializerCore).Returns(context.SerializerCore);
            mockContext.Setup(x => x.DocumentClient).Returns(context.DocumentClient);

            mockContext.Setup(x => x.OperationHelperAsync<ResponseMessage>(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<OperationType>(),
                It.IsAny<RequestOptions>(),
                It.IsAny<Func<ITrace, Task<ResponseMessage>>>(),
                It.IsAny<(string OperationName, Func<ResponseMessage, OpenTelemetryAttributes> GetAttributes)?>(),
                It.IsAny<ResourceType?>(),
                It.IsAny<TraceComponent>(),
                It.IsAny<TraceLevel>()))
               .Returns<string, string, string, OperationType, RequestOptions, Func<ITrace, Task<ResponseMessage>>, (string OperationName, Func<ResponseMessage, OpenTelemetryAttributes> GetAttributes)?, ResourceType?, TraceComponent, TraceLevel>(
                (operationName, containerName, databaseName, operationType, requestOptions, func, oTelFunc, resourceType, comp, level) => func(NoOpTrace.Singleton));

            mockContext.Setup(x => x.OperationHelperAsync<ItemResponse<dynamic>>(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<OperationType>(),
                It.IsAny<RequestOptions>(),
                It.IsAny<Func<ITrace, Task<ItemResponse<dynamic>>>>(),
                It.IsAny<(string OperationName, Func<ItemResponse<dynamic>, OpenTelemetryAttributes> GetAttributes)?>(),
                It.IsAny<ResourceType?>(),
                It.IsAny<TraceComponent>(),
                It.IsAny<TraceLevel>()))
               .Returns<string, string, string, OperationType, RequestOptions, Func<ITrace, Task<ItemResponse<dynamic>>>, (string OperationName, Func<ItemResponse<dynamic>, OpenTelemetryAttributes> GetAttributes)?, ResourceType?, TraceComponent, TraceLevel>(
                (operationName, containerName, databaseName, operationType, requestOptions, func, oTelFunc, resourceType, comp, level) => func(NoOpTrace.Singleton));

            mockContext.Setup(x => x.ProcessResourceOperationStreamAsync(
                It.IsAny<string>(),
                It.IsAny<ResourceType>(),
                It.IsAny<OperationType>(),
                It.IsAny<RequestOptions>(),
                It.IsAny<ContainerInternal>(),
                It.IsAny<Cosmos.PartitionKey?>(),
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<Action<RequestMessage>>(),
                It.IsAny<ITrace>(),
                It.IsAny<CancellationToken>())).Returns<string, ResourceType, OperationType, RequestOptions, ContainerInternal, Cosmos.PartitionKey, string, Stream, Action<RequestMessage>, ITrace, CancellationToken>(
                (uri, resourceType, operationType, requestOptions, containerInternal, pk, itemId, stream, requestEnricher, trace, cancellationToken) =>
                 context.ProcessResourceOperationStreamAsync(
                     uri,
                     resourceType,
                     operationType,
                     requestOptions,
                     containerInternal,
                     pk,
                     itemId,
                     stream,
                     requestEnricher,
                     trace,
                     cancellationToken));

            Mock<BatchAsyncContainerExecutor> mockedExecutor = this.GetMockedBatchExcecutor();
            mockContext.Setup(x => x.GetExecutorForContainer(It.IsAny<ContainerInternal>())).Returns(mockedExecutor.Object);

            DatabaseInternal db = new DatabaseInlineCore(mockContext.Object, "test");
            ContainerInternal container = new ContainerInlineCore(mockContext.Object, db, "test");

            return (container, mockedExecutor);
        }

        private async Task VerifyItemNullPartitionKeyExpectations(
            dynamic testItem,
            ItemRequestOptions requestOptions = null)
        {
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.IsNotNull(request.Headers.PartitionKey);
                JToken.Parse(Documents.Routing.PartitionKeyInternal.Undefined.ToString());
                Assert.IsTrue(new JTokenEqualityComparer().Equals(
                        JToken.Parse(Documents.Routing.PartitionKeyInternal.Undefined.ToString()),
                        JToken.Parse(request.Headers.PartitionKey)),
                        "Arguments {0} {1} ", Documents.Routing.PartitionKeyInternal.Undefined.ToString(), request.Headers.PartitionKey);

                return Task.FromResult(new ResponseMessage(HttpStatusCode.OK));
            });

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                (cosmosClientBuilder) => cosmosClientBuilder.AddCustomHandlers(testHandler));

            Container container = client.GetDatabase("testdb")
                                        .GetContainer("testcontainer");

            await container.CreateItemAsync<dynamic>(
                    item: testItem,
                    requestOptions: requestOptions);

            await container.UpsertItemAsync<dynamic>(
                    item: testItem,
                    requestOptions: requestOptions);

            await container.ReplaceItemAsync<dynamic>(
                    id: testItem.id,
                    item: testItem,
                    requestOptions: requestOptions);
        }

        private async Task VerifyItemOperations(
            Cosmos.PartitionKey partitionKey,
            string partitionKeySerialized,
            dynamic testItem,
            bool binaryEncodingEnabledInClient,
            bool binaryEncodingEnabledInContainer,
            bool useStjSerializer,
            ItemRequestOptions requestOptions = null)
        {
            try
            {
                if (binaryEncodingEnabledInClient)
                {
                    Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, "True");
                }

                ResponseMessage response = null;
                HttpStatusCode httpStatusCode = HttpStatusCode.OK;
                int testHandlerHitCount = 0;
                string itemResponseString = "{\r\n    \\\"id\\\": \\\"60362d85-ce1e-4ceb-9af3-f2ddfebf4547\\\",\r\n    \\\"pk\\\": \\\"pk\\\",\r\n    \\\"name\\\": \\\"1856531480\\\",\r\n    " +
                    "\\\"email\\\": \\\"dkunda@test.com\\\",\r\n    \\\"body\\\": \\\"This document is intended for binary encoding test.\\\",\r\n    \\\"_rid\\\": \\\"fIsUAKsjjj0BAAAAAAAAAA==\\\",\r\n    " +
                    "\\\"_self\\\": \\\"dbs/fIsUAA==/colls/fIsUAKsjjj0=/docs/fIsUAKsjjj0BAAAAAAAAAA==/\\\",\r\n    \\\"_etag\\\": \\\"\\\\\"510096bc-0000-0d00-0000-66ccf70b0000\\\\\"\\\",\r\n    " +
                    "\\\"_attachments\\\": \\\"attachments/\\\",\r\n    \\\"_ts\\\": 1724708619\r\n}";

                TestHandler testHandler = new TestHandler((request, cancellationToken) =>
                {
                    Assert.IsTrue(request.RequestUri.OriginalString.StartsWith(@"dbs/testdb/colls/testcontainer"));
                    Assert.AreEqual(requestOptions, request.RequestOptions);
                    Assert.AreEqual(ResourceType.Document, request.ResourceType);
                    Assert.IsNotNull(request.Headers.PartitionKey);
                    Assert.AreEqual(partitionKeySerialized, request.Headers.PartitionKey);
                    testHandlerHitCount++;

                    Assert.AreEqual(
                        binaryEncodingEnabledInClient ? "CosmosBinary+Base64Strings+NumberArrays+UInt64" : null,
                        request.Headers[HttpConstants.HttpHeaders.SupportedSerializationFormats]);

                    bool shouldReturnBinaryResponse = binaryEncodingEnabledInContainer
                        && request.Headers[HttpConstants.HttpHeaders.SupportedSerializationFormats] != null;

                    response = new ResponseMessage(httpStatusCode, request, errorMessage: null)
                    {
                        Content = shouldReturnBinaryResponse
                        ? CosmosSerializerUtils.ConvertInputToBinaryStream(
                            itemResponseString,
                            JsonSerializer.Create())
                        : CosmosSerializerUtils.ConvertInputToTextStream(
                            itemResponseString,
                            JsonSerializer.Create())
                    };
                    return Task.FromResult(response);
                });

                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                    (builder) =>
                    {
                        if (useStjSerializer)
                        {
                            builder.WithSystemTextJsonSerializerOptions(new System.Text.Json.JsonSerializerOptions());
                        }

                        builder.AddCustomHandlers(testHandler);
                    });

                Container container = client.GetDatabase("testdb")
                                            .GetContainer("testcontainer");

                ItemResponse<dynamic> itemResponse = await container.CreateItemAsync<dynamic>(
                    item: testItem,
                    requestOptions: requestOptions);
                Assert.IsNotNull(itemResponse);
                Assert.AreEqual(httpStatusCode, itemResponse.StatusCode);
                Assert.AreEqual(itemResponseString, itemResponse.Resource.ToString());

                itemResponse = await container.ReadItemAsync<dynamic>(
                    partitionKey: partitionKey,
                    id: testItem.id,
                    requestOptions: requestOptions);
                Assert.IsNotNull(itemResponse);
                Assert.AreEqual(httpStatusCode, itemResponse.StatusCode);
                Assert.AreEqual(itemResponseString, itemResponse.Resource.ToString());

                itemResponse = await container.UpsertItemAsync<dynamic>(
                    item: testItem,
                    requestOptions: requestOptions);
                Assert.IsNotNull(itemResponse);
                Assert.AreEqual(httpStatusCode, itemResponse.StatusCode);
                Assert.AreEqual(itemResponseString, itemResponse.Resource.ToString());

                itemResponse = await container.ReplaceItemAsync<dynamic>(
                    id: testItem.id,
                    item: testItem,
                    requestOptions: requestOptions);
                Assert.IsNotNull(itemResponse);
                Assert.AreEqual(httpStatusCode, itemResponse.StatusCode);
                Assert.AreEqual(itemResponseString, itemResponse.Resource.ToString());

                itemResponse = await container.DeleteItemAsync<dynamic>(
                    partitionKey: partitionKey,
                    id: testItem.id,
                    requestOptions: requestOptions);
                Assert.IsNotNull(itemResponse);
                Assert.AreEqual(httpStatusCode, itemResponse.StatusCode);
                Assert.AreEqual(itemResponseString, itemResponse.Resource.ToString());

                Assert.AreEqual(5, testHandlerHitCount, "An operation did not make it to the handler");

                using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
                {
                    using (ResponseMessage streamResponse = await container.CreateItemStreamAsync(
                        partitionKey: partitionKey,
                        streamPayload: itemStream,
                        requestOptions: requestOptions))
                    {
                        Assert.IsNotNull(streamResponse);
                        Assert.AreEqual(httpStatusCode, streamResponse.StatusCode);
                        CosmosItemUnitTests.AssertOnBinaryEncodedContent(
                            streamResponse,
                            shouldExpectBinaryResponse: requestOptions?.EnableBinaryResponseOnPointOperations);
                    }
                }

                using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
                {
                    using (ResponseMessage streamResponse = await container.ReadItemStreamAsync(
                        partitionKey: partitionKey,
                        id: testItem.id,
                        requestOptions: requestOptions))
                    {
                        Assert.IsNotNull(streamResponse);
                        Assert.AreEqual(httpStatusCode, streamResponse.StatusCode);
                        CosmosItemUnitTests.AssertOnBinaryEncodedContent(
                            streamResponse,
                            shouldExpectBinaryResponse: requestOptions?.EnableBinaryResponseOnPointOperations);
                    }
                }

                using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
                {
                    using (ResponseMessage streamResponse = await container.UpsertItemStreamAsync(
                        partitionKey: partitionKey,
                        streamPayload: itemStream,
                        requestOptions: requestOptions))
                    {
                        Assert.IsNotNull(streamResponse);
                        Assert.AreEqual(httpStatusCode, streamResponse.StatusCode);
                        CosmosItemUnitTests.AssertOnBinaryEncodedContent(
                            streamResponse,
                            shouldExpectBinaryResponse: requestOptions?.EnableBinaryResponseOnPointOperations);
                    }
                }

                using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
                {
                    using (ResponseMessage streamResponse = await container.ReplaceItemStreamAsync(
                        partitionKey: partitionKey,
                        id: testItem.id,
                        streamPayload: itemStream,
                        requestOptions: requestOptions))
                    {
                        Assert.IsNotNull(streamResponse);
                        Assert.AreEqual(httpStatusCode, streamResponse.StatusCode);
                        CosmosItemUnitTests.AssertOnBinaryEncodedContent(
                            streamResponse,
                            shouldExpectBinaryResponse: requestOptions?.EnableBinaryResponseOnPointOperations);
                    }
                }

                using (Stream itemStream = MockCosmosUtil.Serializer.ToStream<dynamic>(testItem))
                {
                    using (ResponseMessage streamResponse = await container.DeleteItemStreamAsync(
                        partitionKey: partitionKey,
                        id: testItem.id,
                        requestOptions: requestOptions))
                    {
                        Assert.IsNotNull(streamResponse);
                        Assert.AreEqual(httpStatusCode, streamResponse.StatusCode);
                        CosmosItemUnitTests.AssertOnBinaryEncodedContent(
                            streamResponse,
                            shouldExpectBinaryResponse: requestOptions?.EnableBinaryResponseOnPointOperations);
                    }
                }

                Assert.AreEqual(10, testHandlerHitCount, "A stream operation did not make it to the handler");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, null);
            }
        }

        private static void AssertOnBinaryEncodedContent(
            ResponseMessage streamResponse,
            bool? shouldExpectBinaryResponse)
        {
            if (shouldExpectBinaryResponse != null && shouldExpectBinaryResponse.Value)
            {
                Assert.IsTrue(
                    CosmosSerializerUtils.CheckFirstBufferByte(
                        streamResponse.Content,
                        Cosmos.Json.JsonSerializationFormat.Binary,
                        out byte[] byteArray));
                Assert.IsNotNull(byteArray);
                Assert.AreEqual(Cosmos.Json.JsonSerializationFormat.Binary, (Cosmos.Json.JsonSerializationFormat)byteArray[0]);
            }
            else
            {
                Assert.IsFalse(
                    CosmosSerializerUtils.CheckFirstBufferByte(
                        streamResponse.Content,
                        Cosmos.Json.JsonSerializationFormat.Binary,
                        out byte[] byteArray));
                Assert.IsNull(byteArray);
            }
        }

        private async Task VerifyPartitionKeyDeleteOperation(
            Cosmos.PartitionKey partitionKey,
            string partitionKeySerialized,
            RequestOptions requestOptions = null)
        {
            ResponseMessage response = null;
            HttpStatusCode httpStatusCode = HttpStatusCode.OK;
            int testHandlerHitCount = 0;
            TestHandler testHandler = new TestHandler((request, cancellationToken) =>
            {
                Assert.IsTrue(request.RequestUri.OriginalString.StartsWith(@"dbs/testdb/colls/testcontainer"));
                Assert.AreEqual(requestOptions, request.RequestOptions);
                Assert.AreEqual(ResourceType.PartitionKey, request.ResourceType);
                Assert.IsNotNull(request.Headers.PartitionKey);
                Assert.AreEqual(partitionKeySerialized, request.Headers.PartitionKey);
                testHandlerHitCount++;
                response = new ResponseMessage(httpStatusCode, request, errorMessage: null)
                {
                    Content = request.Content
                };
                return Task.FromResult(response);
            });

            CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                (builder) => builder.AddCustomHandlers(testHandler));

            Container container = client.GetDatabase("testdb")
                                        .GetContainer("testcontainer");

            ContainerInternal containerInternal = (ContainerInternal)container;
            ResponseMessage responseMessage = await containerInternal.DeleteAllItemsByPartitionKeyStreamAsync(
                partitionKey: partitionKey,
                requestOptions: requestOptions);
            Assert.IsNotNull(responseMessage);
            Assert.AreEqual(httpStatusCode, responseMessage.StatusCode);
            Assert.AreEqual(1, testHandlerHitCount, "The operation did not make it to the handler");
        }

        private Mock<BatchAsyncContainerExecutor> GetMockedBatchExcecutor()
        {
            Mock<BatchAsyncContainerExecutor> mockedExecutor = new Mock<BatchAsyncContainerExecutor>();

            mockedExecutor
                .Setup(e => e.AddAsync(It.IsAny<ItemBatchOperation>(), It.IsAny<ITrace>(), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TransactionalBatchOperationResult(HttpStatusCode.OK)
                {
                });

            return mockedExecutor;
        }

        private static Mock<ContainerInternal> CreateMockContainerWithProperties(ContainerProperties containerProperties)
        {
            Mock<ContainerInternal> mock = new Mock<ContainerInternal>();
            mock.Setup(x => x.GetCachedContainerPropertiesAsync(
                    It.IsAny<bool>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(containerProperties);
            return mock;
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_NonMultiHashPartitionKey_ReturnsOriginalPartitionKey()
        {
            ContainerProperties containerProperties = new ContainerProperties("myContainer", "/pk");

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            Cosmos.PartitionKey originalPk = new PartitionKeyBuilder().Add("pkValue").Build();

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                originalPk,
                "someItemId",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(originalPk.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_MultiHashWithoutIdAsLastPath_ReturnsOriginalPartitionKey()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/userId" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            Cosmos.PartitionKey originalPk = new PartitionKeyBuilder()
                .Add("tenant1")
                .Add("user1")
                .Build();

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                originalPk,
                "someItemId",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(originalPk.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_NullItemId_ThrowsArgumentException()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            await Assert.ThrowsExceptionAsync<ArgumentException>(async () =>
                await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                    new PartitionKeyBuilder().Add("tenant1").Build(),
                    null,
                    null,
                    CancellationToken.None));
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_EmptyItemId_ThrowsArgumentException()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            await Assert.ThrowsExceptionAsync<ArgumentException>(async () =>
                await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                    new PartitionKeyBuilder().Add("tenant1").Build(),
                    string.Empty,
                    null,
                    CancellationToken.None));
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_PartitionKeyWithCorrectComponentCount_AppendsId()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            Cosmos.PartitionKey originalPk = new PartitionKeyBuilder().Add("tenant1").Build();

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                originalPk,
                "item123",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);

            Cosmos.PartitionKey expected = new PartitionKeyBuilder()
                .Add("tenant1")
                .Add("item123")
                .Build();
            Assert.AreEqual(expected.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_PartitionKeyWithWrongComponentCount_ReturnsOriginalPartitionKey()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/category", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            Cosmos.PartitionKey originalPk = new PartitionKeyBuilder().Add("tenant1").Build();

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                originalPk,
                "item123",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(originalPk.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_NullPartitionKey_CreatesPartitionKeyWithId()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                null,
                "item123",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);

            Cosmos.PartitionKey expected = new PartitionKeyBuilder().AddNullValue().Add("item123").Build();
            Assert.AreEqual(expected.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_ThreeLevelHPK_AppendsIdCorrectly()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/category", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            Cosmos.PartitionKey originalPk = new PartitionKeyBuilder()
                .Add("tenant1")
                .Add("catA")
                .Build();

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                originalPk,
                "item456",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);

            Cosmos.PartitionKey expected = new PartitionKeyBuilder()
                .Add("tenant1")
                .Add("catA")
                .Add("item456")
                .Build();
            Assert.AreEqual(expected.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_PartitionKeyAlreadyHasAllComponents_ReturnsOriginalPartitionKey()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            Cosmos.PartitionKey originalPk = new PartitionKeyBuilder()
                .Add("tenant1")
                .Add("item123")
                .Build();

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                originalPk,
                "item123",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(originalPk.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetAppended_PartitionKeyNone_ReturnsOriginalPartitionKey()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            (Cosmos.PartitionKey? result, Stream _) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                Cosmos.PartitionKey.None,
                "item123",
                null,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(Cosmos.PartitionKey.None.ToString(), result.Value.ToString());
        }

        [TestMethod]
        public async Task EnsureIdGetsAppended_NullItemId_MultiHashWithIdPath_ExtractsIdFromSeekableStream()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            string json = JsonConvert.SerializeObject(new { id = "myItemId", tenantId = "tenant1" });
            using Stream stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
            long originalPosition = stream.Position;

            (Cosmos.PartitionKey? result, Stream resultStream) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                null,
                null,
                stream,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Cosmos.PartitionKey expected = new PartitionKeyBuilder().AddNullValue().Add("myItemId").Build();
            Assert.AreEqual(expected.ToString(), result.Value.ToString());
            Assert.AreSame(stream, resultStream);
            Assert.AreEqual(originalPosition, resultStream.Position, "Stream position should be restored after reading");
        }

        [TestMethod]
        public async Task EnsureIdGetsAppended_NullItemId_MultiHashWithIdPath_ExtractsIdFromNonSeekableStream()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            string json = JsonConvert.SerializeObject(new { id = "myItemId", tenantId = "tenant1" });
            byte[] jsonBytes = System.Text.Encoding.UTF8.GetBytes(json);

            MemoryStream compressed = new MemoryStream();
            using (GZipStream gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
            {
                gzip.Write(jsonBytes, 0, jsonBytes.Length);
            }
            compressed.Position = 0;

            using GZipStream nonSeekableStream = new GZipStream(compressed, CompressionMode.Decompress);
            Assert.IsFalse(nonSeekableStream.CanSeek);

            (Cosmos.PartitionKey? result, Stream resultStream) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                null,
                null,
                nonSeekableStream,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Cosmos.PartitionKey expected = new PartitionKeyBuilder().AddNullValue().Add("myItemId").Build();
            Assert.AreEqual(expected.ToString(), result.Value.ToString());
            Assert.IsNotNull(resultStream);
            Assert.IsTrue(resultStream.CanSeek, "Non-seekable stream should be replaced with a seekable MemoryStream");
        }

        [TestMethod]
        public async Task EnsureIdGetsAppended_NonMultiHashPartitionKey_ReturnsOriginalPartitionKeyAndStream()
        {
            ContainerProperties containerProperties = new ContainerProperties("myContainer", "/pk");

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            string json = JsonConvert.SerializeObject(new { id = "myItemId", pk = "pkValue" });
            using Stream stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

            (Cosmos.PartitionKey? result, Stream resultStream) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                null,
                null,
                stream,
                CancellationToken.None);

            Assert.IsNull(result);
            Assert.AreSame(stream, resultStream);
        }

        [TestMethod]
        public async Task EnsureIdGetsAppended_ItemIdAlreadyProvided_UsesProvidedIdWithoutReadingStream()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            string json = JsonConvert.SerializeObject(new { id = "streamId", tenantId = "tenant1" });
            using Stream stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

            (Cosmos.PartitionKey? result, Stream resultStream) = await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                null,
                "existingId",
                stream,
                CancellationToken.None);

            Assert.IsNotNull(result);
            Cosmos.PartitionKey expected = new PartitionKeyBuilder().AddNullValue().Add("existingId").Build();
            Assert.AreEqual(expected.ToString(), result.Value.ToString());
            Assert.AreSame(stream, resultStream);
        }

        [TestMethod]
        public async Task EnsureIdGetsAppended_StreamWithNoIdField_ThrowsArgumentException()
        {
            ContainerProperties containerProperties = new ContainerProperties()
            {
                Id = "myContainer",
                PartitionKey = new PartitionKeyDefinition()
                {
                    Paths = new Collection<string> { "/tenantId", "/id" },
                    Kind = PartitionKind.MultiHash
                }
            };

            Mock<ContainerInternal> mockContainer = CosmosItemUnitTests.CreateMockContainerWithProperties(containerProperties);

            string json = JsonConvert.SerializeObject(new { tenantId = "tenant1", name = "test" });
            using Stream stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

            await Assert.ThrowsExceptionAsync<ArgumentException>(async () =>
                await mockContainer.Object.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(
                    null,
                    null,
                    stream,
                    CancellationToken.None));
        }
    }
}