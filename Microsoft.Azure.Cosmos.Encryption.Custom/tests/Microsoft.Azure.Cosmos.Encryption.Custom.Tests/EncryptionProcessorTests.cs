//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Azure.Cosmos.Encryption.Custom.Tests;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json.Linq;
    using TestDoc = TestCommon.TestDoc;
#if NET8_0_OR_GREATER
    using Microsoft.Azure.Cosmos;
#endif

    [TestClass]
    public class EncryptionProcessorTests
    {
        private static TestEncryptorFactory.MdeConcreteEncryptor mockEncryptor;
        private const string DekId = "dekId";

        [ClassInitialize]
        public static void ClassInitialize(TestContext ctx)
        {
            _ = ctx;
            mockEncryptor = TestEncryptorFactory.CreateMde(DekId);
        }

#if NET8_0_OR_GREATER
        private static EncryptionOptions CreateMdeOptions()
        {
            return new()
            {
                DataEncryptionKeyId = DekId,
#pragma warning disable CS0618
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
#pragma warning restore CS0618
                PathsToEncrypt = TestDoc.PathsToEncrypt,
            };
        }

        [TestMethod]
        public async Task EncryptDecrypt_StreamProcessor_WithProvidedOutput()
        {
            TestDoc doc = TestDoc.Create();
            EncryptionOptions opts = CreateMdeOptions();
            
            // Capture activities to validate scopes are created
            List<Activity> capturedActivities = new List<Activity>();
            using ActivityListener listener = new ActivityListener
            {
                ShouldListenTo = (activitySource) => activitySource.Name == "Microsoft.Azure.Cosmos.Encryption.Custom",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => { lock (capturedActivities) { capturedActivities.Add(activity); } }
            };
            ActivitySource.AddActivityListener(listener);
            
            CosmosDiagnosticsContext diagEncrypt = CosmosDiagnosticsContext.Create(null);
            MemoryStream encrypted = new();
            await EncryptionProcessor.EncryptAsync(doc.ToStream(), encrypted, mockEncryptor.Object, opts, JsonProcessor.Stream, diagEncrypt, CancellationToken.None);
            encrypted.Position = 0;

            CosmosDiagnosticsContext diagDecrypt = CosmosDiagnosticsContext.Create(null);
            MemoryStream decryptedOut = new();
            ItemRequestOptions requestOptions = new() { Properties = new Dictionary<string, object> { { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, JsonProcessor.Stream } } };
            DecryptionContext ctx = await EncryptionProcessor.DecryptAsync(encrypted, decryptedOut, mockEncryptor.Object, diagDecrypt, requestOptions, CancellationToken.None);

            decryptedOut.Position = 0;
            JObject decryptedObj = EncryptionProcessor.BaseSerializer.FromStream<JObject>(decryptedOut);
            Assert.AreEqual(doc.SensitiveStr, decryptedObj.Property(nameof(TestDoc.SensitiveStr)).Value.Value<string>());
            Assert.IsNull(decryptedObj.Property(Constants.EncryptedInfo));
            Assert.IsNotNull(ctx);
            Assert.IsTrue(ctx.DecryptionInfoList.First().PathsDecrypted.All(p => TestDoc.PathsToEncrypt.Contains(p)));
            
            // Validate diagnostic scopes were created
            string expectedEncryptScope = CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Stream;
            string expectedDecryptScope = CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Stream;
            lock (capturedActivities)
            {
                Assert.IsTrue(capturedActivities.Any(a => a.DisplayName == expectedEncryptScope),
                    $"Expected encrypt scope '{expectedEncryptScope}' not found. Activities: {string.Join(", ", capturedActivities.Select(a => a.DisplayName))}");
                Assert.IsTrue(capturedActivities.Any(a => a.DisplayName == expectedDecryptScope),
                    $"Expected decrypt scope '{expectedDecryptScope}' not found. Activities: {string.Join(", ", capturedActivities.Select(a => a.DisplayName))}");
            }
        }

        [TestMethod]
        public async Task Encrypt_NewtonsoftProcessor_Works()
        {
            TestDoc doc = TestDoc.Create();
            EncryptionOptions opts = CreateMdeOptions();
        
            // Capture activities to validate scopes are created
            List<Activity> capturedActivities = new List<Activity>();
            using ActivityListener listener = new ActivityListener
            {
                ShouldListenTo = (activitySource) => activitySource.Name == "Microsoft.Azure.Cosmos.Encryption.Custom",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => { lock (capturedActivities) { capturedActivities.Add(activity); } }
            };
            ActivitySource.AddActivityListener(listener);
        
            CosmosDiagnosticsContext diagEncrypt = CosmosDiagnosticsContext.Create(null);
            EncryptionItemRequestOptions encryptRequest = RequestOptionsOverrideHelper.Create(opts, JsonProcessor.Newtonsoft);
            Stream encrypted = await EncryptionProcessor.EncryptAsync(doc.ToStream(), mockEncryptor.Object, encryptRequest, diagEncrypt, CancellationToken.None);

            Assert.IsNotNull(encrypted);
            encrypted.Dispose();
        
            // Validate Newtonsoft encrypt scope was created
            string expectedEncryptScope = CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Newtonsoft;
            lock (capturedActivities)
            {
                Assert.IsTrue(capturedActivities.Any(a => a.DisplayName == expectedEncryptScope),
                    $"Expected Newtonsoft encrypt scope '{expectedEncryptScope}' not found. Activities: {string.Join(", ", capturedActivities.Select(a => a.DisplayName))}");
            }
        }

        [TestMethod]
        public async Task Decrypt_StreamSelection_FallbackWhenUnencrypted()
        {
            string json = "{\"id\":\"id1\",\"pk\":\"pk1\",\"NonSensitive\":\"v\"}"; // no _ei
            MemoryStream input = new(System.Text.Encoding.UTF8.GetBytes(json));
            CosmosDiagnosticsContext ctxDiag = CosmosDiagnosticsContext.Create(null);
            ItemRequestOptions opts = new() { Properties = new Dictionary<string, object> { { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, JsonProcessor.Stream } } };
            (Stream result, DecryptionContext ctxDec) = await EncryptionProcessor.DecryptAsync(input, mockEncryptor.Object, ctxDiag, opts, CancellationToken.None);
            Assert.IsNull(ctxDec);
            Assert.AreEqual(0, result.Position);
        }

        [DataTestMethod]
        [DataRow(nameof(JsonProcessor.Stream), "writable", false)]
        [DataRow(nameof(JsonProcessor.Stream), "read-only", false)]
        [DataRow(nameof(JsonProcessor.Stream), "forward-only", false)]
        [DataRow(nameof(JsonProcessor.Stream), "forward-only", true)]
        [DataRow(nameof(JsonProcessor.Newtonsoft), "writable", false)]
        public async Task ReadNextAsync_ReportsProcessorUsedForEncryptedQueryPage(string processorName, string streamKind, bool mixedAlgorithms)
        {
            JsonProcessor processor = Enum.Parse<JsonProcessor>(processorName);
            TestDoc expected = TestDoc.Create();
            expected.NonSensitive = "\"quoted\"\\path";
            byte[] encryptedItem = await EncryptTestDocAsync(expected, CreateMdeOptions(), JsonProcessor.Stream);
            string itemJson = System.Text.Encoding.UTF8.GetString(encryptedItem);
            TestDoc legacy = null;
            if (mixedAlgorithms)
            {
                legacy = TestDoc.Create();
                EncryptionOptions legacyOptions = CreateMdeOptions();
#pragma warning disable CS0618
                legacyOptions.EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized;
#pragma warning restore CS0618
                byte[] legacyBytes = await EncryptTestDocAsync(legacy, legacyOptions, JsonProcessor.Newtonsoft);
                itemJson += "," + System.Text.Encoding.UTF8.GetString(legacyBytes);
            }

            int count = mixedAlgorithms ? 2 : 1;
            byte[] pageBytes = System.Text.Encoding.UTF8.GetBytes($"{{\"Documents\":[{itemJson}],\"_count\":{count}}}");
            using Stream feed = streamKind == "forward-only"
                ? new ForwardOnlyStream(pageBytes)
                : new MemoryStream(pageBytes, writable: streamKind == "writable");
            using ResponseMessage response = new(System.Net.HttpStatusCode.OK) { Content = feed };
            response.Headers.Add("x-ms-continuation", "next-page");
            Mock<Container> container = CreateContainerMock();
            QueryDefinition query = new("SELECT * FROM c WHERE c.id = @id");
            QueryRequestOptions options = new()
            {
                Properties = new Dictionary<string, object> { [JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey] = processorName },
            };
            Mock<FeedIterator> source = new();
            source.Setup(iterator => iterator.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(response);
            container.Setup(c => c.GetItemQueryStreamIterator(query, null, options)).Returns(source.Object);
            using FeedIterator iterator = container.Object.WithEncryptor(mockEncryptor.Object).GetItemQueryStreamIterator(query, requestOptions: options);

            using Activity operation = new Activity("TestFeedDecryption").SetIdFormat(ActivityIdFormat.W3C).Start();
            List<string> attempts = new();
            using ActivityListener listener = TrackProcessorScopes(operation, attempts);

            using ResponseMessage decrypted = await iterator.ReadNextAsync();
            Assert.AreEqual("next-page", decrypted.ContinuationToken);
            Stream output = decrypted.Content;
            Assert.AreEqual(0L, output.Position);
            byte[] plaintext = await ReadBytesAsync(output);
            Assert.AreEqual(streamKind == "writable" && processor == JsonProcessor.Stream, ReferenceEquals(feed, output));
            decrypted.Dispose();
            Assert.IsFalse(feed.CanRead, "Disposing the response also owns the original body.");
            Assert.IsFalse(output.CanRead, "Disposing the response releases the returned body.");
            JObject page = JObject.Parse(System.Text.Encoding.UTF8.GetString(plaintext));
            Assert.AreEqual(count, (int)page["_count"]);
            Assert.AreEqual(expected.SensitiveStr, (string)page["Documents"]?[0]?[nameof(TestDoc.SensitiveStr)]);
            Assert.AreEqual(expected.NonSensitive, (string)page["Documents"]?[0]?[nameof(TestDoc.NonSensitive)]);
            if (legacy != null)
            {
                Assert.AreEqual(legacy.SensitiveStr, (string)page["Documents"]?[1]?[nameof(TestDoc.SensitiveStr)]);
                CollectionAssert.AreEqual(
                    new[] { "EncryptionProcessor.Decrypt.LegacyAead", CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + processor }, attempts);
            }
            else
            {
                CollectionAssert.AreEqual(new[] { CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + processor }, attempts);
            }
        }

        [TestMethod]
        public async Task ReadNextAsync_TypedReadOnlyQueryUsesStream()
        {
            TestDoc expected = TestDoc.Create();
            byte[] encryptedItem = await EncryptTestDocAsync(expected, CreateMdeOptions(), JsonProcessor.Newtonsoft);
            string itemJson = System.Text.Encoding.UTF8.GetString(encryptedItem);
            using Stream body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"{{\"Documents\":[{itemJson}],\"_count\":1}}"), writable: false);
            Mock<CosmosResponseFactory> factory = new();
            factory.Setup(f => f.CreateItemFeedResponse<JObject>(It.IsAny<ResponseMessage>()))
                .Returns((ResponseMessage response) =>
                {
                    using (response)
                    {
                        JObject envelope = EncryptionProcessor.BaseSerializer.FromStream<JObject>(response.Content);
                        Mock<FeedResponse<JObject>> page = new();
                        page.SetupGet(p => p.Resource).Returns(envelope["Documents"].ToObject<JObject[]>());
                        return page.Object;
                    }
                });
            Mock<Container> inner = CreateContainerMock(factory.Object);
            Mock<FeedIterator> source = new();
            source.Setup(iterator => iterator.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResponseMessage(System.Net.HttpStatusCode.OK) { Content = body });
            inner.Setup(c => c.GetItemQueryStreamIterator("SELECT * FROM c", null, null)).Returns(source.Object);
            Container container = inner.Object.WithEncryptor(mockEncryptor.Object).UseStreamingJsonProcessingByDefault();
            using FeedIterator<JObject> iterator = container.GetItemQueryIterator<JObject>("SELECT * FROM c");
            using Activity operation = new Activity("TestTypedQuery").SetIdFormat(ActivityIdFormat.W3C).Start();
            List<string> attempts = new();
            using ActivityListener listener = TrackProcessorScopes(operation, attempts);

            FeedResponse<JObject> result = await iterator.ReadNextAsync();

            Assert.AreEqual(expected, result.Resource.Single().ToObject<TestDoc>());
            CollectionAssert.AreEqual(new[] { CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Stream }, attempts);
        }

        [TestMethod]
        public async Task DeserializeAndDecryptResponse_DrainsBufferedItemsBeforeReadingAgain()
        {
            TestDoc expected = TestDoc.Create();
            byte[] encrypted = await EncryptTestDocAsync(expected, CreateMdeOptions(), JsonProcessor.Stream);
            string itemJson = System.Text.Encoding.UTF8.GetString(encrypted);
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes($"{{\"Documents\":[{itemJson},{itemJson},{itemJson}]}}");
            using ReadCountingStream input = new (bytes);

            using Stream output = await EncryptionProcessor.DeserializeAndDecryptResponseAsync(
                input, mockEncryptor.Object, JsonProcessor.Stream, CancellationToken.None);

            JObject page = EncryptionProcessor.BaseSerializer.FromStream<JObject>(output);
            CollectionAssert.AreEqual(
                new[] { expected.SensitiveStr, expected.SensitiveStr, expected.SensitiveStr },
                page["Documents"].Select(doc => (string)doc[nameof(TestDoc.SensitiveStr)]).ToArray());
            Assert.AreEqual(2, input.ReadCount, "The page fits in a single read; the second read detects EOF.");
        }

        [DataTestMethod]
        [DataRow(null, true, false, "Stream")]
        [DataRow("Newtonsoft", false, false, "Newtonsoft")]
        [DataRow(null, true, true, "Stream")]
        public async Task ReadItem_UsesContainerDefaultUnlessExplicitlyOverridden(string processor, bool forwardOnly, bool lazy, string expectedProcessor)
        {
            TestDoc expected = TestDoc.Create();
            byte[] encrypted = await EncryptTestDocAsync(expected, CreateMdeOptions(), JsonProcessor.Newtonsoft);
            using Stream body = forwardOnly ? new ForwardOnlyStream(encrypted) : new MemoryStream(encrypted, writable: false);
            Mock<Container> inner = CreateContainerMock();
            inner.Setup(c => c.ReadItemStreamAsync("id", new PartitionKey("pk"), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResponseMessage(System.Net.HttpStatusCode.OK) { Content = body });
            Container container = inner.Object.WithEncryptor(mockEncryptor.Object).UseStreamingJsonProcessingByDefault();
            ItemRequestOptions options = processor == null ? null : new ItemRequestOptions
            {
                Properties = new Dictionary<string, object> { [JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey] = processor },
            };

            using Activity operation = new Activity("TestReadItem").SetIdFormat(ActivityIdFormat.W3C).Start();
            List<string> attempts = new();
            using ActivityListener listener = TrackProcessorScopes(operation, attempts);
            TestDoc actual;
            if (lazy)
            {
                ItemResponse<DecryptableItem> response = await container.ReadItemAsync<DecryptableItem>("id", new PartitionKey("pk"), options);
                CollectionAssert.AreEqual(Array.Empty<string>(), attempts);
                await using DecryptableItem item = response.Resource;
                (actual, _) = await item.GetItemAsync<TestDoc>();
            }
            else
            {
                using ResponseMessage response = await container.ReadItemStreamAsync("id", new PartitionKey("pk"), options);
                actual = TestCommon.FromStream<TestDoc>(response.Content);
            }

            Assert.AreEqual(expected, actual);
            Assert.IsFalse(body.CanRead);
            CollectionAssert.AreEqual(new[] { CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + expectedProcessor }, attempts);
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task CreateItem_PreservesExplicitOnlyWriteSelectionAndUsesItForTheEcho(bool optIn, bool lazy)
        {
            TestDoc expected = TestDoc.Create();
            PartitionKey partitionKey = new ("pk");
            ItemRequestOptions options = optIn
                ? RequestOptionsOverrideHelper.Create(CreateMdeOptions(), JsonProcessor.Stream)
                : new EncryptionItemRequestOptions { EncryptionOptions = CreateMdeOptions() };
            Mock<Container> inner = CreateContainerMock();
            inner.Setup(c => c.CreateItemStreamAsync(It.IsAny<Stream>(), partitionKey, options, It.IsAny<CancellationToken>()))
                .Returns(async (Stream body, PartitionKey _, ItemRequestOptions _, CancellationToken _) =>
                {
                    using (body)
                    {
                        byte[] bytes = await ReadBytesAsync(body);
                        return new ResponseMessage(System.Net.HttpStatusCode.Created)
                        {
                            Content = optIn ? new ForwardOnlyStream(bytes) : new MemoryStream(bytes, writable: false),
                        };
                    }
                });
            Container container = inner.Object.WithEncryptor(mockEncryptor.Object).UseStreamingJsonProcessingByDefault();
            using Activity operation = new Activity("TestWriteEcho").SetIdFormat(ActivityIdFormat.W3C).Start();
            List<string> attempts = new();
            using ActivityListener listener = TrackProcessorScopes(operation, attempts);
            TestDoc actual;
            if (lazy)
            {
                ItemResponse<EncryptableItem<TestDoc>> response = await container.CreateItemAsync(new EncryptableItem<TestDoc>(expected), partitionKey, options);
                CollectionAssert.AreEqual(new[] { CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Stream }, attempts);
                await using DecryptableItem item = response.Resource.DecryptableItem;
                (actual, _) = await item.GetItemAsync<TestDoc>();
            }
            else
            {
                using Stream payload = expected.ToStream();
                using ResponseMessage response = await container.CreateItemStreamAsync(payload, partitionKey, options);
                actual = TestCommon.FromStream<TestDoc>(response.Content);
            }

            Assert.AreEqual(expected, actual);
            JsonProcessor processor = optIn ? JsonProcessor.Stream : JsonProcessor.Newtonsoft;
            CollectionAssert.AreEqual(
                new[] { CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + processor, CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + processor },
                attempts);
        }

        [TestMethod]
        public async Task ReadNextAsync_UnsupportedFormatDoesNotRetryWithNewtonsoft()
        {
            byte[] encrypted = await EncryptTestDocAsync(TestDoc.Create(), CreateMdeOptions(), JsonProcessor.Stream);
            JObject item = JObject.Parse(System.Text.Encoding.UTF8.GetString(encrypted));
            item["_ei"]["_ef"] = int.MaxValue;
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes($"{{\"Documents\":[{item}]}}");
            using MemoryStream content = new (bytes, writable: false);
            Mock<FeedIterator> source = new();
            source.Setup(iterator => iterator.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
            using EncryptionFeedIterator iterator = new (source.Object, mockEncryptor.Object, JsonProcessor.Stream);
            using Activity operation = new Activity("TestUnsupportedFormat").SetIdFormat(ActivityIdFormat.W3C).Start();
            List<string> attempts = new();
            using ActivityListener listener = TrackProcessorScopes(operation, attempts);

            NotSupportedException error = await Assert.ThrowsExceptionAsync<NotSupportedException>(() => iterator.ReadNextAsync());

            StringAssert.Contains(error.Message, "Unknown encryption format version");
            CollectionAssert.AreEqual(new[] { CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Stream }, attempts);
            Assert.IsFalse(content.CanRead, "A failed response still releases its body.");
        }

        private static Mock<Container> CreateContainerMock(CosmosResponseFactory responseFactory = null)
        {
            Mock<Container> container = new();
            Mock<Database> database = new();
            Mock<CosmosClient> client = new();
            Mock<CosmosSerializer> serializer = new();
            serializer.Setup(s => s.FromStream<TestDoc>(It.IsAny<Stream>())).Returns((Stream content) => TestCommon.FromStream<TestDoc>(content));
            serializer.Setup(s => s.ToStream(It.IsAny<TestDoc>())).Returns((TestDoc doc) => doc.ToStream());
            client.SetupGet(c => c.ClientOptions).Returns(new CosmosClientOptions { Serializer = serializer.Object });
            client.SetupGet(c => c.ResponseFactory).Returns(responseFactory);
            database.SetupGet(d => d.Client).Returns(client.Object);
            container.SetupGet(c => c.Database).Returns(database.Object);
            return container;
        }

        private static async Task<byte[]> EncryptTestDocAsync(TestDoc doc, EncryptionOptions options, JsonProcessor processor)
        {
            using Stream input = doc.ToStream();
            using Stream encrypted = await EncryptionProcessor.EncryptAsync(
                input, mockEncryptor.Object, RequestOptionsOverrideHelper.Create(options, processor), CosmosDiagnosticsContext.Create(null), CancellationToken.None);
            encrypted.Position = 0;
            return await ReadBytesAsync(encrypted);
        }

        private static async Task<byte[]> ReadBytesAsync(Stream content)
        {
            using MemoryStream bytes = new();
            await content.CopyToAsync(bytes);
            return bytes.ToArray();
        }

        private static ActivityListener TrackProcessorScopes(Activity operation, List<string> attempts)
        {
            ActivityListener listener = new()
            {
                ShouldListenTo = source => source.Name == "Microsoft.Azure.Cosmos.Encryption.Custom",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == operation.TraceId &&
                        (activity.DisplayName.StartsWith(CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix, StringComparison.Ordinal) ||
                         activity.DisplayName.StartsWith(CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix, StringComparison.Ordinal) ||
                         activity.DisplayName == "EncryptionProcessor.Decrypt.LegacyAead"))
                    {
                        attempts.Add(activity.DisplayName);
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }

        private sealed class ForwardOnlyStream : MemoryStream
        {
            public ForwardOnlyStream(byte[] content)
                : base(content, writable: false)
            {
            }

            public override bool CanSeek => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => base.ReadAsync(buffer.Slice(0, Math.Min(7, buffer.Length)), cancellationToken);
        }

        private sealed class ReadCountingStream : MemoryStream
        {
            public ReadCountingStream(byte[] content)
                : base(content, writable: false)
            {
            }

            public int ReadCount { get; private set; }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                this.ReadCount++;
                return base.ReadAsync(buffer, cancellationToken);
            }
        }
#endif

#if NET8_0_OR_GREATER
        [TestMethod]
        public async Task Decrypt_StreamSelection_LegacyAlgorithm_FallsBackToNewtonsoft()
        {
            TestDoc doc = TestDoc.Create();
            EncryptionOptions legacy = new()
            {
                DataEncryptionKeyId = DekId,
#pragma warning disable CS0618
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
#pragma warning restore CS0618
                PathsToEncrypt = TestDoc.PathsToEncrypt,
            };
            EncryptionItemRequestOptions legacyRequestOptions = RequestOptionsOverrideHelper.Create(legacy, JsonProcessor.Newtonsoft);
            Stream legacyEncrypted = await EncryptionProcessor.EncryptAsync(doc.ToStream(), mockEncryptor.Object, legacyRequestOptions, CosmosDiagnosticsContext.Create(null), CancellationToken.None);
            legacyEncrypted.Position = 0;

            ItemRequestOptions opts = new() { Properties = new Dictionary<string, object> { { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Stream" } } };
            CosmosDiagnosticsContext diag = CosmosDiagnosticsContext.Create(null);

            // Legacy algorithm should decrypt successfully by falling back to the legacy decryption path
            (Stream decrypted, DecryptionContext context) = await EncryptionProcessor.DecryptAsync(legacyEncrypted, mockEncryptor.Object, diag, opts, CancellationToken.None);

            Assert.IsNotNull(decrypted);
            Assert.IsNotNull(context);
            decrypted.Position = 0;
            TestDoc result = TestCommon.FromStream<TestDoc>(decrypted);
            Assert.AreEqual(doc, result);
        }

        [TestMethod]
        public async Task DecryptProvidedOutput_StreamSelection_LegacyAlgorithm_Throws()
        {
            TestDoc doc = TestDoc.Create();
            EncryptionOptions legacy = new()
            {
                DataEncryptionKeyId = DekId,
#pragma warning disable CS0618
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
#pragma warning restore CS0618
                PathsToEncrypt = TestDoc.PathsToEncrypt,
            };
            EncryptionItemRequestOptions legacyRequestOptions = RequestOptionsOverrideHelper.Create(legacy, JsonProcessor.Newtonsoft);
            Stream legacyEncrypted = await EncryptionProcessor.EncryptAsync(doc.ToStream(), mockEncryptor.Object, legacyRequestOptions, CosmosDiagnosticsContext.Create(null), CancellationToken.None);
            legacyEncrypted.Position = 0;

            ItemRequestOptions opts = new() { Properties = new Dictionary<string, object> { { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Stream" } } };
            CosmosDiagnosticsContext diag = CosmosDiagnosticsContext.Create(null);
            MemoryStream output = new();

            NotSupportedException exception = await Assert.ThrowsExceptionAsync<NotSupportedException>(async () =>
            {
                await EncryptionProcessor.DecryptAsync(legacyEncrypted, output, mockEncryptor.Object, diag, opts, CancellationToken.None);
            });

            Assert.IsTrue(exception.Message.Contains("not supported"), $"Unexpected exception message: {exception.Message}");
#pragma warning disable CS0618
            Assert.IsTrue(exception.Message.Contains(CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized), $"Exception should mention the unsupported algorithm");
#pragma warning restore CS0618
        }

        [TestMethod]
        public async Task Encrypt_LegacyAlgorithm_StreamProcessor_Throws()
        {
            TestDoc doc = TestDoc.Create();
            EncryptionItemRequestOptions ro = new() 
            { 
                EncryptionOptions = new()
                {
                    DataEncryptionKeyId = DekId,
#pragma warning disable CS0618
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
#pragma warning restore CS0618
                    PathsToEncrypt = TestDoc.PathsToEncrypt,
                },
                Properties = new Dictionary<string, object> { { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Stream" } } 
            };

            CosmosDiagnosticsContext diag = CosmosDiagnosticsContext.Create(null);

            try
            {
                await EncryptionProcessor.EncryptAsync(doc.ToStream(), mockEncryptor.Object, ro, diag, CancellationToken.None);
                Assert.Fail("Expected NotSupportedException for legacy algorithm with Stream processor override.");
            }
            catch (NotSupportedException ex)
            {
                Assert.IsTrue(ex.Message.IndexOf("not supported", StringComparison.OrdinalIgnoreCase) >= 0, $"Unexpected message: {ex.Message}");
            }
        }

        [TestMethod]
        public async Task ConvertResponseToDecryptableItemsAsync_Stream_WhenSplitterThrowsMidFeed_PreservesOriginalException()
        {
            // Regression: if the splitter throws after yielding one or more documents (here, a partial
            // feed: one complete document then a transport error), the StreamDecryptableItems held in the
            // method's local list must be drained and the original exception rethrown unchanged - rather
            // than abandoning the list (and its pooled buffers) or wrapping/swallowing the failure.
            byte[] partialFeed = System.Text.Encoding.UTF8.GetBytes("{\"_count\":2,\"Documents\":[{\"id\":\"doc1\",\"pk\":\"pk\"},");
            IOException sentinel = new ("simulated mid-feed transport error");

            using ThrowAfterPrefixStream stream = new (partialFeed, sentinel);

            Mock<CosmosSerializer> serializerMock = new ();

            IOException thrown = await Assert.ThrowsExceptionAsync<IOException>(async () =>
            {
                _ = await EncryptionProcessor.ConvertResponseToDecryptableItemsAsync(
                    stream,
                    mockEncryptor.Object,
                    serializerMock.Object,
                    JsonProcessor.Stream,
                    CancellationToken.None);
            });

            Assert.AreSame(sentinel, thrown, "Original exception identity must be preserved through the orphan-cleanup catch path.");
        }

        private sealed class ThrowAfterPrefixStream : Stream
        {
            private readonly byte[] prefix;
            private readonly Exception toThrow;
            private int position;

            public ThrowAfterPrefixStream(byte[] prefix, Exception toThrow)
            {
                this.prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
                this.toThrow = toThrow ?? throw new ArgumentNullException(nameof(toThrow));
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => this.position;
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (this.position >= this.prefix.Length)
                {
                    throw this.toThrow;
                }

                int available = this.prefix.Length - this.position;
                int toCopy = Math.Min(available, count);
                Buffer.BlockCopy(this.prefix, this.position, buffer, offset, toCopy);
                this.position += toCopy;
                return toCopy;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (this.position >= this.prefix.Length)
                {
                    return Task.FromException<int>(this.toThrow);
                }

                return Task.FromResult(this.Read(buffer, offset, count));
            }

#if NET8_0_OR_GREATER
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (this.position >= this.prefix.Length)
                {
                    return ValueTask.FromException<int>(this.toThrow);
                }

                int available = this.prefix.Length - this.position;
                int toCopy = Math.Min(available, buffer.Length);
                this.prefix.AsSpan(this.position, toCopy).CopyTo(buffer.Span);
                this.position += toCopy;
                return new ValueTask<int>(toCopy);
            }
#endif

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
#endif
    }
}
