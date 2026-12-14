//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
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
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class EncryptionContainerTests
    {
        private const string NewtonsoftProcessorName = "Newtonsoft";
    #if NET8_0_OR_GREATER
        private const string StreamProcessorName = "Stream";
    #endif

        private Mock<Container> innerContainerMock;
        private Mock<Encryptor> encryptorMock;
        private Mock<CosmosResponseFactory> responseFactoryMock;
        private Mock<CosmosSerializer> serializerMock;
        private Mock<FeedIterator> feedIteratorMock;
        private EncryptionContainer encryptionContainer;

        [TestInitialize]
        public void TestInitialize()
        {
            this.encryptionContainer = CreateEncryptionContainer(
                out this.innerContainerMock,
                out this.encryptorMock,
                out this.responseFactoryMock,
                out this.serializerMock);
            this.feedIteratorMock = new Mock<FeedIterator>();
        }

        [DataTestMethod]
        [DataRow("Create", HttpStatusCode.Created)]
        [DataRow("Replace", HttpStatusCode.OK)]
        [DataRow("Upsert", HttpStatusCode.OK)]
        public async Task EncryptableItem_WriteWithoutResponseContent_PreservesSuccessfulResponse(
            string operation,
            HttpStatusCode statusCode)
        {
            using ResponseMessage innerResponse = new (statusCode);
            using EncryptableItemStream item = CreateEncryptableStreamItem();

            ItemResponse<EncryptableItemStream> response = await this.WriteEncryptableItemAsync(
                operation, item, innerResponse);

            Assert.AreEqual(statusCode, response.StatusCode);
            Assert.AreSame(item, response.Resource);
            Assert.AreSame(innerResponse.Headers, response.Headers);
            Assert.ThrowsException<InvalidOperationException>(() => _ = item.DecryptableItem);
        }

        [DataTestMethod]
        [DataRow("Create", HttpStatusCode.Conflict, false)]
        [DataRow("Create", HttpStatusCode.Conflict, true)]
        [DataRow("Replace", HttpStatusCode.NotFound, false)]
        [DataRow("Replace", HttpStatusCode.NotFound, true)]
        [DataRow("Upsert", HttpStatusCode.TooManyRequests, false)]
        [DataRow("Upsert", HttpStatusCode.TooManyRequests, true)]
        public async Task EncryptableItem_WriteWithBodylessError_PreservesServiceError(
            string operation,
            HttpStatusCode statusCode,
            bool enableContentResponseOnWrite)
        {
            using ResponseMessage innerResponse = new (statusCode);
            innerResponse.Headers.Add("x-ms-activity-id", "typed-write-error");
            innerResponse.Headers.Add("x-ms-substatus", "1000");
            innerResponse.Headers.Add("x-ms-request-charge", "1.25");
            innerResponse.Headers.Add("x-ms-retry-after-ms", "1500");
            using EncryptableItemStream item = CreateEncryptableStreamItem();

            CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(() =>
                this.WriteEncryptableItemAsync(operation, item, innerResponse, enableContentResponseOnWrite));

            Assert.AreEqual(statusCode, exception.StatusCode);
            Assert.AreEqual("typed-write-error", exception.ActivityId);
            Assert.AreEqual(1000, exception.SubStatusCode);
            Assert.AreEqual(1.25, exception.RequestCharge);
            Assert.AreEqual(TimeSpan.FromMilliseconds(1500), exception.RetryAfter);
            Assert.IsNotNull(exception.Diagnostics);
            Assert.ThrowsException<ObjectDisposedException>(() => innerResponse.Content = null);
            Assert.ThrowsException<InvalidOperationException>(() => _ = item.DecryptableItem);
        }

        [DataTestMethod]
        [DataRow("Create")]
        [DataRow("Replace")]
        [DataRow("Upsert")]
        public async Task EncryptableItem_WriteWithBodylessError_PreservesExistingCosmosException(string operation)
        {
            using ResponseMessage innerResponse = new (HttpStatusCode.TooManyRequests, errorMessage: "synthetic throttling");
            CosmosException expected = Assert.ThrowsException<CosmosException>(() => innerResponse.EnsureSuccessStatusCode());
            using EncryptableItemStream item = CreateEncryptableStreamItem();

            CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(() =>
                this.WriteEncryptableItemAsync(operation, item, innerResponse));

            Assert.AreSame(expected, exception);
            StringAssert.Contains(exception.Message, "synthetic throttling");
            Assert.ThrowsException<ObjectDisposedException>(() => innerResponse.Content = null);
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public async Task CreateItemStreamAsync_StripsProcessorSelectorAndUsesStreamForRoundTrip()
        {
            const string keyId = "key";
            Dictionary<string, object> properties = CreateJsonProcessorPropertyBag(StreamProcessorName);
            EncryptionItemRequestOptions options = new ()
            {
                Properties = properties,
                EnableContentResponseOnWrite = true,
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = keyId,
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = new[] { "/secret" },
                },
            };
            EncryptionContainer container = new (this.innerContainerMock.Object, TestEncryptorFactory.CreateMde(keyId));
            PartitionKey partitionKey = new ("pk1");
            ItemRequestOptions forwardedOptions = null;
            Type encryptedPayloadType = null;
            JToken encryptedSecret = null;
            this.innerContainerMock
                .Setup(c => c.CreateItemStreamAsync(It.IsAny<Stream>(), partitionKey, It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
                .Returns((Stream encrypted, PartitionKey _, ItemRequestOptions forwarded, CancellationToken _) =>
                {
                    forwardedOptions = forwarded;
                    encryptedPayloadType = encrypted.GetType();
                    using StreamReader reader = new (encrypted, Encoding.UTF8, true, 1024, leaveOpen: true);
                    encryptedSecret = JObject.Parse(reader.ReadToEnd())["secret"];
                    encrypted.Position = 0;
                    return Task.FromResult(new ResponseMessage(HttpStatusCode.Created) { Content = encrypted });
                });

            using Stream payload = new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"pk\":\"pk1\",\"secret\":\"plaintext\"}"));
            using ResponseMessage response = await container.CreateItemStreamAsync(payload, partitionKey, options);

            Assert.AreNotSame(options, forwardedOptions);
            Assert.IsNull(forwardedOptions.Properties);
            Assert.AreEqual(true, forwardedOptions.EnableContentResponseOnWrite);
            Assert.AreSame(properties, options.Properties);
            Assert.AreEqual(StreamProcessorName, properties[JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey]);
            Assert.AreEqual(typeof(PooledMemoryStream), encryptedPayloadType);
            Assert.IsNotNull(encryptedSecret);
            Assert.AreNotEqual("plaintext", (string)encryptedSecret);
            Assert.IsInstanceOfType(response.Content, typeof(ReadOnlyBufferWriterStream));
            Assert.AreEqual("plaintext", (string)EncryptionProcessor.BaseSerializer.FromStream<JObject>(response.Content)["secret"]);
        }
#endif

        [TestMethod]
        public async Task DeleteItemStreamAsync_PreservesOtherCallerProperties()
        {
            const string selector = "Encryption-Json-Processor";
            const string callerKey = "caller-property";
            object callerValue = new ();
            Dictionary<string, object> properties = new (StringComparer.OrdinalIgnoreCase)
            {
                [selector] = NewtonsoftProcessorName,
                [callerKey] = callerValue,
            };
            ItemRequestOptions options = new () { Properties = properties, IfMatchEtag = "etag" };
            PartitionKey partitionKey = new ("pk1");
            ItemRequestOptions forwardedOptions = null;
            using ResponseMessage innerResponse = new (HttpStatusCode.NoContent);
            this.innerContainerMock
                .Setup(c => c.DeleteItemStreamAsync("doc1", partitionKey, It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
                .Callback((string _, PartitionKey _, ItemRequestOptions forwarded, CancellationToken _) => forwardedOptions = forwarded)
                .ReturnsAsync(innerResponse);

            await this.encryptionContainer.DeleteItemStreamAsync("doc1", partitionKey, options);

            Assert.AreEqual(1, forwardedOptions.Properties.Count);
            Assert.AreSame(callerValue, forwardedOptions.Properties["CALLER-PROPERTY"]);
            Assert.AreEqual("etag", forwardedOptions.IfMatchEtag);
            Assert.AreSame(properties, options.Properties);
            Assert.AreEqual(2, properties.Count);
            Assert.AreEqual(NewtonsoftProcessorName, properties[selector]);
        }

        [TestMethod]
        public async Task CreateItemStreamAsync_SelectorOnlyPassesBulkValidation()
        {
            using HttpClient httpClient = new (new Mock<HttpMessageHandler>(MockBehavior.Strict).Object);
            using CosmosClient client = new (
                "https://bulk-test.invalid",
                Convert.ToBase64String(new byte[64]),
                new CosmosClientOptions { AllowBulkExecution = true, HttpClientFactory = () => httpClient });
            EncryptionContainer container = new (client.GetContainer("test-db", "test-container"), this.encryptorMock.Object);
            ItemRequestOptions options = new () { Properties = CreateJsonProcessorPropertyBag(NewtonsoftProcessorName) };
            IOException readFailure = new ("Stop after bulk options validation, before I/O.");
            Mock<Stream> payload = new ();
            payload.SetupGet(s => s.CanSeek).Returns(true);
            payload.SetupGet(s => s.Length).Returns(1);
            payload.Setup(s => s.ReadAsync(It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(readFailure);

            IOException actual = await Assert.ThrowsExceptionAsync<IOException>(() =>
                container.CreateItemStreamAsync(payload.Object, new PartitionKey("pk1"), options));
            Assert.AreSame(readFailure, actual);
        }

        [DataTestMethod]
        [DynamicData(nameof(GetSupportedJsonProcessorsData), DynamicDataSourceType.Method)]
        public async Task GetItemQueryStreamIterator_ReturnsEncryptionFeedIteratorAsync(string jsonProcessor)
        {
            QueryDefinition queryDefinition = new QueryDefinition("SELECT * FROM c");
            QueryRequestOptions requestOptions = CreateRequestOptionsWithOverride(jsonProcessor);
            this.feedIteratorMock.SetupGet(f => f.HasMoreResults).Returns(true);
            ResponseMessage expectedResponse = new ResponseMessage(HttpStatusCode.TooManyRequests);
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedResponse);
            this.innerContainerMock
                .Setup(c => c.GetItemQueryStreamIterator(queryDefinition, "token", requestOptions))
                .Returns(this.feedIteratorMock.Object);

            FeedIterator iterator = this.encryptionContainer.GetItemQueryStreamIterator(
                queryDefinition,
                "token",
                requestOptions);

            Assert.IsInstanceOfType(iterator, typeof(EncryptionFeedIterator));
            Assert.IsTrue(iterator.HasMoreResults);

            ResponseMessage actualResponse = await iterator.ReadNextAsync();

            Assert.AreSame(expectedResponse, actualResponse);

            this.innerContainerMock.Verify(
                c => c.GetItemQueryStreamIterator(queryDefinition, "token", requestOptions),
                Times.Once);
            this.feedIteratorMock.Verify(
                f => f.ReadNextAsync(It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [DataTestMethod]
        [DynamicData(nameof(GetSupportedJsonProcessorsData), DynamicDataSourceType.Method)]
        public async Task GetItemQueryIterator_ReturnsTypedEncryptionFeedIteratorAsync(string jsonProcessor)
        {
            QueryDefinition queryDefinition = new QueryDefinition("SELECT * FROM c");
            QueryRequestOptions requestOptions = CreateRequestOptionsWithOverride(jsonProcessor);
            this.feedIteratorMock.SetupGet(f => f.HasMoreResults).Returns(true);
            ResponseMessage responseMessage = CreateOkResponse(CreateFeedPayload());
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(responseMessage);
            this.innerContainerMock
                .Setup(c => c.GetItemQueryStreamIterator(queryDefinition, "token", requestOptions))
                .Returns(this.feedIteratorMock.Object);

            FeedIterator<DecryptableItem> typedIterator = this.encryptionContainer.GetItemQueryIterator<DecryptableItem>(
                queryDefinition,
                "token",
                requestOptions);

            Assert.IsInstanceOfType(typedIterator, typeof(EncryptionFeedIterator<DecryptableItem>));
            Assert.IsTrue(typedIterator.HasMoreResults);

            FeedResponse<DecryptableItem> feedResponse = await typedIterator.ReadNextAsync();
            DecryptableItem decryptableItem = feedResponse.Resource.Single();

            if (string.Equals(jsonProcessor, NewtonsoftProcessorName, StringComparison.Ordinal))
            {
                Assert.IsInstanceOfType(decryptableItem, typeof(DecryptableItemCore));
            }
#if NET8_0_OR_GREATER
            else
            {
                Assert.IsInstanceOfType(decryptableItem, typeof(StreamDecryptableItem));
            }
#endif

            this.innerContainerMock.Verify(
                c => c.GetItemQueryStreamIterator(queryDefinition, "token", requestOptions),
                Times.Once);
            this.feedIteratorMock.Verify(
                f => f.ReadNextAsync(It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [TestMethod]
        public async Task GetItemQueryIterator_DefaultsToNewtonsoftJsonProcessorWhenOverrideMissingAsync()
        {
            QueryDefinition queryDefinition = new QueryDefinition("SELECT * FROM c");
            QueryRequestOptions requestOptions = new QueryRequestOptions();

            string payload = "{\"Documents\":[{\"id\":\"doc1\"}]}";
            ResponseMessage responseMessage = CreateOkResponse(payload);
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(responseMessage);
            this.innerContainerMock
                .Setup(c => c.GetItemQueryStreamIterator(queryDefinition, null, requestOptions))
                .Returns(this.feedIteratorMock.Object);

            FeedIterator<DecryptableItem> typedIterator = this.encryptionContainer.GetItemQueryIterator<DecryptableItem>(
                queryDefinition,
                continuationToken: null,
                requestOptions: requestOptions);

            FeedResponse<DecryptableItem> feedResponse = await typedIterator.ReadNextAsync();
            DecryptableItem decryptableItem = feedResponse.Resource.Single();

            Assert.IsInstanceOfType(decryptableItem, typeof(DecryptableItemCore));
        }

        [DataTestMethod]
        [DynamicData(nameof(GetSupportedJsonProcessorsData), DynamicDataSourceType.Method)]
        public async Task GetChangeFeedIterator_ReturnsTypedEncryptionFeedIteratorAsync(string jsonProcessor)
        {
            ChangeFeedStartFrom startFrom = ChangeFeedStartFrom.Beginning();
            ChangeFeedMode mode = ChangeFeedMode.Incremental;
            ChangeFeedRequestOptions requestOptions = new ChangeFeedRequestOptions
            {
                Properties = CreateJsonProcessorPropertyBag(jsonProcessor)
            };

            this.feedIteratorMock.SetupGet(f => f.HasMoreResults).Returns(true);
            ResponseMessage responseMessage = CreateOkResponse(CreateFeedPayload());
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(responseMessage);
            this.innerContainerMock
                .Setup(c => c.GetChangeFeedStreamIterator(startFrom, mode, requestOptions))
                .Returns(this.feedIteratorMock.Object);

            FeedIterator<DecryptableItem> typedIterator = this.encryptionContainer.GetChangeFeedIterator<DecryptableItem>(
                startFrom,
                mode,
                requestOptions);

            Assert.IsInstanceOfType(typedIterator, typeof(EncryptionFeedIterator<DecryptableItem>));
            Assert.IsTrue(typedIterator.HasMoreResults);

            FeedResponse<DecryptableItem> feedResponse = await typedIterator.ReadNextAsync();
            DecryptableItem decryptableItem = feedResponse.Resource.Single();

            if (string.Equals(jsonProcessor, NewtonsoftProcessorName, StringComparison.Ordinal))
            {
                Assert.IsInstanceOfType(decryptableItem, typeof(DecryptableItemCore));
            }
#if NET8_0_OR_GREATER
            else
            {
                Assert.IsInstanceOfType(decryptableItem, typeof(StreamDecryptableItem));
            }
#endif

            this.innerContainerMock.Verify(
                c => c.GetChangeFeedStreamIterator(startFrom, mode, requestOptions),
                Times.Once);
            this.feedIteratorMock.Verify(
                f => f.ReadNextAsync(It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [TestMethod]
        public async Task GetChangeFeedProcessorBuilder_WrapsDecryptableDelegateAsync()
        {
            Container.ChangesHandler<JObject> capturedHandler = null;

            this.innerContainerMock
                .Setup(c => c.GetChangeFeedProcessorBuilder(
                    "processor",
                    It.IsAny<Container.ChangesHandler<JObject>>()))
                .Callback<string, Container.ChangesHandler<JObject>>((_, handler) => capturedHandler = handler)
                .Returns((ChangeFeedProcessorBuilder)null);

            Mock<Container.ChangesHandler<DecryptableItem>> handlerMock = new Mock<Container.ChangesHandler<DecryptableItem>>();
            handlerMock
                .Setup(h => h(It.IsAny<IReadOnlyCollection<DecryptableItem>>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            ChangeFeedProcessorBuilder builder = this.encryptionContainer.GetChangeFeedProcessorBuilder(
                "processor",
                handlerMock.Object);

            Assert.IsNull(builder);
            Assert.IsNotNull(capturedHandler);

            IReadOnlyCollection<JObject> documents = new List<JObject>
            {
                JObject.Parse("{\"id\":\"doc1\"}")
            };

            await capturedHandler(documents, CancellationToken.None);

            handlerMock.Verify(
                h => h(
                    It.Is<IReadOnlyCollection<DecryptableItem>>(items => items.Count == 1 && items.All(item => item is DecryptableItem)),
                    It.Is<CancellationToken>(ct => ct == CancellationToken.None)),
                Times.Once);
        }

        [TestMethod]
        public async Task GetChangeFeedProcessorBuilderWithManualCheckpoint_WrapsDelegateAsync()
        {
            Container.ChangeFeedHandlerWithManualCheckpoint<JObject> capturedHandler = null;

            this.innerContainerMock
                .Setup(c => c.GetChangeFeedProcessorBuilderWithManualCheckpoint(
                    "processor",
                    It.IsAny<Container.ChangeFeedHandlerWithManualCheckpoint<JObject>>()))
                .Callback<string, Container.ChangeFeedHandlerWithManualCheckpoint<JObject>>((_, handler) => capturedHandler = handler)
                .Returns((ChangeFeedProcessorBuilder)null);

            Mock<Container.ChangeFeedHandlerWithManualCheckpoint<DecryptableItem>> handlerMock = new Mock<Container.ChangeFeedHandlerWithManualCheckpoint<DecryptableItem>>();
            handlerMock
                .Setup(h => h(
                    It.IsAny<ChangeFeedProcessorContext>(),
                    It.IsAny<IReadOnlyCollection<DecryptableItem>>(),
                    It.IsAny<Func<Task>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            ChangeFeedProcessorBuilder builder = this.encryptionContainer.GetChangeFeedProcessorBuilderWithManualCheckpoint(
                "processor",
                handlerMock.Object);

            Assert.IsNull(builder);
            Assert.IsNotNull(capturedHandler);

            Mock<ChangeFeedProcessorContext> contextMock = new Mock<ChangeFeedProcessorContext>();
            IReadOnlyCollection<JObject> documents = new List<JObject>
            {
                JObject.Parse("{\"id\":\"doc1\"}")
            };
            Func<Task> checkpoint = () => Task.CompletedTask;

            await capturedHandler(
                contextMock.Object,
                documents,
                checkpoint,
                CancellationToken.None);

            handlerMock.Verify(
                h => h(
                    contextMock.Object,
                    It.Is<IReadOnlyCollection<DecryptableItem>>(items => items.Count == 1 && items.All(item => item is DecryptableItem)),
                    It.Is<Func<Task>>(f => ReferenceEquals(f, checkpoint)),
                    It.Is<CancellationToken>(ct => ct == CancellationToken.None)),
                Times.Once);
        }

        [DataTestMethod]
        [DynamicData(nameof(GetSupportedJsonProcessorsData), DynamicDataSourceType.Method)]
        public async Task GetItemQueryIterator_ForNonDecryptableType_UsesResponseFactoryAsync(string jsonProcessor)
        {
            QueryDefinition queryDefinition = new QueryDefinition("SELECT * FROM c");
            QueryRequestOptions requestOptions = CreateRequestOptionsWithOverride(jsonProcessor);

            ResponseMessage expectedResponse = new ResponseMessage(HttpStatusCode.NotFound);
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedResponse);

            this.innerContainerMock
                .Setup(c => c.GetItemQueryStreamIterator(queryDefinition, "token", requestOptions))
                .Returns(this.feedIteratorMock.Object);

            Mock<FeedResponse<JObject>> feedResponseMock = new Mock<FeedResponse<JObject>>();
            this.responseFactoryMock
                .Setup(f => f.CreateItemFeedResponse<JObject>(expectedResponse))
                .Returns(feedResponseMock.Object);

            FeedIterator<JObject> typedIterator = this.encryptionContainer.GetItemQueryIterator<JObject>(
                queryDefinition,
                "token",
                requestOptions);

            FeedResponse<JObject> actualResponse = await typedIterator.ReadNextAsync();

            Assert.AreSame(feedResponseMock.Object, actualResponse);

            this.responseFactoryMock.Verify(
                f => f.CreateItemFeedResponse<JObject>(expectedResponse),
                Times.Once);
            this.feedIteratorMock.Verify(
                f => f.ReadNextAsync(It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [TestMethod]
        public void GetChangeFeedProcessorBuilder_PropagatesInnerException()
        {
            InvalidOperationException expected = new InvalidOperationException("boom");
            this.innerContainerMock
                .Setup(c => c.GetChangeFeedProcessorBuilder(
                    "processor",
                    It.IsAny<Container.ChangesHandler<JObject>>()))
                .Throws(expected);

            InvalidOperationException actual = Assert.ThrowsException<InvalidOperationException>(() =>
                this.encryptionContainer.GetChangeFeedProcessorBuilder(
                    "processor",
                    (IReadOnlyCollection<DecryptableItem> _, CancellationToken __) => Task.CompletedTask));

            Assert.AreSame(expected, actual);
        }

        [TestMethod]
        public async Task ReadManyItemsStreamAsync_UsesDefaultJsonProcessorWhenOptionsMissing()
        {
            IReadOnlyList<(string id, PartitionKey partitionKey)> items = new List<(string, PartitionKey)>
            {
                ("doc1", new PartitionKey("pk1"))
            };

            string payload = "{\"Documents\":[{\"id\":\"doc1\",\"pk\":\"pk1\"}]}";
            ResponseMessage innerResponse = new ResponseMessage(HttpStatusCode.OK)
            {
                Content = new MemoryStream(Encoding.UTF8.GetBytes(payload))
            };

            this.innerContainerMock
                .Setup(c => c.ReadManyItemsStreamAsync(items, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(innerResponse);

            ResponseMessage decryptedResponse = await this.encryptionContainer.ReadManyItemsStreamAsync(
                items,
                readManyRequestOptions: null,
                cancellationToken: default);

            Assert.IsInstanceOfType(decryptedResponse, typeof(DecryptedResponseMessage));

            using Stream content = decryptedResponse.Content;
            JObject result = EncryptionProcessor.BaseSerializer.FromStream<JObject>(content);
            Assert.AreEqual("doc1", result[Constants.DocumentsResourcePropertyName]?[0]?["id"]?.Value<string>());
            Assert.AreEqual("pk1", result[Constants.DocumentsResourcePropertyName]?[0]?["pk"]?.Value<string>());

            this.innerContainerMock.Verify(
                c => c.ReadManyItemsStreamAsync(items, null, It.IsAny<CancellationToken>()),
                Times.Once);
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public void UseStreamingJsonProcessingByDefault_SetsDefaultJsonProcessor()
        {
            Assert.AreEqual(JsonProcessor.Newtonsoft, this.encryptionContainer.DefaultJsonProcessor);

            this.encryptionContainer.UseStreamingJsonProcessingByDefault();

            Assert.AreEqual(JsonProcessor.Stream, this.encryptionContainer.DefaultJsonProcessor);
        }

        [TestMethod]
        public async Task GetItemQueryIterator_WithNullRequestOptions_UsesDefaultJsonProcessor()
        {
            this.encryptionContainer.UseStreamingJsonProcessingByDefault();

            this.feedIteratorMock.SetupGet(f => f.HasMoreResults).Returns(true);
            ResponseMessage responseMessage = CreateOkResponse(CreateFeedPayload());
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(responseMessage);
            this.innerContainerMock
                .Setup(c => c.GetItemQueryStreamIterator(It.IsAny<QueryDefinition>(), It.IsAny<string>(), (QueryRequestOptions)null))
                .Returns(this.feedIteratorMock.Object);

            FeedIterator<DecryptableItem> typedIterator = this.encryptionContainer.GetItemQueryIterator<DecryptableItem>(
                new QueryDefinition("SELECT * FROM c"),
                continuationToken: null,
                requestOptions: null);

            FeedResponse<DecryptableItem> feedResponse = await typedIterator.ReadNextAsync();
            DecryptableItem decryptableItem = feedResponse.Resource.Single();

            Assert.IsInstanceOfType(decryptableItem, typeof(StreamDecryptableItem),
                "With UseStreamingJsonProcessingByDefault and null requestOptions, iterator should use Stream processor.");
        }

        [TestMethod]
        public async Task GetChangeFeedIterator_WithNullRequestOptions_UsesDefaultJsonProcessor()
        {
            this.encryptionContainer.UseStreamingJsonProcessingByDefault();

            ChangeFeedStartFrom startFrom = ChangeFeedStartFrom.Beginning();
            ChangeFeedMode mode = ChangeFeedMode.Incremental;

            this.feedIteratorMock.SetupGet(f => f.HasMoreResults).Returns(true);
            ResponseMessage responseMessage = CreateOkResponse(CreateFeedPayload());
            this.feedIteratorMock
                .Setup(f => f.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(responseMessage);
            this.innerContainerMock
                .Setup(c => c.GetChangeFeedStreamIterator(startFrom, mode, (ChangeFeedRequestOptions)null))
                .Returns(this.feedIteratorMock.Object);

            FeedIterator<DecryptableItem> typedIterator = this.encryptionContainer.GetChangeFeedIterator<DecryptableItem>(
                startFrom,
                mode,
                changeFeedRequestOptions: null);

            FeedResponse<DecryptableItem> feedResponse = await typedIterator.ReadNextAsync();
            DecryptableItem decryptableItem = feedResponse.Resource.Single();

            Assert.IsInstanceOfType(decryptableItem, typeof(StreamDecryptableItem),
                "With UseStreamingJsonProcessingByDefault and null requestOptions, change feed iterator should use Stream processor.");
        }
#endif

        private static EncryptableItemStream CreateEncryptableStreamItem() =>
            new (new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"pk\":\"pk1\"}")));

        private Task<ItemResponse<EncryptableItemStream>> WriteEncryptableItemAsync(
            string operation,
            EncryptableItemStream item,
            ResponseMessage response,
            bool enableContentResponseOnWrite = false)
        {
            PartitionKey partitionKey = new ("pk1");
            EncryptionItemRequestOptions options = new ()
            {
                EnableContentResponseOnWrite = enableContentResponseOnWrite,
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = "key",
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = Array.Empty<string>(),
                },
            };

            switch (operation)
            {
                case "Create":
                    this.innerContainerMock
                        .Setup(c => c.CreateItemStreamAsync(It.IsAny<Stream>(), partitionKey, options, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(response);
                    return this.encryptionContainer.CreateItemAsync(item, partitionKey, options);
                case "Replace":
                    this.innerContainerMock
                        .Setup(c => c.ReplaceItemStreamAsync(It.IsAny<Stream>(), "doc1", partitionKey, options, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(response);
                    return this.encryptionContainer.ReplaceItemAsync(item, "doc1", partitionKey, options);
                case "Upsert":
                    this.innerContainerMock
                        .Setup(c => c.UpsertItemStreamAsync(It.IsAny<Stream>(), partitionKey, options, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(response);
                    return this.encryptionContainer.UpsertItemAsync(item, partitionKey, options);
                default:
                    throw new AssertFailedException($"Unknown operation: {operation}");
            }
        }

        private static EncryptionContainer CreateEncryptionContainer(
            out Mock<Container> innerContainerMock,
            out Mock<Encryptor> encryptorMock,
            out Mock<CosmosResponseFactory> responseFactoryMock,
            out Mock<CosmosSerializer> serializerMock)
        {
            innerContainerMock = new Mock<Container>();
            encryptorMock = new Mock<Encryptor>();
            responseFactoryMock = new Mock<CosmosResponseFactory>();
            serializerMock = new Mock<CosmosSerializer>();

            return CreateEncryptionContainer(innerContainerMock, encryptorMock, responseFactoryMock, serializerMock);
        }

        private static EncryptionContainer CreateEncryptionContainer(
            Mock<Container> innerContainerMock,
            Mock<Encryptor> encryptorMock,
            Mock<CosmosResponseFactory> responseFactoryMock,
            Mock<CosmosSerializer> serializerMock)
        {
            CosmosClientOptions clientOptions = new CosmosClientOptions
            {
                Serializer = serializerMock.Object
            };

            Mock<CosmosClient> clientMock = new Mock<CosmosClient>();
            clientMock.SetupGet(c => c.ResponseFactory).Returns(responseFactoryMock.Object);
            clientMock.SetupGet(c => c.ClientOptions).Returns(clientOptions);

            Mock<Database> databaseMock = new Mock<Database>();
            databaseMock.SetupGet(d => d.Client).Returns(clientMock.Object);
            databaseMock.SetupGet(d => d.Id).Returns("test-database");

            innerContainerMock.SetupGet(c => c.Database).Returns(databaseMock.Object);
            innerContainerMock.SetupGet(c => c.Id).Returns("test-container");

            return new EncryptionContainer(innerContainerMock.Object, encryptorMock.Object);
        }

        private static ResponseMessage CreateOkResponse(string payload)
        {
            ResponseMessage response = new ResponseMessage(HttpStatusCode.OK)
            {
                Content = new MemoryStream(Encoding.UTF8.GetBytes(payload))
            };

            return response;
        }

        private static QueryRequestOptions CreateRequestOptionsWithOverride(string jsonProcessor)
        {
            return new QueryRequestOptions
            {
                Properties = CreateJsonProcessorPropertyBag(jsonProcessor)
            };
        }

        private static Dictionary<string, object> CreateJsonProcessorPropertyBag(string jsonProcessor)
        {
            return new Dictionary<string, object>
            {
                { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, jsonProcessor }
            };
        }

        public static IEnumerable<object[]> GetSupportedJsonProcessorsData()
        {
#if NET8_0_OR_GREATER
            yield return new object[] { StreamProcessorName };
#endif
            yield return new object[] { NewtonsoftProcessorName };
        }

        private static string CreateFeedPayload()
        {
            return "{\"Documents\":[{\"id\":\"doc1\"}]}";
        }
    }
}