//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using global::Azure.Core.Cryptography;
    using Microsoft.Azure.Cosmos.Encryption.Tests.TestHelpers;
    using Microsoft.Data.Encryption.Cryptography;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json.Linq;
    using EncryptionSettings = Microsoft.Azure.Cosmos.Encryption.EncryptionSettings;

    [TestClass]
    public class KeyWrapAlgorithmTests
    {
        [DataTestMethod]
        [DataRow("RSA-OAEP-256")]
        [DataRow("A256KW")]
        public void ResolvesWrapAndUnwrapFromMetadataWithoutReusingAnRsaOaepCacheEntry(string algorithm)
        {
            const string keyUri = "https://example.vault.azure.net/keys/test/version";
            Mock<IKeyEncryptionKey> key = new Mock<IKeyEncryptionKey>(MockBehavior.Strict);
            Mock<IKeyEncryptionKeyResolver> resolver = new Mock<IKeyEncryptionKeyResolver>();
            resolver.Setup(value => value.Resolve(keyUri, CancellationToken.None)).Returns(key.Object);
            byte[] plaintext = new byte[32];
            byte[] rsaWrapped = { 1 };
            byte[] alternateWrapped = { 2 };
            key.Setup(value => value.WrapKey("RSA-OAEP", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(rsaWrapped);
            key.Setup(value => value.WrapKey(algorithm, It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(alternateWrapped);
            key.Setup(value => value.UnwrapKey("RSA-OAEP", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(plaintext);
            key.Setup(value => value.UnwrapKey(algorithm, It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(plaintext);
            EncryptionKeyStoreProviderImpl provider = new EncryptionKeyStoreProviderImpl(resolver.Object, "test");

            KeyEncryptionKey rsa = KeyEncryptionKey.GetOrCreate("test", keyUri, provider,
                encryptionAlgorithm: EncryptionKeyStoreProviderImpl.ParseWrapAlgorithm("RSA-OAEP"));
            KeyEncryptionKey alternate = KeyEncryptionKey.GetOrCreate("test", keyUri, provider,
                encryptionAlgorithm: EncryptionKeyStoreProviderImpl.ParseWrapAlgorithm(algorithm));

            CollectionAssert.AreEqual(rsaWrapped, rsa.EncryptEncryptionKey(plaintext));
            CollectionAssert.AreEqual(alternateWrapped, alternate.EncryptEncryptionKey(plaintext));
            const string dataKeyId = "data-key";
            ProtectedDataEncryptionKey.GetOrCreate(dataKeyId, rsa, rsaWrapped);
            ProtectedDataEncryptionKey.GetOrCreate(dataKeyId, rsa, rsaWrapped);
            ProtectedDataEncryptionKey.GetOrCreate(dataKeyId, alternate, rsaWrapped);

            key.Verify(value => value.UnwrapKey("RSA-OAEP", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None), Times.Once);
            key.Verify(value => value.UnwrapKey(algorithm, It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None), Times.Once);
        }

        [TestMethod]
        public void ProviderUnwrapCacheSeparatesKeyUrisAndAlgorithms()
        {
            const string firstUri = "https://example.vault.azure.net/keys/first/version";
            const string secondUri = "https://example.vault.azure.net/keys/second/version";
            byte[] wrappedKey = { 1 };
            byte[] firstKeyRsaOaep = { 2 };
            byte[] firstKeyRsaOaep256 = { 3 };
            byte[] secondKeyRsaOaep = { 4 };

            Mock<IKeyEncryptionKey> firstKey = new Mock<IKeyEncryptionKey>(MockBehavior.Strict);
            firstKey.Setup(key => key.UnwrapKey("RSA-OAEP", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(firstKeyRsaOaep);
            firstKey.Setup(key => key.UnwrapKey("RSA-OAEP-256", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(firstKeyRsaOaep256);
            Mock<IKeyEncryptionKey> secondKey = new Mock<IKeyEncryptionKey>(MockBehavior.Strict);
            secondKey.Setup(key => key.UnwrapKey("RSA-OAEP", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(secondKeyRsaOaep);
            Mock<IKeyEncryptionKeyResolver> resolver = new Mock<IKeyEncryptionKeyResolver>(MockBehavior.Strict);
            resolver.Setup(value => value.Resolve(firstUri, CancellationToken.None)).Returns(firstKey.Object);
            resolver.Setup(value => value.Resolve(secondUri, CancellationToken.None)).Returns(secondKey.Object);
            EncryptionKeyStoreProviderImpl provider = new EncryptionKeyStoreProviderImpl(resolver.Object, "test")
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.FromMinutes(1),
            };

            CollectionAssert.AreEqual(firstKeyRsaOaep, provider.UnwrapKey(firstUri, KeyEncryptionKeyAlgorithm.RSA_OAEP, wrappedKey));
            CollectionAssert.AreEqual(firstKeyRsaOaep256, provider.UnwrapKey(firstUri, KeyEncryptionKeyAlgorithm.RSA_OAEP_256, wrappedKey));
            CollectionAssert.AreEqual(secondKeyRsaOaep, provider.UnwrapKey(secondUri, KeyEncryptionKeyAlgorithm.RSA_OAEP, wrappedKey));
            CollectionAssert.AreEqual(firstKeyRsaOaep, provider.UnwrapKey(firstUri, KeyEncryptionKeyAlgorithm.RSA_OAEP, wrappedKey));
            firstKey.Verify(key => key.UnwrapKey("RSA-OAEP", It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None), Times.Once);
        }

        [TestMethod]
        public void UnknownAlgorithmFailsWithoutChoosingADefault()
        {
            Assert.ThrowsException<ArgumentException>(() => EncryptionKeyStoreProviderImpl.ParseWrapAlgorithm("unknown"));
        }

        [DataTestMethod]
        [DataRow(null, "RSA-OAEP")]
        [DataRow("", "RSA-OAEP")]
        [DataRow("RSA-OAEP-256", "RSA-OAEP-256")]
        [DataRow("A256KW", "A256KW")]
        [DataRow("unknown", null)]
        public async Task DecryptUsesStoredWrapAlgorithmOrLegacyRsaWhenMissing(string storedAlgorithm, string expectedAlgorithm)
        {
            const string property = "secret";
            const string keyUri = "https://example.vault.azure.net/keys/test/version";
            const string dataKeyId = "data-key";
            byte[] plaintextKey = new byte[32];
            JObject metadata = new JObject { ["type"] = "test", ["name"] = "test", ["value"] = keyUri };
            if (storedAlgorithm != null)
            {
                metadata["algorithm"] = storedAlgorithm;
            }

            ClientEncryptionKeyProperties properties = new ClientEncryptionKeyProperties(
                dataKeyId, DataEncryptionAlgorithm.AeadAes256CbcHmacSha256, new byte[] { 1 }, metadata.ToObject<EncryptionKeyWrapMetadata>());
            ClientEncryptionKeyResponse keyResponse = Mock.Of<ClientEncryptionKeyResponse>(value => value.Resource == properties);
            Mock<ClientEncryptionKey> clientEncryptionKey = new Mock<ClientEncryptionKey>();
            clientEncryptionKey.Setup(value => value.ReadAsync(It.IsAny<RequestOptions>(), CancellationToken.None)).ReturnsAsync(keyResponse);

            Mock<IKeyEncryptionKey> key = new Mock<IKeyEncryptionKey>(MockBehavior.Strict);
            if (expectedAlgorithm != null)
            {
                key.Setup(value => value.UnwrapKey(expectedAlgorithm, It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None)).Returns(plaintextKey);
            }

            IKeyEncryptionKeyResolver resolver = Mock.Of<IKeyEncryptionKeyResolver>(value => value.Resolve(keyUri, CancellationToken.None) == key.Object);
            using CosmosClient client = new CosmosClient("https://localhost:8081", Convert.ToBase64String(new byte[64]))
                .WithEncryption(resolver, "test");
            Mock<Database> database = new Mock<Database>();
            database.SetupGet(value => value.Client).Returns(client);
            database.Setup(value => value.GetClientEncryptionKey(dataKeyId)).Returns(clientEncryptionKey.Object);
            Container container = Mock.Of<Container>(value => value.Database == database.Object);
            EncryptionSettingForProperty setting = new EncryptionSettingForProperty(
                dataKeyId, EncryptionType.Randomized, new EncryptionContainer(container, (EncryptionCosmosClient)client), "dbRid");
            EncryptionSettings settings = new EncryptionSettings("rid", new List<string> { "/id" });
            settings.SetEncryptionSettingForProperty(property, setting);

            AeadAes256CbcHmac256EncryptionAlgorithm writer = new AeadAes256CbcHmac256EncryptionAlgorithm(
                new PlaintextDataEncryptionKey(dataKeyId, plaintextKey), EncryptionType.Randomized);
            EncryptionSettings writerSettings = TestCryptoHelpers.CreateSettingsWithInjected(property, EncryptionType.Randomized, writer);
            JObject document = new JObject { [property] = "original" };
            await EncryptionProcessor.EncryptJTokenAsync(document[property], writerSettings.GetEncryptionSettingForProperty(property), false, CancellationToken.None);

            if (expectedAlgorithm == null)
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => EncryptionProcessor.DecryptAsync(document, settings, CancellationToken.None));
                return;
            }

            (JObject decrypted, _) = await EncryptionProcessor.DecryptAsync(document, settings, CancellationToken.None);
            Assert.AreEqual("original", decrypted.Value<string>(property));
            key.Verify(value => value.UnwrapKey(expectedAlgorithm, It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None), Times.Once);

            if (string.IsNullOrEmpty(storedAlgorithm))
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => setting.BuildEncryptionAlgorithmForSettingAsync(allowMissingWrapAlgorithm: false, cancellationToken: CancellationToken.None));
            }
        }
    }
}
