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
        [DataRow("Create", false)]
        [DataRow("Create", true)]
        [DataRow("Replace", false)]
        [DataRow("Replace", true)]
        [DataRow("Upsert", false)]
        [DataRow("Upsert", true)]
        public async Task TransactionalBatch_AddDoesNotWaitForEncryptionAndLeavesInputOpen(string write, bool useStream)
        {
            Mock<TransactionalBatch> inner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            EncryptionTransactionalBatchItemRequestOptions options = CreateBatchEncryptionOptions();
#if NET8_0_OR_GREATER
            if (useStream)
            {
                options.Properties = new Dictionary<string, object>
                {
                    [JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey] = JsonProcessor.Stream,
                };
            }
#endif
            using Stream input = CreateBatchPayload();
            object item = new object();
            this.serializerMock.Setup(s => s.ToStream(item)).Returns(input);

            Stream encrypted = null;
            inner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), options))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => encrypted = stream)
                .Returns(inner.Object);
            inner.Setup(b => b.ReplaceItemStream("id", It.IsAny<Stream>(), options))
                .Callback<string, Stream, TransactionalBatchItemRequestOptions>((_, stream, _) => encrypted = stream)
                .Returns(inner.Object);
            inner.Setup(b => b.UpsertItemStream(It.IsAny<Stream>(), options))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => encrypted = stream)
                .Returns(inner.Object);
            inner.Setup(b => b.ExecuteAsync(CancellationToken.None)).Returns(() =>
            {
                Assert.IsNotNull(encrypted);
#if NET8_0_OR_GREATER
                if (useStream)
                {
                    Assert.IsInstanceOfType(encrypted, typeof(PooledMemoryStream));
                }
#endif
                using StreamReader reader = new (encrypted, Encoding.UTF8, true, 1024, leaveOpen: true);
                JObject document = JObject.Parse(reader.ReadToEnd());
                Assert.AreNotEqual("value", document.Value<string>("secret"));
                Assert.IsNotNull(document["_ei"]);
                return Task.FromResult(CreateEmptyBatchResponse());
            });

            TaskCompletionSource<bool> entered = new (TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<byte[]> ciphertext = new (TaskCreationOptions.RunContinuationsAsynchronously);
            this.SetupBatchEncryptor().Returns(() =>
            {
                entered.SetResult(true);
                return ciphertext.Task.WaitAsync(TimeSpan.FromSeconds(10));
            });

            try
            {
                // Run the add off-thread so a regression to a blocking add fails without hanging the test.
                Task<TransactionalBatch> add = Task.Run(() => (write, useStream) switch
                {
                    ("Create", false) => batch.CreateItem(item, options),
                    ("Create", true) => batch.CreateItemStream(input, options),
                    ("Replace", false) => batch.ReplaceItem("id", item, options),
                    ("Replace", true) => batch.ReplaceItemStream("id", input, options),
                    ("Upsert", false) => batch.UpsertItem(item, options),
                    ("Upsert", true) => batch.UpsertItemStream(input, options),
                    _ => throw new ArgumentOutOfRangeException(nameof(write)),
                });
                Assert.AreSame(batch, await add.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(entered.Task.IsCompleted);
                Assert.IsTrue(input.CanRead);
                Assert.AreEqual(0L, input.Position);

                Task<TransactionalBatchResponse> execution = batch.ExecuteAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsFalse(execution.IsCompleted);
                ciphertext.SetResult(new byte[] { 42 });

                using TransactionalBatchResponse response = await execution.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsInstanceOfType(response, typeof(EncryptionTransactionalBatchResponse));
                Assert.IsFalse(input.CanRead);
                Assert.IsFalse(encrypted.CanRead, "The encrypted payload must be released before disposing the batch response.");
            }
            finally
            {
                ciphertext.TrySetResult(new byte[] { 42 });
                encrypted?.Dispose();
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TransactionalBatch_ReusingOptionsDoesNotChangeQueuedEncryption(bool useStream)
        {
            Mock<TransactionalBatch> inner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            using Stream firstInput = CreateBatchPayload();
            using Stream plainInput = CreateBatchPayload();
            object typedItem = new object();
            this.serializerMock.Setup(s => s.ToStream(typedItem)).Returns(firstInput);
            this.SetupBatchEncryptor().ReturnsAsync(new byte[] { 42 });
            EncryptionTransactionalBatchItemRequestOptions options = CreateBatchEncryptionOptions();
            EncryptionOptions settings = options.EncryptionOptions;
            List<string> paths = new () { "/secret" };
            settings.PathsToEncrypt = paths;
#if NET8_0_OR_GREATER
            options.Properties = new Dictionary<string, object>
            {
                [JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey] = JsonProcessor.Stream,
            };
#endif
            inner.Setup(b => b.CreateItemStream(It.Is<Stream>(payload => payload != firstInput), options))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, _) =>
                {
#if NET8_0_OR_GREATER
                    Assert.IsInstanceOfType(payload, typeof(PooledMemoryStream));
#endif
                    using StreamReader reader = new (payload, Encoding.UTF8, true, 1024, leaveOpen: true);
                    Assert.IsNotNull(JObject.Parse(reader.ReadToEnd())["_ei"]);
                })
                .Returns(inner.Object);
            inner.Setup(b => b.UpsertItemStream(plainInput, options)).Returns(inner.Object);
            SetupBatchExecution(inner);

            if (useStream)
            {
                batch.CreateItemStream(firstInput, options);
            }
            else
            {
                batch.CreateItem(typedItem, options);
            }

            paths.Clear();
            settings.DataEncryptionKeyId = "different-key";
            options.EncryptionOptions = null;
            options.Properties = null;
            batch.UpsertItemStream(plainInput, options);

            using TransactionalBatchResponse response = await batch.ExecuteAsync();
            this.encryptorMock.Verify(e => e.EncryptAsync(
                It.IsAny<byte[]>(), "dek", CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized, CancellationToken.None),
                Times.Once);
            inner.Verify(b => b.UpsertItemStream(plainInput, options), Times.Once);
        }

        [TestMethod]
        public async Task TransactionalBatch_EmptyEncryptionPathsPassThroughCallerStream()
        {
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            using Stream input = CreateBatchPayload();
            EncryptionTransactionalBatchItemRequestOptions options = CreateBatchEncryptionOptions();
            options.EncryptionOptions.PathsToEncrypt = Array.Empty<string>();
            inner.Setup(b => b.CreateItemStream(input, options)).Returns(inner.Object);
            SetupBatchExecution(inner);

            batch.CreateItemStream(input, options);
            using TransactionalBatchResponse response = await batch.ExecuteAsync();

            inner.Verify(b => b.CreateItemStream(input, options), Times.Once);
            this.encryptorMock.Verify(e => e.EncryptAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.IsTrue(input.CanRead, "The wrapper must not dispose a caller stream it passes through to the SDK.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TransactionalBatch_TypedFailureDisposesSerializerStreamWithoutMaskingError(bool disposeThrows)
        {
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            using Stream input = disposeThrows ? new ThrowingDisposeMemoryStream() : new MemoryStream();
            object item = new ();
            this.serializerMock.Setup(s => s.ToStream(item)).Returns(input);
            EncryptionTransactionalBatchItemRequestOptions options = CreateBatchEncryptionOptions();
            options.EncryptionOptions.PathsToEncrypt = new[] { "/id" };

            batch.CreateItem(item, options);
            InvalidOperationException error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => batch.ExecuteAsync());

            StringAssert.Contains(error.Message, "/id");
            Assert.IsFalse(input.CanRead, "Invalid paths fail before the encryptor can consume the serializer's stream.");
            inner.Verify(b => b.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task TransactionalBatch_SdkFailureDisposesEncryptedPayload(bool failEnqueue)
        {
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            using Stream input = CreateBatchPayload();
            Stream encrypted = null;
            InvalidOperationException expected = new ("The inner batch failed.");
            this.SetupBatchEncryptor().ReturnsAsync(new byte[] { 42 });
            inner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Returns((Stream payload, TransactionalBatchItemRequestOptions _) =>
                {
                    encrypted = payload;
                    return failEnqueue ? throw expected : inner.Object;
                });
            if (!failEnqueue)
            {
                inner.Setup(b => b.ExecuteAsync(CancellationToken.None)).Returns(Task.FromException<TransactionalBatchResponse>(expected));
            }

            batch.CreateItemStream(input, CreateBatchEncryptionOptions());
            InvalidOperationException actual = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => batch.ExecuteAsync());

            Assert.AreSame(expected, actual);
            Assert.IsNotNull(encrypted);
            Assert.IsFalse(encrypted.CanRead);
            inner.Verify(b => b.ExecuteAsync(CancellationToken.None), failEnqueue ? Times.Never() : Times.Once());
        }

        [TestMethod]
        public async Task TransactionalBatch_ReturnsDecryptedResponseAfterSdkConsumesPayload()
        {
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            TransactionalBatch batch = new EncryptionTransactionalBatch(
                () => inner.Object, TestEncryptorFactory.CreateMde("dek").Object, this.serializerMock.Object);
            using Stream input = CreateBatchPayload();
            using MemoryStream responseBody = new ();
            Mock<TransactionalBatchOperationResult> result = new ();
            result.SetupGet(r => r.ResourceStream).Returns(responseBody);
            result.SetupGet(r => r.StatusCode).Returns(HttpStatusCode.Created);
            Mock<TransactionalBatchResponse> sdkResponse = new ();
            sdkResponse.SetupGet(r => r.IsSuccessStatusCode).Returns(true);
            sdkResponse.Setup(r => r.GetEnumerator()).Returns(() =>
                Enumerable.Repeat(result.Object, 1).GetEnumerator());
            Stream encrypted = null;
            inner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, _) => encrypted = payload)
                .Returns(inner.Object);
            inner.Setup(b => b.ExecuteAsync(CancellationToken.None)).Returns(async () =>
            {
                await encrypted.CopyToAsync(responseBody);
                responseBody.Position = 0;
                using StreamReader reader = new (responseBody, Encoding.UTF8, true, 1024, leaveOpen: true);
                Assert.IsNotNull(JObject.Parse(reader.ReadToEnd())["_ei"]);
                responseBody.Position = 0;
                return sdkResponse.Object;
            });

            batch.CreateItemStream(input, CreateBatchEncryptionOptions());
            using TransactionalBatchResponse response = await batch.ExecuteAsync();

            Assert.AreEqual(1, response.Count);
            Assert.AreEqual(HttpStatusCode.Created, response[0].StatusCode);
            JObject document = EncryptionProcessor.BaseSerializer.FromStream<JObject>(response[0].ResourceStream);
            Assert.AreEqual("value", document.Value<string>("secret"));
            Assert.IsNull(document["_ei"]);
        }

        [TestMethod]
        public async Task TransactionalBatch_EncryptionFailureIsUnwrappedAndDisposesEarlierEncryptedPayload()
        {
            Mock<TransactionalBatch> failedInner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            Mock<TransactionalBatch> nextInner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(failedInner.Object, nextInner.Object);
            Stream encrypted = null;
            failedInner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => encrypted = stream)
                .Returns(failedInner.Object);
            nextInner.Setup(b => b.ReadItem("next", null)).Returns(nextInner.Object);
            SetupBatchExecution(nextInner);

            InvalidOperationException expected = new ("The encryptor failed.");
            this.SetupBatchEncryptor().Returns((byte[] _, string key, string _, CancellationToken _) =>
                key == "fail" ? Task.FromException<byte[]>(expected) : Task.FromResult(new byte[] { 42 }));

            using Stream first = CreateBatchPayload();
            using Stream second = CreateBatchPayload();
            EncryptionTransactionalBatchItemRequestOptions firstOptions = CreateBatchEncryptionOptions();
#if NET8_0_OR_GREATER
            firstOptions.Properties = new Dictionary<string, object>
            {
                [JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey] = JsonProcessor.Stream,
            };
#endif
            batch.CreateItemStream(first, firstOptions);
            batch.UpsertItemStream(second, CreateBatchEncryptionOptions("fail"));

            InvalidOperationException actual = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => batch.ExecuteAsync());
            Assert.AreSame(expected, actual);
            Assert.IsNotNull(encrypted);
#if NET8_0_OR_GREATER
            Assert.IsInstanceOfType(encrypted, typeof(PooledMemoryStream));
#endif
            Assert.IsFalse(encrypted.CanRead, "The encrypted payload must be disposed even though the SDK batch never executed.");
            failedInner.Verify(b => b.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Never);

            batch.ReadItem("next");
            using TransactionalBatchResponse response = await batch.ExecuteAsync();
            nextInner.Verify(b => b.ReadItem("next", null), Times.Once);
        }

        [TestMethod]
        public async Task TransactionalBatch_MixedOperationsKeepOrderAndOptions()
        {
            Mock<TransactionalBatch> inner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            MockSequence sequence = new MockSequence();
            object typedItem = new object();
            object plainItem = new object();
            using Stream typedInput = CreateBatchPayload();
            using Stream replaceInput = CreateBatchPayload();
            using Stream plainInput = new MemoryStream();
            EncryptionTransactionalBatchItemRequestOptions createOptions = CreateBatchEncryptionOptions("create");
            EncryptionTransactionalBatchItemRequestOptions replaceOptions = CreateBatchEncryptionOptions("replace");
            TransactionalBatchItemRequestOptions plainOptions = new TransactionalBatchItemRequestOptions { IfMatchEtag = "etag" };
            TransactionalBatchRequestOptions batchOptions = new TransactionalBatchRequestOptions();
            List<Stream> encryptedStreams = new ();
            List<string> keys = new ();
            this.serializerMock.Setup(s => s.ToStream(typedItem)).Returns(typedInput);
            this.SetupBatchEncryptor().Returns((byte[] _, string key, string _, CancellationToken _) =>
            {
                keys.Add(key);
                return Task.FromResult(new byte[] { 42 });
            });
            inner.InSequence(sequence).Setup(b => b.CreateItemStream(It.IsAny<Stream>(), createOptions))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => encryptedStreams.Add(stream))
                .Returns(inner.Object);
            inner.InSequence(sequence).Setup(b => b.ReadItem("read", null)).Returns(inner.Object);
            inner.InSequence(sequence).Setup(b => b.UpsertItem(plainItem, plainOptions)).Returns(inner.Object);
            inner.InSequence(sequence).Setup(b => b.ReplaceItemStream("replace", It.IsAny<Stream>(), replaceOptions))
                .Callback<string, Stream, TransactionalBatchItemRequestOptions>((_, stream, _) => encryptedStreams.Add(stream))
                .Returns(inner.Object);
            inner.InSequence(sequence).Setup(b => b.UpsertItemStream(plainInput, null)).Returns(inner.Object);
            inner.InSequence(sequence).Setup(b => b.DeleteItem("delete", plainOptions)).Returns(inner.Object);
            inner.InSequence(sequence).Setup(b => b.ExecuteAsync(batchOptions, CancellationToken.None))
                .Returns(() => Task.FromResult(CreateEmptyBatchResponse()));

            try
            {
                batch.CreateItem(typedItem, createOptions)
                    .ReadItem("read")
                    .UpsertItem(plainItem, plainOptions)
                    .ReplaceItemStream("replace", replaceInput, replaceOptions)
                    .UpsertItemStream(plainInput)
                    .DeleteItem("delete", plainOptions);
                this.serializerMock.Verify(s => s.ToStream(typedItem), Times.Never);

                using TransactionalBatchResponse response = await batch.ExecuteAsync(batchOptions);
                CollectionAssert.AreEqual(new[] { "create", "replace" }, keys);
                Assert.AreEqual(2, encryptedStreams.Count);
                Assert.AreNotSame(typedInput, encryptedStreams[0]);
                Assert.AreNotSame(replaceInput, encryptedStreams[1]);
            }
            finally
            {
                foreach (Stream encrypted in encryptedStreams)
                {
                    encrypted.Dispose();
                }
            }
        }

        [TestMethod]
        public async Task TransactionalBatch_ExecutionCancellationReachesEncryptor()
        {
            Mock<TransactionalBatch> inner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            using CancellationTokenSource cancellation = new ();
            using Stream input = CreateBatchPayload();
            TaskCompletionSource<CancellationToken> entered = new (TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<byte[]> ciphertext = new (TaskCreationOptions.RunContinuationsAsynchronously);
            this.SetupBatchEncryptor().Returns((byte[] _, string _, string _, CancellationToken cancellationToken) =>
            {
                entered.SetResult(cancellationToken);
                return ciphertext.Task.WaitAsync(TimeSpan.FromSeconds(5));
            });

            try
            {
                batch.CreateItemStream(input, CreateBatchEncryptionOptions());
                Task<TransactionalBatchResponse> execution = batch.ExecuteAsync(cancellation.Token);
                Assert.AreEqual(cancellation.Token, await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                cancellation.Cancel();

                try
                {
                    using TransactionalBatchResponse response = await execution.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Fail("The batch should cancel before sending operations to the SDK.");
                }
                catch (OperationCanceledException exception)
                {
                    Assert.AreEqual(cancellation.Token, exception.CancellationToken);
                }

                inner.Verify(b => b.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Never);
            }
            finally
            {
                ciphertext.TrySetCanceled();
            }
        }

        [TestMethod]
        public async Task TransactionalBatch_PreCanceledExecutionDoesNotSerialize()
        {
            Mock<TransactionalBatch> inner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(inner.Object);
            object item = new object();
            this.serializerMock.Setup(s => s.ToStream(item)).Throws(new InvalidOperationException("Serializer must not run."));
            batch.CreateItem(item, CreateBatchEncryptionOptions());

            CancellationToken token = new (canceled: true);
            Task<TransactionalBatchResponse> execution = batch.ExecuteAsync(token);
            OperationCanceledException actual = await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => execution);

            Assert.AreEqual(token, actual.CancellationToken);
            Assert.IsTrue(execution.IsCanceled);
            this.serializerMock.Verify(s => s.ToStream(item), Times.Never);
            inner.Verify(b => b.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

#pragma warning disable CS0618 // Exercise the legacy/MDE compatibility routes.
        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        public async Task TransactionalBatch_CosmosEncryptorCancellationDuringKeyUnwrapCancelsExecution(bool legacyDek, bool legacyWrite)
        {
            using CancellationTokenSource cancellation = new ();
            TaskCompletionSource<CancellationToken> unwrapStarted = new (TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<Data.Encryption.Cryptography.EncryptionKeyStoreProvider> keyStore = new ();
            keyStore.SetupGet(k => k.ProviderName).Returns("test-store");
            keyStore.Setup(k => k.UnwrapKeyAsync(
                    It.IsAny<string>(),
                    It.IsAny<Data.Encryption.Cryptography.KeyEncryptionKeyAlgorithm>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<CancellationToken>()))
                .Returns((string _, Data.Encryption.Cryptography.KeyEncryptionKeyAlgorithm _, byte[] _, CancellationToken token) =>
                    new ValueTask<byte[]>(WaitForCancellationAsync<byte[]>(token)));
            Mock<Custom.EncryptionKeyWrapProvider> legacyKeyStore = new ();
            legacyKeyStore.Setup(k => k.UnwrapKeyAsync(It.IsAny<byte[]>(), It.IsAny<Custom.EncryptionKeyWrapMetadata>(), It.IsAny<CancellationToken>()))
                .Returns((byte[] _, Custom.EncryptionKeyWrapMetadata _, CancellationToken token) =>
                    WaitForCancellationAsync<Custom.EncryptionKeyUnwrapResult>(token));
            using CosmosDataEncryptionKeyProvider provider = CosmosDataEncryptionKeyProvider.Create(legacyKeyStore.Object, keyStore.Object, dekCacheOptions: null);
            const string mdeAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized;
            const string legacyAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized;
            provider.DekCache.SetDekProperties("dek", new Custom.DataEncryptionKeyProperties(
                "dek", legacyDek ? legacyAlgorithm : mdeAlgorithm,
                new byte[32], new Custom.EncryptionKeyWrapMetadata("test-key", "test-key"), DateTime.UtcNow));
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            TransactionalBatch batch = new EncryptionTransactionalBatch(
                () => inner.Object, new CosmosEncryptor(provider), this.serializerMock.Object);
            using Stream input = CreateBatchPayload();
            EncryptionTransactionalBatchItemRequestOptions options = CreateBatchEncryptionOptions();
            options.EncryptionOptions.EncryptionAlgorithm = legacyWrite ? legacyAlgorithm : mdeAlgorithm;
            batch.CreateItemStream(input, options);
            Task<TransactionalBatchResponse> execution = batch.ExecuteAsync(cancellation.Token);

            try
            {
                Assert.AreEqual(cancellation.Token, await unwrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                cancellation.Cancel();
            }

            try
            {
                using TransactionalBatchResponse response = await execution.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Fail("Unwrap cancellation must cancel the batch.");
            }
            catch (OperationCanceledException actual)
            {
                Assert.AreEqual(cancellation.Token, actual.CancellationToken);
            }

            Assert.IsTrue(execution.IsCanceled);
            inner.Verify(b => b.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Never);

            async Task<TResult> WaitForCancellationAsync<TResult>(CancellationToken token)
            {
                unwrapStarted.SetResult(token);
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                throw new TimeoutException("Test did not cancel the unwrap.");
            }
        }
#pragma warning restore CS0618

        [TestMethod]
        public async Task TransactionalBatch_AdditionsDuringEncryptionGoToNextBatch()
        {
            Mock<TransactionalBatch> firstInner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            Mock<TransactionalBatch> secondInner = new Mock<TransactionalBatch>(MockBehavior.Strict);
            TransactionalBatch batch = this.CreateBatch(firstInner.Object, secondInner.Object);
            Stream encrypted = null;
            firstInner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => encrypted = stream)
                .Returns(firstInner.Object);
            secondInner.Setup(b => b.ReadItem("next", null)).Returns(secondInner.Object);
            SetupBatchExecution(firstInner);
            SetupBatchExecution(secondInner);

            TaskCompletionSource<bool> entered = new (TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<byte[]> ciphertext = new (TaskCreationOptions.RunContinuationsAsynchronously);
            this.SetupBatchEncryptor().Returns(() =>
            {
                entered.SetResult(true);
                return ciphertext.Task.WaitAsync(TimeSpan.FromSeconds(5));
            });

            using Stream input = CreateBatchPayload();
            try
            {
                batch.CreateItemStream(input, CreateBatchEncryptionOptions());
                Task<TransactionalBatchResponse> first = batch.ExecuteAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                batch.ReadItem("next");
                Assert.IsFalse(first.IsCompleted);

                ciphertext.SetResult(new byte[] { 42 });
                using TransactionalBatchResponse firstResponse = await first.WaitAsync(TimeSpan.FromSeconds(5));
                firstInner.Verify(b => b.ReadItem("next", null), Times.Never);
                firstInner.Verify(b => b.ExecuteAsync(CancellationToken.None), Times.Once);

                using TransactionalBatchResponse secondResponse = await batch.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(5));
                secondInner.Verify(b => b.ReadItem("next", null), Times.Once);
            }
            finally
            {
                ciphertext.TrySetResult(new byte[] { 42 });
                encrypted?.Dispose();
            }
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

        private TransactionalBatch CreateBatch(TransactionalBatch first, TransactionalBatch second = null)
        {
            PartitionKey partitionKey = new PartitionKey("pk");
            var setup = this.innerContainerMock.SetupSequence(c => c.CreateTransactionalBatch(partitionKey))
                .Returns(first);
            if (second != null)
            {
                setup.Returns(second);
            }

            return this.encryptionContainer.CreateTransactionalBatch(partitionKey);
        }

        private Moq.Language.Flow.ISetup<Encryptor, Task<byte[]>> SetupBatchEncryptor()
        {
            return this.encryptorMock.Setup(e => e.EncryptAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized, It.IsAny<CancellationToken>()));
        }

        private static void SetupBatchExecution(Mock<TransactionalBatch> inner)
        {
            inner.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(CreateEmptyBatchResponse()));
        }

        private static TransactionalBatchResponse CreateEmptyBatchResponse()
        {
            Mock<TransactionalBatchResponse> response = new Mock<TransactionalBatchResponse>();
            response.Setup(r => r.GetEnumerator()).Returns(() => Enumerable.Empty<TransactionalBatchOperationResult>().GetEnumerator());
            return response.Object;
        }

        private static EncryptionTransactionalBatchItemRequestOptions CreateBatchEncryptionOptions(string key = "dek")
        {
            return new EncryptionTransactionalBatchItemRequestOptions
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = key,
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = new[] { "/secret" },
                },
            };
        }

        private static Stream CreateBatchPayload()
        {
            return new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"id\",\"secret\":\"value\"}"));
        }

        private sealed class ThrowingDisposeMemoryStream : MemoryStream
        {
            protected override void Dispose(bool disposing)
            {
                bool wasOpen = this.CanRead;
                base.Dispose(disposing);
                if (disposing && wasOpen)
                {
                    throw new IOException("Synthetic cleanup failure.");
                }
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