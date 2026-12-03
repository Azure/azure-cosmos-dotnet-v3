//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Azure.Cosmos.Encryption.Custom.Tests;
    using TestDoc = TestCommon.TestDoc;

#pragma warning disable CS0618 // Type or member is obsolete

    [TestClass]
    public class LegacyEncryptionProcessorTests
    {
        private static Mock<Encryptor> mockEncryptor;
        private static EncryptionOptions encryptionOptions;
        private const string dekId = "dekId";

        [ClassInitialize]
        public static void ClassInitialize(TestContext testContext)
        {
            _ = testContext;
            LegacyEncryptionProcessorTests.encryptionOptions = new EncryptionOptions()
            {
                DataEncryptionKeyId = LegacyEncryptionProcessorTests.dekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                PathsToEncrypt = TestDoc.PathsToEncrypt
            };
            LegacyEncryptionProcessorTests.mockEncryptor = TestEncryptorFactory.CreateLegacy(dekId);
        }

        [TestMethod]
        [DynamicData(nameof(JsonProcessors))]
        public async Task InvalidPathToEncrypt(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = ResolveJsonProcessor(jsonProcessorValue);
            TestDoc testDoc = TestDoc.Create();
            EncryptionOptions encryptionOptionsWithInvalidPathToEncrypt = new ()
            {
                DataEncryptionKeyId = LegacyEncryptionProcessorTests.dekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                PathsToEncrypt = new List<string>() { "/SensitiveStr", "/Invalid" }
            };

            if (jsonProcessor != JsonProcessor.Newtonsoft)
            {
                await VerifyUnsupportedProcessorAsync(testDoc, jsonProcessor, encryptionOptionsWithInvalidPathToEncrypt);
                return;
            }

            JObject encryptedDoc = await VerifyEncryptionSucceeded(testDoc, jsonProcessor, encryptionOptionsWithInvalidPathToEncrypt);
            Assert.IsNull(encryptedDoc.Property("Invalid"));

            (JObject decryptedDoc, DecryptionContext decryptionContext) = await EncryptionProcessor.DecryptAsync(
                encryptedDoc,
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            LegacyEncryptionProcessorTests.VerifyDecryptionSucceeded(
                decryptedDoc,
                testDoc,
                1,
                decryptionContext,
                invalidPathsConfigured: true);
        }

        [TestMethod]
        [DynamicData(nameof(JsonProcessors))]
        public async Task EncryptDecryptPropertyWithNullValue(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = ResolveJsonProcessor(jsonProcessorValue);
            TestDoc testDoc = TestDoc.Create();
            testDoc.SensitiveStr = null;

            if (jsonProcessor != JsonProcessor.Newtonsoft)
            {
                await VerifyUnsupportedProcessorAsync(testDoc, jsonProcessor);
                return;
            }

            JObject encryptedDoc = await LegacyEncryptionProcessorTests.VerifyEncryptionSucceeded(testDoc, jsonProcessor);

            (JObject decryptedDoc, DecryptionContext decryptionContext) = await EncryptionProcessor.DecryptAsync(
                encryptedDoc,
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            LegacyEncryptionProcessorTests.VerifyDecryptionSucceeded(
                decryptedDoc,
                testDoc,
                TestDoc.PathsToEncrypt.Count,
                decryptionContext);
        }

        [TestMethod]
        [DynamicData(nameof(JsonProcessors))]
        public async Task ValidateEncryptDecryptDocument(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = ResolveJsonProcessor(jsonProcessorValue);
            TestDoc testDoc = TestDoc.Create();

            if (jsonProcessor != JsonProcessor.Newtonsoft)
            {
                await VerifyUnsupportedProcessorAsync(testDoc, jsonProcessor);
                return;
            }

            JObject encryptedDoc = await LegacyEncryptionProcessorTests.VerifyEncryptionSucceeded(testDoc, jsonProcessor);

            (JObject decryptedDoc, DecryptionContext decryptionContext) = await EncryptionProcessor.DecryptAsync(
                encryptedDoc,
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            LegacyEncryptionProcessorTests.VerifyDecryptionSucceeded(
                decryptedDoc,
                testDoc,
                TestDoc.PathsToEncrypt.Count,
                decryptionContext);
        }

        [TestMethod]
        [DynamicData(nameof(JsonProcessors))]
        public async Task ValidateDecryptStream(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = ResolveJsonProcessor(jsonProcessorValue);
            TestDoc testDoc = TestDoc.Create();

            if (jsonProcessor != JsonProcessor.Newtonsoft)
            {
                await VerifyUnsupportedProcessorAsync(testDoc, jsonProcessor);
            }

            EncryptionItemRequestOptions requestOptions = RequestOptionsOverrideHelper.Create(
                LegacyEncryptionProcessorTests.encryptionOptions,
                JsonProcessor.Newtonsoft);

            Stream encryptedStream = await EncryptionProcessor.EncryptAsync(
                testDoc.ToStream(),
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                requestOptions,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            (Stream decryptedStream, DecryptionContext decryptionContext) = await EncryptionProcessor.DecryptAsync(
                encryptedStream,
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                new CosmosDiagnosticsContext(),
                RequestOptionsOverrideHelper.Create(jsonProcessor),
                CancellationToken.None);

            Assert.IsTrue(decryptedStream.CanSeek);
            Assert.AreEqual(0L, decryptedStream.Position);
            Assert.IsTrue(decryptedStream.Length > 0);
            JObject decryptedDoc = EncryptionProcessor.BaseSerializer.FromStream<JObject>(decryptedStream);
            LegacyEncryptionProcessorTests.VerifyDecryptionSucceeded(
                decryptedDoc,
                testDoc,
                TestDoc.PathsToEncrypt.Count,
                decryptionContext);
        }

        [TestMethod]
        public async Task DecryptStreamWithoutEncryptedProperty()
        {
            TestDoc testDoc = TestDoc.Create();
            Stream docStream = testDoc.ToStream();

            (Stream decryptedStream, DecryptionContext decryptionContext) = await EncryptionProcessor.DecryptAsync(
                docStream,
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            Assert.IsTrue(decryptedStream.CanSeek);
            Assert.AreEqual(0, decryptedStream.Position);
            Assert.AreEqual(docStream.Length, decryptedStream.Length);
            Assert.IsNull(decryptionContext);
            Assert.AreSame(docStream, decryptedStream);
            Assert.IsTrue(JToken.DeepEquals(
                JObject.FromObject(testDoc),
                EncryptionProcessor.BaseSerializer.FromStream<JObject>(decryptedStream)));
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task DecryptJObject_MissingOrNullAlgorithm_ReturnsPlaintextUnchanged(bool explicitNull)
        {
            TestDoc expected = TestDoc.Create();
            JObject document = CreateDocumentWithMissingAlgorithm(expected, explicitNull);
            JObject original = (JObject)document.DeepClone();
            Mock<Encryptor> encryptor = new (MockBehavior.Strict);

            (JObject decrypted, DecryptionContext context) = await EncryptionProcessor.DecryptAsync(
                document,
                encryptor.Object,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            Assert.AreSame(document, decrypted);
            Assert.IsNull(context);
            Assert.IsTrue(JToken.DeepEquals(original, decrypted));
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task DecryptableItemCore_MissingOrNullAlgorithm_ReturnsPlaintextUnchanged(bool explicitNull)
        {
            TestDoc expected = TestDoc.Create();
            JObject document = CreateDocumentWithMissingAlgorithm(expected, explicitNull);
            JObject original = (JObject)document.DeepClone();
            Mock<Encryptor> encryptor = new (MockBehavior.Strict);
            Mock<CosmosSerializer> serializer = new (MockBehavior.Strict);
            serializer
                .Setup(s => s.FromStream<TestDoc>(It.IsAny<Stream>()))
                .Returns((Stream stream) => TestCommon.FromStream<TestDoc>(stream));
            DecryptableItemCore decryptableItem = new (
                document,
                encryptor.Object,
                serializer.Object);

            (TestDoc actual, DecryptionContext context) = await decryptableItem.GetItemAsync<TestDoc>();

            Assert.AreEqual(expected, actual);
            Assert.IsNull(context);
            Assert.IsTrue(JToken.DeepEquals(original, document));
        }

        [TestMethod]
        public async Task DecryptJObject_PresentUnknownAlgorithm_FailsClosed()
        {
            TestDoc expected = TestDoc.Create();
            JObject document = JObject.FromObject(expected);
            document[Constants.EncryptedInfo] = new JObject
            {
                [Constants.EncryptionFormatVersion] = EncryptionFormatVersion.Mde,
                [Constants.EncryptionAlgorithm] = "future-algorithm",
                [Constants.EncryptionDekId] = LegacyEncryptionProcessorTests.dekId,
                [Constants.EncryptedPaths] = new JArray(),
            };

            NotSupportedException exception = await Assert.ThrowsExceptionAsync<NotSupportedException>(
                async () => await EncryptionProcessor.DecryptAsync(
                    document,
                    new Mock<Encryptor>(MockBehavior.Strict).Object,
                    new CosmosDiagnosticsContext(),
                    CancellationToken.None));

            StringAssert.Contains(exception.Message, "future-algorithm");
        }

        [TestMethod]
        public async Task DecryptableItemCore_CorruptLegacyMetadataWithoutDekId_PreservesFailure()
        {
            TestDoc testDoc = TestDoc.Create();
            JObject encryptedDoc = await LegacyEncryptionProcessorTests.VerifyEncryptionSucceeded(testDoc, JsonProcessor.Newtonsoft);
            ((JObject)encryptedDoc[Constants.EncryptedInfo]).Remove(Constants.EncryptionDekId);
            string encryptedContent = encryptedDoc.ToString();
            DecryptableItemCore decryptableItem = new (
                encryptedDoc,
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                new Mock<CosmosSerializer>().Object);

            EncryptionException exception = await Assert.ThrowsExceptionAsync<EncryptionException>(
                async () => await decryptableItem.GetItemAsync<TestDoc>());

            Assert.AreEqual(string.Empty, exception.DataEncryptionKeyId);
            Assert.AreEqual(encryptedContent, exception.EncryptedContent);
            Assert.IsInstanceOfType(exception.InnerException, typeof(InvalidOperationException));
        }

        [TestMethod]
        [DynamicData(nameof(JsonProcessors))]
        public async Task DecryptStream_TamperedLegacyCiphertext_PreservesFailure(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = ResolveJsonProcessor(jsonProcessorValue);
            using Stream encryptedStream = await TestCommon.CreateLegacyEncryptedStreamAsync(
                TestDoc.Create(),
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                LegacyEncryptionProcessorTests.dekId);
            JObject encryptedDoc = EncryptionProcessor.BaseSerializer.FromStream<JObject>(encryptedStream);
            ((JObject)encryptedDoc[Constants.EncryptedInfo])[Constants.EncryptedData] =
                Convert.ToBase64String(new byte[] { 1 });
            using Stream tamperedStream = EncryptionProcessor.BaseSerializer.ToStream(encryptedDoc);

            await Assert.ThrowsExceptionAsync<JsonReaderException>(
                async () => await EncryptionProcessor.DecryptAsync(
                    tamperedStream,
                    LegacyEncryptionProcessorTests.mockEncryptor.Object,
                    new CosmosDiagnosticsContext(),
                    RequestOptionsOverrideHelper.Create(jsonProcessor),
                    CancellationToken.None));

            Assert.IsTrue(tamperedStream.CanRead);
            Assert.AreEqual(0, tamperedStream.Position);
        }

        [TestMethod]
        [DynamicData(nameof(JsonProcessors))]
        public async Task DecryptStream_LegacyDecryptorNotSupported_PreservesFailure(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = ResolveJsonProcessor(jsonProcessorValue);
            using Stream encryptedStream = await TestCommon.CreateLegacyEncryptedStreamAsync(
                TestDoc.Create(),
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                LegacyEncryptionProcessorTests.dekId);
            NotSupportedException decryptorFailure = new ("Legacy decryptor is unavailable.");
            Mock<Encryptor> failingEncryptor = new ();
            failingEncryptor
                .Setup(e => e.DecryptAsync(
                    It.IsAny<byte[]>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(decryptorFailure);

            NotSupportedException exception = await Assert.ThrowsExceptionAsync<NotSupportedException>(
                async () => await EncryptionProcessor.DecryptAsync(
                    encryptedStream,
                    failingEncryptor.Object,
                    new CosmosDiagnosticsContext(),
                    RequestOptionsOverrideHelper.Create(jsonProcessor),
                    CancellationToken.None));

            Assert.AreSame(decryptorFailure, exception);
            Assert.IsTrue(encryptedStream.CanRead);
            Assert.AreEqual(0, encryptedStream.Position);
        }

        private static JObject CreateDocumentWithMissingAlgorithm(TestDoc testDoc, bool explicitNull)
        {
            JObject encryptionProperties = new ()
            {
                [Constants.EncryptionFormatVersion] = EncryptionFormatVersion.Mde,
                [Constants.EncryptionDekId] = LegacyEncryptionProcessorTests.dekId,
                [Constants.EncryptedPaths] = new JArray(),
            };
            if (explicitNull)
            {
                encryptionProperties[Constants.EncryptionAlgorithm] = JValue.CreateNull();
            }

            JObject document = JObject.FromObject(testDoc);
            document[Constants.EncryptedInfo] = encryptionProperties;
            return document;
        }

        private static async Task VerifyUnsupportedProcessorAsync(
            TestDoc testDoc,
            JsonProcessor jsonProcessor,
            EncryptionOptions options = null)
        {
            Mock<Encryptor> encryptor = TestEncryptorFactory.CreateLegacy(dekId);
            using Stream input = testDoc.ToStream();
            long originalLength = input.Length;
            EncryptionItemRequestOptions requestOptions = RequestOptionsOverrideHelper.Create(
                options ?? LegacyEncryptionProcessorTests.encryptionOptions,
                jsonProcessor);

            NotSupportedException exception = await Assert.ThrowsExceptionAsync<NotSupportedException>(() =>
                EncryptionProcessor.EncryptAsync(
                    input,
                    encryptor.Object,
                    requestOptions,
                    new CosmosDiagnosticsContext(),
                    CancellationToken.None));

            StringAssert.Contains(exception.Message, "JsonProcessor.Stream");
            encryptor.Verify(value => value.EncryptAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            encryptor.Verify(value => value.DecryptAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.IsTrue(input.CanRead);
            Assert.AreEqual(0L, input.Position);
            Assert.AreEqual(originalLength, input.Length);
            Assert.IsTrue(JToken.DeepEquals(
                JObject.FromObject(testDoc),
                EncryptionProcessor.BaseSerializer.FromStream<JObject>(input)));
        }

        private static async Task<JObject> VerifyEncryptionSucceeded(
            TestDoc testDoc,
            JsonProcessor jsonProcessor,
            EncryptionOptions options = null)
        {
            options ??= LegacyEncryptionProcessorTests.encryptionOptions;
            EncryptionItemRequestOptions requestOptions = RequestOptionsOverrideHelper.Create(options, jsonProcessor);

            Stream encryptedStream = await EncryptionProcessor.EncryptAsync(
                testDoc.ToStream(),
                LegacyEncryptionProcessorTests.mockEncryptor.Object,
                requestOptions,
                new CosmosDiagnosticsContext(),
                CancellationToken.None);

            JObject encryptedDoc = EncryptionProcessor.BaseSerializer.FromStream<JObject>(encryptedStream);
            
            Assert.AreEqual(testDoc.Id, encryptedDoc.Property("id").Value.Value<string>());
            Assert.AreEqual(testDoc.PK, encryptedDoc.Property(nameof(TestDoc.PK)).Value.Value<string>());
            Assert.AreEqual(testDoc.NonSensitive, encryptedDoc.Property(nameof(TestDoc.NonSensitive)).Value.Value<string>());
            foreach (JProperty property in JObject.FromObject(testDoc).Properties())
            {
                if (options.PathsToEncrypt.Contains("/" + property.Name))
                {
                    Assert.IsNull(encryptedDoc.Property(property.Name), $"Encrypted property {property.Name} must not remain in plaintext.");
                }
                else
                {
                    Assert.IsTrue(JToken.DeepEquals(property.Value, encryptedDoc[property.Name]), $"Untargeted property {property.Name} must be unchanged.");
                }
            }

            JProperty eiJProp = encryptedDoc.Property(Constants.EncryptedInfo);
            Assert.IsNotNull(eiJProp);
            Assert.IsNotNull(eiJProp.Value);
            Assert.AreEqual(JTokenType.Object, eiJProp.Value.Type);
            EncryptionProperties encryptionProperties = ((JObject)eiJProp.Value).ToObject<EncryptionProperties>();

            Assert.IsNotNull(encryptionProperties);
            Assert.AreEqual(LegacyEncryptionProcessorTests.dekId, encryptionProperties.DataEncryptionKeyId);
            Assert.AreEqual(CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized, encryptionProperties.EncryptionAlgorithm);
            Assert.AreEqual(2, encryptionProperties.EncryptionFormatVersion);
            Assert.IsNotNull(encryptionProperties.EncryptedData);
            Assert.IsTrue(encryptionProperties.EncryptedData.Length > 0);
            CollectionAssert.AreEquivalent(options.PathsToEncrypt.ToArray(), encryptionProperties.EncryptedPaths.ToArray());

            return encryptedDoc;
        }

        private static void VerifyDecryptionSucceeded(
            JObject decryptedDoc,
            TestDoc expectedDoc,
            int pathCount,
            DecryptionContext decryptionContext,
            bool invalidPathsConfigured = false)
        {
            Assert.AreEqual(expectedDoc.SensitiveStr, decryptedDoc.Property(nameof(TestDoc.SensitiveStr)).Value.Value<string>());
            Assert.AreEqual(expectedDoc.SensitiveInt, decryptedDoc.Property(nameof(TestDoc.SensitiveInt)).Value.Value<int>());
            Assert.IsNull(decryptedDoc.Property(Constants.EncryptedInfo));
            Assert.IsNull(decryptedDoc.Property("Invalid"));
            Assert.IsTrue(JToken.DeepEquals(JObject.FromObject(expectedDoc), decryptedDoc), "Every original field and JSON type must round-trip.");
            if (expectedDoc.SensitiveStr == null)
            {
                Assert.AreEqual(JTokenType.Null, decryptedDoc.Property(nameof(TestDoc.SensitiveStr)).Value.Type);
            }
            
            Assert.IsNotNull(decryptionContext);
            Assert.IsNotNull(decryptionContext.DecryptionInfoList);
            Assert.AreEqual(1, decryptionContext.DecryptionInfoList.Count);
            DecryptionInfo decryptionInfo = decryptionContext.DecryptionInfoList[0];
            Assert.AreEqual(LegacyEncryptionProcessorTests.dekId, decryptionInfo.DataEncryptionKeyId);
            Assert.AreEqual(pathCount, decryptionInfo.PathsDecrypted.Count);
            CollectionAssert.AreEquivalent(
                invalidPathsConfigured ? new[] { "/SensitiveStr" } : TestDoc.PathsToEncrypt.ToArray(),
                decryptionInfo.PathsDecrypted.ToArray());
        }

        public static IEnumerable<object[]> JsonProcessors
        {
            get
            {
                yield return new object[] { (int)JsonProcessor.Newtonsoft };
#if NET8_0_OR_GREATER
                yield return new object[] { (int)JsonProcessor.Stream };
#endif
            }
        }

        private static JsonProcessor ResolveJsonProcessor(int value)
        {
            if (!Enum.IsDefined(typeof(JsonProcessor), value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Invalid JsonProcessor value supplied to test.");
            }

            return (JsonProcessor)value;
        }
    }

#pragma warning restore CS0618 // Type or member is obsolete
}
