//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Threading;
    using global::Azure.Core.Cryptography;
    using Microsoft.Data.Encryption.Cryptography;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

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
        public void UnknownAlgorithmFailsWithoutChoosingADefault()
        {
            Assert.ThrowsException<ArgumentException>(() => EncryptionKeyStoreProviderImpl.ParseWrapAlgorithm("unknown"));
        }
    }
}
