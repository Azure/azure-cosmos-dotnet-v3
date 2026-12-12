//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Diagnostics.Tracing;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Moq.Protected;

    [TestClass]
    public class EncryptionTransactionalBatchTests
    {
#if NET8_0_OR_GREATER
        [DataTestMethod]
        [DataRow("Newtonsoft", false)]
        [DataRow("Stream", false)]
        [DataRow("Newtonsoft", true)]
        [DataRow("Stream", true)]
        public async Task ExecuteAsync_UsesOneProcessorForBothMixedEncryptedWrites(string processor, bool useExecutionOverride)
        {
            JsonProcessor selected = Enum.Parse<JsonProcessor>(processor);
            JsonProcessor other = selected == JsonProcessor.Stream ? JsonProcessor.Newtonsoft : JsonProcessor.Stream;
            List<Stream> ciphertexts = new ();
            List<TransactionalBatchItemRequestOptions> forwardedWrites = new ();
            TransactionalBatchRequestOptions forwardedExecution = null;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner.Setup(b => b.CreateItemStream(
                        It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                    .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, options) =>
                    {
                        ciphertexts.Add(payload);
                        forwardedWrites.Add(options);
                    })
                    .Returns(inner.Object),
                resultCount: 2,
                encryptor: TestEncryptorFactory.CreateMde("dekId"),
                defaultJsonProcessor: useExecutionOverride ? other : selected,
                resultStreamFactory: index => ciphertexts[index],
                onExecuteWithOptions: options => forwardedExecution = options);
            const string selector = "Encryption-Json-Processor";
            EncryptionTransactionalBatchItemRequestOptions streamOptions = CreateMdeStreamWriteOptions();
            streamOptions.Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                [selector] = "Stream",
                ["custom-write"] = "preserved",
            };
            EncryptionTransactionalBatchItemRequestOptions defaultWrite = new () { EncryptionOptions = streamOptions.EncryptionOptions };
            TransactionalBatchRequestOptions executionOptions = new ()
            {
                Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    [selector] = processor,
                    ["custom-execution"] = "preserved",
                },
            };
            List<Activity> activities = new ();
            using ActivityListener listener = CreateActivityListener(activities);
            batch.CreateItemStream(new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"first\",\"Sensitive\":\"one\"}")), defaultWrite);
            batch.CreateItemStream(new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"second\",\"Sensitive\":\"two\"}")), streamOptions);
            using TransactionalBatchResponse response = useExecutionOverride
                ? await batch.ExecuteAsync(executionOptions)
                : await batch.ExecuteAsync();
            Assert.AreEqual(2, response.Count);
            Type resultType = selected == JsonProcessor.Stream ? typeof(ReadOnlyBufferWriterStream) : typeof(MemoryStream);
            for (int index = 0; index < response.Count; index++)
            {
                Stream content = response[index].ResourceStream;
                Assert.AreEqual(resultType, content.GetType());
                using StreamReader reader = new (content, Encoding.UTF8, true, 1024, leaveOpen: true);
                StringAssert.Contains(await reader.ReadToEndAsync(), index == 0 ? "\"Sensitive\":\"one\"" : "\"Sensitive\":\"two\"");
            }

            CollectionAssert.AreEqual(
                new[]
                {
                    CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Newtonsoft,
                    CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Stream,
                    CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + selected,
                    CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + selected,
                },
                activities.Select(activity => activity.DisplayName)
                    .Where(name => name.StartsWith(CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix, StringComparison.Ordinal) ||
                        name.StartsWith(CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix, StringComparison.Ordinal))
                    .ToArray());
            Assert.AreEqual("preserved", forwardedWrites[1].Properties["custom-write"]);
            Assert.IsFalse(forwardedWrites[1].Properties.Keys.Any(key => string.Equals(key, selector, StringComparison.OrdinalIgnoreCase)));
            Assert.AreEqual("Stream", streamOptions.Properties[selector]);
            if (useExecutionOverride)
            {
                Assert.AreEqual("preserved", forwardedExecution.Properties["custom-execution"]);
                Assert.IsFalse(forwardedExecution.Properties.Keys.Any(key => string.Equals(key, selector, StringComparison.OrdinalIgnoreCase)));
                Assert.AreEqual(processor, executionOptions.Properties[selector]);
            }
        }

        [DataTestMethod]
        [DataRow(null, false)]
        [DataRow("not-a-processor", false)]
        [DataRow("Stream", true)]
        public async Task ExecuteAsync_StripsInvalidOrDuplicateSelectorsAndUsesExpectedProcessor(
            string alternateValue,
            bool includeCanonical)
        {
            const string alternateKey = "Encryption-Json-Processor";
            Dictionary<string, object> properties = new (StringComparer.Ordinal)
            {
                [alternateKey] = alternateValue,
                ["custom-property"] = "preserved",
            };
            if (includeCanonical)
            {
                properties.Add(JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Newtonsoft");
            }

            TransactionalBatchRequestOptions requestOptions = new () { Properties = properties };
            TransactionalBatchRequestOptions forwarded = null;
            using MemoryStream payload = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\"}"));
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner.Setup(b => b.ReadItem("doc1", null)).Returns(inner.Object),
                defaultJsonProcessor: JsonProcessor.Stream,
                resultStreamFactory: _ => payload,
                onExecuteWithOptions: options => forwarded = options);
            batch.ReadItem("doc1");

            List<Activity> activities = await ExecuteAndCaptureActivitiesAsync(() => batch.ExecuteAsync(requestOptions));

            JsonProcessor expected = includeCanonical ? JsonProcessor.Newtonsoft : JsonProcessor.Stream;
            CollectionAssert.AreEqual(
                new[] { CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + expected },
                activities.Select(activity => activity.DisplayName)
                    .Where(name => name.StartsWith(CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix, StringComparison.Ordinal))
                    .ToArray());
            Assert.AreNotSame(requestOptions, forwarded);
            CollectionAssert.AreEqual(new[] { "custom-property" }, forwarded.Properties.Keys.ToArray());
            Assert.AreEqual("preserved", forwarded.Properties["custom-property"]);
            Assert.AreSame(properties, requestOptions.Properties);
            Assert.AreEqual(alternateValue, properties[alternateKey]);
            if (includeCanonical)
            {
                Assert.AreEqual("Newtonsoft", properties[JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey]);
            }
        }

        [DataTestMethod]
        [DataRow("Create")]
        [DataRow("Replace")]
        [DataRow("Upsert")]
        public async Task StreamWrite_WhenInnerEnqueueRejectsDuringExecution_DisposesOnlyReplacement(string operation)
        {
            Mock<TransactionalBatch> inner = new ();
            InvalidOperationException rejection = new ("The inner batch rejected the operation.");
            Stream queued = null;
            inner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => queued = stream)
                .Throws(rejection);
            inner.Setup(b => b.ReplaceItemStream("id", It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<string, Stream, TransactionalBatchItemRequestOptions>((_, stream, _) => queued = stream)
                .Throws(rejection);
            inner.Setup(b => b.UpsertItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => queued = stream)
                .Throws(rejection);
            inner.Setup(b => b.ReadItem("next", null)).Returns(inner.Object);
            inner.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CreateResponse().Object);
            EncryptionTransactionalBatch batch = CreateBatch(inner, TestEncryptorFactory.CreateMde("dekId"));
            using TrackingStream callerStream = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"Sensitive\":\"secret\"}"));
            EncryptionTransactionalBatchItemRequestOptions options = CreateMdeStreamWriteOptions();

            void Add(Stream payload, TransactionalBatchItemRequestOptions writeOptions)
            {
                _ = operation switch
                {
                    "Create" => batch.CreateItemStream(payload, writeOptions),
                    "Replace" => batch.ReplaceItemStream("id", payload, writeOptions),
                    "Upsert" => batch.UpsertItemStream(payload, writeOptions),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                };
            }

            Add(callerStream, null);
            Assert.AreSame(rejection, await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => batch.ExecuteAsync()));
            Assert.AreSame(callerStream, queued);
            Assert.AreEqual(0, callerStream.DisposeCount);
            Assert.AreEqual(0L, callerStream.Position);

            Add(callerStream, options);
            Assert.AreSame(rejection, await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => batch.ExecuteAsync()));
            Assert.AreNotSame(callerStream, queued);
            Assert.IsInstanceOfType(queued, typeof(PooledMemoryStream));
            Assert.ThrowsException<ObjectDisposedException>(() => queued.ReadByte());

            batch.ReadItem("next");
            using TransactionalBatchResponse response = await batch.ExecuteAsync();
            Assert.AreEqual(1, response.Count);
        }

        [TestMethod]
        public async Task CreateItemStream_Unencrypted_PreservesCallerStreamAndSanitizesCopiedOptions()
        {
            Stream forwardedStream = null;
            TransactionalBatchItemRequestOptions forwardedRequestOptions = null;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner
                    .Setup(b => b.CreateItemStream(
                        It.IsAny<Stream>(),
                        It.IsAny<TransactionalBatchItemRequestOptions>()))
                    .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, options) =>
                    {
                        forwardedStream = stream;
                        forwardedRequestOptions = options;
                    })
                    .Returns(inner.Object));
            using TrackingStream payload = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\"}"));
            TransactionalBatchItemRequestOptions requestOptions = new ()
            {
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Stream" },
                    { "custom-property", "preserved" },
                },
            };

            batch.CreateItemStream(payload, requestOptions);
            using TransactionalBatchResponse response = await batch.ExecuteAsync();

            Assert.AreSame(payload, forwardedStream);
            Assert.AreEqual(0, payload.DisposeCount);
            Assert.AreNotSame(requestOptions, forwardedRequestOptions);
            Assert.AreEqual("preserved", forwardedRequestOptions.Properties["custom-property"]);
            Assert.IsFalse(forwardedRequestOptions.Properties.ContainsKey(
                JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey));
            Assert.AreEqual("Stream", requestOptions.Properties[
                JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey]);
        }

        [DataTestMethod]
        [DataRow("Create")]
        [DataRow("Replace")]
        [DataRow("Upsert")]
        public async Task EncryptedWrite_ContainerStreamDefault_UsesNewtonsoftForWriteAndStreamForResponse(string operation)
        {
            Encryptor encryptor = TestEncryptorFactory.CreateMde("dekId");
            Stream encryptedPayload = null;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner =>
                {
                    switch (operation)
                    {
                        case "Create":
                            inner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                                .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, _) => encryptedPayload = Copy(payload))
                                .Returns(inner.Object);
                            break;
                        case "Replace":
                            inner.Setup(b => b.ReplaceItemStream("id", It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                                .Callback<string, Stream, TransactionalBatchItemRequestOptions>((_, payload, _) => encryptedPayload = Copy(payload))
                                .Returns(inner.Object);
                            break;
                        case "Upsert":
                            inner.Setup(b => b.UpsertItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                                .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, _) => encryptedPayload = Copy(payload))
                                .Returns(inner.Object);
                            break;
                    }
                },
                encryptor: encryptor,
                defaultJsonProcessor: JsonProcessor.Stream,
                resultStreamFactory: _ => Copy(encryptedPayload));
            EncryptionTransactionalBatchItemRequestOptions requestOptions = new ()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = "dekId",
#pragma warning disable CS0618
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
#pragma warning restore CS0618
                    PathsToEncrypt = new[] { "/Sensitive" },
                },
            };
            MemoryStream payload = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"Sensitive\":\"secret\"}"));

            List<Activity> activities = await ExecuteAndCaptureActivitiesAsync(async () =>
            {
                switch (operation)
                {
                    case "Create":
                        batch.CreateItemStream(payload, requestOptions);
                        break;
                    case "Replace":
                        batch.ReplaceItemStream("id", payload, requestOptions);
                        break;
                    case "Upsert":
                        batch.UpsertItemStream(payload, requestOptions);
                        break;
                }

                return await batch.ExecuteAsync();
            });

            Assert.AreEqual(1, activities.Count(activity =>
                activity.DisplayName == CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Newtonsoft));
            Assert.AreEqual(1, activities.Count(activity =>
                activity.DisplayName == CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Stream));
        }

        [TestMethod]
        public async Task EncryptedWrite_ExplicitStream_UsesStreamOnlyForWrite()
        {
            Encryptor encryptor = TestEncryptorFactory.CreateMde("dekId");
            Stream encryptedPayload = null;
            TransactionalBatchItemRequestOptions forwardedRequestOptions = null;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner
                    .Setup(b => b.CreateItemStream(
                        It.IsAny<Stream>(),
                        It.IsAny<TransactionalBatchItemRequestOptions>()))
                    .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, options) =>
                    {
                        encryptedPayload = Copy(payload);
                        forwardedRequestOptions = options;
                    })
                    .Returns(inner.Object),
                encryptor: encryptor,
                resultStreamFactory: _ => Copy(encryptedPayload));
            EncryptionTransactionalBatchItemRequestOptions requestOptions = new ()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = "dekId",
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = new[] { "/Sensitive" },
                },
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Stream" },
                    { "custom-property", "preserved" },
                },
            };
            MemoryStream payload = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"Sensitive\":\"secret\"}"));

            List<Activity> activities = await ExecuteAndCaptureActivitiesAsync(async () =>
            {
                batch.CreateItemStream(payload, requestOptions);
                return await batch.ExecuteAsync();
            });

            Assert.AreEqual(1, activities.Count(activity =>
                activity.DisplayName == CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Stream));
            Assert.AreEqual(1, activities.Count(activity =>
                activity.DisplayName == CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Newtonsoft));
            Assert.AreEqual("preserved", forwardedRequestOptions.Properties["custom-property"]);
            Assert.IsFalse(forwardedRequestOptions.Properties.ContainsKey(
                JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey));
            Assert.AreEqual("Stream", requestOptions.Properties[
                JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey]);
        }

#endif
        [TestMethod]
        public async Task ReadAndDeleteItem_StripSelectorsWithoutChangingCallerOptions()
        {
            const string selector = "Encryption-Json-Processor";
            TransactionalBatchItemRequestOptions readOptions = new ()
            {
                Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    [selector] = "Stream",
                    ["custom-property"] = "preserved",
                },
            };
            TransactionalBatchItemRequestOptions deleteOptions = CreateItemOptions(JsonProcessor.Newtonsoft);
            TransactionalBatchItemRequestOptions forwardedRead = null;
            TransactionalBatchItemRequestOptions forwardedDelete = null;
            using MemoryStream readPayload = new (Encoding.UTF8.GetBytes("{\"id\":\"read\"}"));
            using MemoryStream deletePayload = new (Encoding.UTF8.GetBytes("{\"id\":\"delete\"}"));
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner =>
                {
                    inner.Setup(b => b.ReadItem("read", It.IsAny<TransactionalBatchItemRequestOptions>()))
                        .Callback<string, TransactionalBatchItemRequestOptions>((_, options) => forwardedRead = options)
                        .Returns(inner.Object);
                    inner.Setup(b => b.DeleteItem("delete", It.IsAny<TransactionalBatchItemRequestOptions>()))
                        .Callback<string, TransactionalBatchItemRequestOptions>((_, options) => forwardedDelete = options)
                        .Returns(inner.Object);
                },
                resultCount: 2,
                resultStreamFactory: index => index == 0 ? readPayload : deletePayload);
            batch.ReadItem("read", readOptions);
            batch.DeleteItem("delete", deleteOptions);

            using TransactionalBatchResponse response = await batch.ExecuteAsync();

            Assert.AreNotSame(readOptions, forwardedRead);
            CollectionAssert.AreEqual(new[] { "custom-property" }, forwardedRead.Properties.Keys.ToArray());
            Assert.AreEqual("preserved", forwardedRead.Properties["custom-property"]);
            Assert.AreEqual("Stream", readOptions.Properties[selector]);
            Assert.AreNotSame(deleteOptions, forwardedDelete);
            Assert.IsNull(forwardedDelete.Properties);
            Assert.AreEqual(JsonProcessor.Newtonsoft, deleteOptions.Properties[JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey]);
        }

        [DataTestMethod]
        [DataRow("Newtonsoft")]
#if NET8_0_OR_GREATER
        [DataRow("Stream")]
#endif
        public async Task LegacyEncryptedWrite_UsesNewtonsoftAndDecryptsResponse(string containerDefault)
        {
            const string dekId = "dekId";
            Mock<Encryptor> encryptor = TestEncryptorFactory.CreateLegacy(dekId);
            TestCommon.TestDoc expected = TestCommon.TestDoc.Create();
            Stream encryptedPayload = null;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner
                    .Setup(b => b.CreateItemStream(
                        It.IsAny<Stream>(),
                        It.IsAny<TransactionalBatchItemRequestOptions>()))
                    .Callback<Stream, TransactionalBatchItemRequestOptions>((payload, _) =>
                        encryptedPayload = Copy(payload))
                    .Returns(inner.Object),
                encryptor: encryptor.Object,
                defaultJsonProcessor: Enum.Parse<JsonProcessor>(containerDefault),
                resultStreamFactory: _ => Copy(encryptedPayload));
            EncryptionTransactionalBatchItemRequestOptions requestOptions = new ()
            {
                EncryptionOptions = CreateLegacyEncryptionOptions(dekId),
            };

            batch.CreateItemStream(expected.ToStream(), requestOptions);
            using TransactionalBatchResponse response = await batch.ExecuteAsync();
            TestCommon.TestDoc actual = TestCommon.FromStream<TestCommon.TestDoc>(
                response[0].ResourceStream);

            Assert.AreEqual(expected, actual);
#pragma warning disable CS0618
            encryptor.Verify(instance => instance.DecryptAsync(
                It.IsAny<byte[]>(),
                dekId,
                CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                It.IsAny<CancellationToken>()),
                Times.Once);
#pragma warning restore CS0618
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public async Task ExecuteAsync_StreamSelection_DecryptsLegacyCiphertext()
        {
            const string dekId = "dekId";
            Mock<Encryptor> legacyEncryptor = TestEncryptorFactory.CreateLegacy(dekId);
            TestCommon.TestDoc expected = TestCommon.TestDoc.Create();
            Stream encryptedContent = await CreateLegacyEncryptedStreamAsync(
                expected,
                legacyEncryptor.Object,
                dekId);
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner
                    .Setup(b => b.ReadItem(
                        expected.Id,
                        It.IsAny<TransactionalBatchItemRequestOptions>()))
                    .Returns(inner.Object),
                encryptor: legacyEncryptor.Object,
                resultStreamFactory: _ => encryptedContent);
            batch.ReadItem(expected.Id);

            using TransactionalBatchResponse response = await batch.ExecuteAsync(
                new TransactionalBatchRequestOptions { Properties = CreateItemOptions(JsonProcessor.Stream).Properties });

            TestCommon.TestDoc actual = TestCommon.FromStream<TestCommon.TestDoc>(
                response[0].ResourceStream);
            Assert.AreEqual(expected, actual);
#pragma warning disable CS0618
            legacyEncryptor.Verify(instance => instance.DecryptAsync(
                It.IsAny<byte[]>(),
                dekId,
                CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                It.IsAny<CancellationToken>()),
                Times.Once);
#pragma warning restore CS0618
        }

        [DataTestMethod]
        [DataRow("Create")]
        [DataRow("Replace")]
        [DataRow("Upsert")]
        public async Task LegacyWrite_ExplicitStream_FailsBeforeBatchOperation(string operation)
        {
            Mock<TransactionalBatch> innerBatch = null;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => innerBatch = inner,
                encryptor: TestEncryptorFactory.CreateLegacy("dekId").Object);
            EncryptionTransactionalBatchItemRequestOptions requestOptions = new ()
            {
                EncryptionOptions = CreateLegacyEncryptionOptions("dekId"),
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, "Stream" },
                },
            };
            using MemoryStream payload = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"SensitiveStr\":\"secret\"}"));

            switch (operation)
            {
                case "Create":
                    batch.CreateItemStream(payload, requestOptions);
                    break;
                case "Replace":
                    batch.ReplaceItemStream("doc1", payload, requestOptions);
                    break;
                case "Upsert":
                    batch.UpsertItemStream(payload, requestOptions);
                    break;
                default:
                    Assert.Fail($"Unknown operation: {operation}");
                    break;
            }

            NotSupportedException exception = await Assert.ThrowsExceptionAsync<NotSupportedException>(() => batch.ExecuteAsync());
            StringAssert.Contains(exception.Message, "AE AES encryption algorithm");
            innerBatch.Verify(
                inner => inner.CreateItemStream(
                    It.IsAny<Stream>(),
                    It.IsAny<TransactionalBatchItemRequestOptions>()),
                Times.Never());
            innerBatch.Verify(
                inner => inner.ReplaceItemStream(
                    It.IsAny<string>(),
                    It.IsAny<Stream>(),
                    It.IsAny<TransactionalBatchItemRequestOptions>()),
                Times.Never());
            innerBatch.Verify(
                inner => inner.UpsertItemStream(
                    It.IsAny<Stream>(),
                    It.IsAny<TransactionalBatchItemRequestOptions>()),
                Times.Never());
        }

#endif
        [TestMethod]
        public void Dispose_DisposesReplacementStreamAndInnerResponseOnce()
        {
            TrackingStream originalStream = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\"}"));
            TrackingStream decryptedStream = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"Sensitive\":\"secret\"}"));
            Mock<TransactionalBatchOperationResult> originalResult = new ();
            originalResult.SetupGet(result => result.ResourceStream).Returns(originalStream);
            EncryptionTransactionalBatchOperationResult decryptedResult = new (originalResult.Object, decryptedStream);
            int innerDisposeCount = 0;
            Mock<TransactionalBatchResponse> innerResponse = new ();
            innerResponse.Protected()
                .Setup("Dispose", ItExpr.IsAny<bool>())
                .Callback(() =>
                {
                    innerDisposeCount++;
                    originalStream.Dispose();
                });
            EncryptionTransactionalBatchResponse response = new (
                new[] { decryptedResult },
                innerResponse.Object,
                Mock.Of<CosmosSerializer>());

            response.Dispose();
            response.Dispose();

            Assert.AreEqual(1, decryptedStream.DisposeCount);
            Assert.AreEqual(1, originalStream.DisposeCount);
            Assert.AreEqual(1, innerDisposeCount);
            Assert.IsNull(decryptedResult.ResourceStream);
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public void Dispose_ClosesPooledDecryptedResultButLeavesPassThroughResultOpen()
        {
            using RentArrayBufferWriter writer = new ();
            writer.GetSpan(1)[0] = 42;
            writer.Advance(1);
            using Stream decryptedStream = new ReadOnlyBufferWriterStream(writer);
            using TrackingStream passThroughStream = new (new byte[] { 17 });
            Mock<TransactionalBatchOperationResult> passThroughResult = new ();
            passThroughResult.SetupGet(result => result.ResourceStream).Returns(passThroughStream);
            using EncryptionTransactionalBatchResponse response = new (
                new TransactionalBatchOperationResult[]
                {
                    new EncryptionTransactionalBatchOperationResult(
                        Mock.Of<TransactionalBatchOperationResult>(), decryptedStream),
                    passThroughResult.Object,
                },
                Mock.Of<TransactionalBatchResponse>(),
                Mock.Of<CosmosSerializer>());

            Stream retainedStream = response[0].ResourceStream;
            Assert.AreEqual(42, retainedStream.ReadByte());

            response.Dispose();

            Assert.ThrowsException<ObjectDisposedException>(() => retainedStream.ReadByte());
            Assert.ThrowsException<ObjectDisposedException>(() => { _ = writer.BytesWritten; });
            Assert.AreSame(passThroughResult.Object, response[1]);
            Assert.AreEqual(0, passThroughStream.DisposeCount);
            Assert.AreEqual(17, response[1].ResourceStream.ReadByte());
        }

        [TestMethod]
        public async Task Dispose_ConcurrentRetainedStreamAndResponse_ReturnBufferOnce()
        {
            using RentArrayBufferWriter writer = new ();
            writer.GetSpan(1)[0] = 42;
            writer.Advance(1);
            int bufferId = RuntimeHelpers.GetHashCode(writer.WrittenBuffer.Item1);
            using PoolReturnListener listener = new (bufferId);
            using Stream stream = new ReadOnlyBufferWriterStream(writer);
            using EncryptionTransactionalBatchResponse response = new (
                new[] { new EncryptionTransactionalBatchOperationResult(Mock.Of<TransactionalBatchOperationResult>(), stream) },
                Mock.Of<TransactionalBatchResponse>(),
                Mock.Of<CosmosSerializer>());
            Stream retained = response[0].ResourceStream;
            Task responseDisposal = Task.Run(response.Dispose);
            try
            {
                await listener.FirstReturn.WaitAsync(TimeSpan.FromSeconds(10));
                retained.Dispose();
            }
            finally
            {
                listener.AllowReturnToFinish();
                await responseDisposal;
            }

            Assert.AreEqual(1, listener.ReturnCount);
            Assert.ThrowsException<ObjectDisposedException>(() => retained.ReadByte());
        }
#endif

        [DataTestMethod]
        [DataRow("Newtonsoft", false)]
        [DataRow("Newtonsoft", true)]
#if NET8_0_OR_GREATER
        [DataRow("Stream", false)]
        [DataRow("Stream", true)]
#endif
        public async Task ExecuteAsync_DisposeClosesProcessorOutputsBeforeInnerResponse(
            string jsonProcessor,
            bool innerDisposeThrows)
        {
            Encryptor encryptor = TestEncryptorFactory.CreateMde("dekId");
            TrackingStream[] encryptedStreams =
            {
                await CreateTrackingEncryptedPayloadAsync(encryptor),
                await CreateTrackingEncryptedPayloadAsync(encryptor),
            };
            Stream[] decryptedStreams = null;
            int innerDisposeCount = 0;
            IOException cleanupFailure = new ("inner cleanup failed");
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner
                    .Setup(b => b.ReadItem(It.IsAny<string>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                    .Returns(inner.Object),
                resultCount: encryptedStreams.Length,
                encryptor: encryptor,
                defaultJsonProcessor: Enum.Parse<JsonProcessor>(jsonProcessor),
                resultStreamFactory: index => encryptedStreams[index],
                setupResponse: inner => inner.Protected()
                    .Setup("Dispose", ItExpr.IsAny<bool>())
                    .Callback(() =>
                    {
                        innerDisposeCount++;
                        Assert.IsTrue(decryptedStreams.All(stream => !stream.CanRead));
                        if (innerDisposeThrows)
                        {
                            throw cleanupFailure;
                        }
                    }));
            batch.ReadItem("first");
            batch.ReadItem("second");
            TransactionalBatchResponse response = await batch.ExecuteAsync();
            Assert.AreEqual(encryptedStreams.Length, response.Count);
            decryptedStreams = response.Select(result => result.ResourceStream).ToArray();
            Type expectedStreamType = typeof(MemoryStream);
#if NET8_0_OR_GREATER
            if (jsonProcessor == "Stream")
            {
                expectedStreamType = typeof(ReadOnlyBufferWriterStream);
            }
#endif

            foreach (Stream stream in decryptedStreams)
            {
                Assert.AreEqual(expectedStreamType, stream.GetType());
                using StreamReader reader = new (stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                StringAssert.Contains(await reader.ReadToEndAsync(), "\"Sensitive\":\"secret\"");
            }

            if (innerDisposeThrows)
            {
                IOException exception = Assert.ThrowsException<IOException>(() => response.Dispose());
                Assert.AreSame(cleanupFailure, exception);
            }
            else
            {
                response.Dispose();
            }

            response.Dispose();
            Assert.AreEqual(1, innerDisposeCount);
            Assert.IsTrue(encryptedStreams.All(stream => stream.DisposeCount == 1));
            Assert.IsTrue(decryptedStreams.All(stream => !stream.CanRead));
            Assert.IsTrue(response.All(result => result.ResourceStream == null));
        }

        [DataTestMethod]
        [DataRow("Newtonsoft")]
#if NET8_0_OR_GREATER
        [DataRow("Stream")]
#endif
        public async Task DecryptResponse_WhenSecondResultFails_ClosesFirstReplacementOnce(string processor)
        {
            Encryptor encryptor = TestEncryptorFactory.CreateMde("dekId");
            using TrackingStream encrypted = await CreateTrackingEncryptedPayloadAsync(encryptor);
            IOException originalFailure = new ("Second result failed.");
            using Stream subsequent = new FailingReadStream(originalFailure);
            Mock<Stream> observedReplacement = new () { CallBase = true };
            Stream decrypted = null;
            int disposeCount = 0;
            observedReplacement.Protected().Setup("Dispose", true).Callback(() =>
            {
                disposeCount++;
                decrypted.Dispose();
            });
            Mock<TransactionalBatchResponse> innerResponse = CreateResponse(
                resultCount: 2,
                resultStreamFactory: index => index == 0 ? encrypted : subsequent,
                setupResponse: response => response.Protected().Setup("Dispose", true).Throws(new IOException("Cleanup failed.")));
            EncryptionTransactionalBatch batch = CreateBatch(new Mock<TransactionalBatch>(), encryptor);
            JsonProcessor selected = Enum.Parse<JsonProcessor>(processor);

            async Task<(Stream, DecryptionContext)> DecryptResult(
                Stream input,
                Encryptor resultEncryptor,
                JsonProcessor actual,
                CosmosDiagnosticsContext diagnostics,
                CancellationToken cancellationToken)
            {
                Assert.AreEqual(selected, actual);
                if (ReferenceEquals(input, subsequent))
                {
                    Assert.IsTrue(decrypted.CanRead);
                    return await EncryptionTransactionalBatch.DecryptResultAsync(
                        input, resultEncryptor, actual, diagnostics, cancellationToken);
                }

                (decrypted, DecryptionContext context) = await EncryptionTransactionalBatch.DecryptResultAsync(
                    input, resultEncryptor, actual, diagnostics, cancellationToken);
                Assert.AreNotSame(input, decrypted);
                return (observedReplacement.Object, context);
            }

            IOException failure = await Assert.ThrowsExceptionAsync<IOException>(() => batch.DecryptTransactionalBatchResponseAsync(
                innerResponse.Object, selected, new CosmosDiagnosticsContext(), CancellationToken.None, DecryptResult));

            Assert.AreSame(originalFailure, failure);
            Assert.AreEqual(1, disposeCount);
            Assert.AreEqual(1, encrypted.DisposeCount);
            Assert.ThrowsException<ObjectDisposedException>(() => decrypted.ReadByte());
            innerResponse.Protected().Verify("Dispose", Times.Once(), true);
        }

        [TestMethod]
        public void PatchItem_ThrowsWithoutDelegating()
        {
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            EncryptionTransactionalBatch batch = CreateBatch(inner);

            Assert.ThrowsException<NotImplementedException>(() => batch.PatchItem("id", new[] { PatchOperation.Remove("/Sensitive") }));
        }

        [TestMethod]
        public async Task ExecuteAsync_NonSeekableNewtonsoftResult_FailsWithoutReturningAResponse()
        {
            using Stream nonSeekable = new NonSeekableInputStream(Encoding.UTF8.GetBytes("{\"id\":\"doc1\"}"));
            int disposed = 0;
            EncryptionTransactionalBatch batch = CreateBatch(
                setupOperation: inner => inner.Setup(b => b.ReadItem("id", null)).Returns(inner.Object),
                resultStreamFactory: _ => nonSeekable,
                setupResponse: response => response.Protected().Setup("Dispose", true).Callback(() => disposed++));
            batch.ReadItem("id");

            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => batch.ExecuteAsync());
            Assert.AreEqual(1, disposed);
        }

        [TestMethod]
        public async Task CreateItemStream_NonSeekableNewtonsoftInput_CanBeEncryptedDuringExecution()
        {
            Mock<TransactionalBatch> inner = new (MockBehavior.Strict);
            Stream queued = null;
            inner.Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((stream, _) => queued = stream)
                .Returns(inner.Object);
            inner.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CreateResponse().Object);
            EncryptionTransactionalBatch batch = CreateBatch(inner, TestEncryptorFactory.CreateMde("dekId"));
            using Stream callerStream = new NonSeekableInputStream(Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"Sensitive\":\"secret\"}"));
            EncryptionTransactionalBatchItemRequestOptions options = new ()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = "dekId",
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = new[] { "/Sensitive" },
                },
            };

            batch.CreateItemStream(callerStream, options);
            using TransactionalBatchResponse response = await batch.ExecuteAsync();

            using (queued)
            {
                Assert.IsNotNull(queued);
                Assert.AreNotSame(callerStream, queued);
            }
        }

        private static EncryptionTransactionalBatch CreateBatch(
            Mock<TransactionalBatch> inner,
            Encryptor encryptor = null,
            JsonProcessor defaultJsonProcessor = JsonProcessor.Newtonsoft)
        {
            return new EncryptionTransactionalBatch(
                () => inner.Object,
                encryptor ?? Mock.Of<Encryptor>(),
                Mock.Of<CosmosSerializer>(),
                defaultJsonProcessor);
        }

        private static EncryptionTransactionalBatch CreateBatch(
            System.Action<Mock<TransactionalBatch>> setupOperation,
            int resultCount = 1,
            Encryptor encryptor = null,
            JsonProcessor defaultJsonProcessor = JsonProcessor.Newtonsoft,
            System.Func<int, Stream> resultStreamFactory = null,
            System.Action<Mock<TransactionalBatchResponse>> setupResponse = null,
            System.Action<TransactionalBatchRequestOptions> onExecuteWithOptions = null)
        {
            Mock<TransactionalBatchResponse> response = CreateResponse(
                resultCount,
                resultStreamFactory: resultStreamFactory,
                setupResponse: setupResponse);

            Mock<TransactionalBatch> inner = new ();
            setupOperation(inner);
            inner.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(response.Object);
            inner.Setup(b => b.ExecuteAsync(It.IsAny<TransactionalBatchRequestOptions>(), It.IsAny<CancellationToken>()))
                .Callback<TransactionalBatchRequestOptions, CancellationToken>(
                    (options, _) => onExecuteWithOptions?.Invoke(options))
                .ReturnsAsync(response.Object);

            return new EncryptionTransactionalBatch(
                () => inner.Object,
                encryptor ?? Mock.Of<Encryptor>(),
                Mock.Of<CosmosSerializer>(),
                defaultJsonProcessor);
        }

        private static Mock<TransactionalBatchResponse> CreateResponse(
            int resultCount = 1,
            bool isSuccessStatusCode = true,
            System.Func<int, Stream> resultStreamFactory = null,
            System.Action<Mock<TransactionalBatchResponse>> setupResponse = null)
        {
            List<TransactionalBatchOperationResult> results = new ();
            for (int index = 0; index < resultCount; index++)
            {
                int resultIndex = index;
                Mock<TransactionalBatchOperationResult> result = new ();
                result.SetupGet(r => r.ResourceStream)
                    .Returns(() => resultStreamFactory?.Invoke(resultIndex)
                        ?? new MemoryStream(Encoding.UTF8.GetBytes($"{{\"id\":\"doc{resultIndex}\"}}")));
                result.SetupGet(r => r.StatusCode)
                    .Returns(isSuccessStatusCode ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
                results.Add(result.Object);
            }

            Mock<TransactionalBatchResponse> response = new ();
            response.SetupGet(r => r.IsSuccessStatusCode).Returns(isSuccessStatusCode);
            response.SetupGet(r => r.StatusCode)
                .Returns(isSuccessStatusCode ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
            response.SetupGet(r => r.Count).Returns(results.Count);
            response.Setup(r => r.GetEnumerator())
                .Returns(() => results.GetEnumerator());
            setupResponse?.Invoke(response);
            return response;
        }

        private static TransactionalBatchItemRequestOptions CreateItemOptions(JsonProcessor jsonProcessor)
        {
            return new TransactionalBatchItemRequestOptions
            {
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, jsonProcessor },
                },
            };
        }

#if NET8_0_OR_GREATER
        private static EncryptionTransactionalBatchItemRequestOptions CreateMdeStreamWriteOptions()
        {
            return new EncryptionTransactionalBatchItemRequestOptions
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = "dekId",
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = new[] { "/Sensitive" },
                },
                Properties = CreateItemOptions(JsonProcessor.Stream).Properties,
            };
        }

        private sealed class PoolReturnListener : EventListener
        {
            private readonly int bufferId;
            private readonly TaskCompletionSource<bool> firstReturn = new (TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> release = new (TaskCreationOptions.RunContinuationsAsynchronously);
            private int returnCount;

            public PoolReturnListener(int bufferId)
            {
                this.bufferId = bufferId;
            }

            public Task FirstReturn => this.firstReturn.Task;

            public int ReturnCount => Volatile.Read(ref this.returnCount);

            public void AllowReturnToFinish() => this.release.TrySetResult(true);

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
                {
                    this.EnableEvents(eventSource, EventLevel.Verbose);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventName == "BufferReturned" &&
                    eventData.Payload?[0] is int returnedBufferId &&
                    returnedBufferId == this.bufferId &&
                    Interlocked.Increment(ref this.returnCount) == 1)
                {
                    this.firstReturn.TrySetResult(true);
                    this.release.Task.Wait(TimeSpan.FromSeconds(10));
                }
            }
        }
#endif

        private static EncryptionOptions CreateLegacyEncryptionOptions(string dekId)
        {
#pragma warning disable CS0618
            return new EncryptionOptions
            {
                DataEncryptionKeyId = dekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                PathsToEncrypt = TestCommon.TestDoc.PathsToEncrypt,
            };
#pragma warning restore CS0618
        }

        private static async Task<Stream> CreateLegacyEncryptedStreamAsync(
            TestCommon.TestDoc document,
            Encryptor encryptor,
            string dekId)
        {
            return await EncryptionProcessor.EncryptAsync(
                document.ToStream(),
                encryptor,
                new EncryptionTransactionalBatchItemRequestOptions
                {
                    EncryptionOptions = CreateLegacyEncryptionOptions(dekId),
                },
                new CosmosDiagnosticsContext(),
                CancellationToken.None);
        }

        private static async Task<TrackingStream> CreateTrackingEncryptedPayloadAsync(Encryptor encryptor)
        {
            MemoryStream input = new (Encoding.UTF8.GetBytes("{\"id\":\"doc1\",\"Sensitive\":\"secret\"}"));
            Stream encrypted = await EncryptionProcessor.EncryptAsync(
                input,
                encryptor,
                new EncryptionTransactionalBatchItemRequestOptions
                {
                    EncryptionOptions = new EncryptionOptions
                    {
                        DataEncryptionKeyId = "dekId",
                        EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                        PathsToEncrypt = new[] { "/Sensitive" },
                    },
                },
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            try
            {
                encrypted.Position = 0;
                using MemoryStream buffer = new ();
                await encrypted.CopyToAsync(buffer);
                return new TrackingStream(buffer.ToArray());
            }
            finally
            {
                encrypted.Dispose();
            }
        }

        private static MemoryStream Copy(Stream source)
        {
            long position = source.Position;
            source.Position = 0;
            MemoryStream copy = new ();
            source.CopyTo(copy);
            source.Position = position;
            copy.Position = 0;
            return copy;
        }

        private static async Task<List<Activity>> ExecuteAndCaptureActivitiesAsync(
            System.Func<Task<TransactionalBatchResponse>> execute)
        {
            List<Activity> activities = new ();
            using ActivityListener listener = CreateActivityListener(activities);

            using TransactionalBatchResponse response = await execute();
            return activities;
        }

        private static ActivityListener CreateActivityListener(List<Activity> activities)
        {
            ActivityListener listener = new ()
            {
                ShouldListenTo = source => source.Name == "Microsoft.Azure.Cosmos.Encryption.Custom",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => activities.Add(activity),
            };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }

        private sealed class NonSeekableInputStream : MemoryStream
        {
            public NonSeekableInputStream(byte[] payload)
                : base(payload)
            {
            }

            public override bool CanSeek => false;

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        }

        private sealed class FailingReadStream : MemoryStream
        {
            private readonly IOException failure;

            public FailingReadStream(IOException failure)
                : base(new byte[] { 1 })
            {
                this.failure = failure;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw this.failure;

            public override int Read(Span<byte> buffer) => throw this.failure;

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromException<int>(this.failure);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new (Task.FromException<int>(this.failure));
        }

        private sealed class TrackingStream : MemoryStream
        {
            private bool disposed;

            public TrackingStream(byte[] buffer)
                : base(buffer)
            {
            }

            public int DisposeCount { get; private set; }

            public override ValueTask DisposeAsync()
            {
                if (!this.disposed)
                {
                    this.disposed = true;
                    this.DisposeCount++;
                    base.Dispose(true);
                    return default;
                }

                return base.DisposeAsync();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !this.disposed)
                {
                    this.disposed = true;
                    this.DisposeCount++;
                    base.Dispose(disposing);
                    return;
                }

                base.Dispose(disposing);
            }
        }
    }
}
