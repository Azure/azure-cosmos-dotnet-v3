//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using System;
    using System.Linq;

    [TestClass]
    public class AeadAes256CbcHmac256AlgorithmTests
    {
        private static readonly byte[] RootKey = new byte[32];

        private static AeadAes256CbcHmac256EncryptionKey key;
        private static AeadAes256CbcHmac256Algorithm algorithm;

        [ClassInitialize]
        public static void ClassInitialize(TestContext testContext)
        {
            _ = testContext;

            AeadAes256CbcHmac256AlgorithmTests.key = new AeadAes256CbcHmac256EncryptionKey(RootKey, "AEAes256CbcHmacSha256Randomized");
            AeadAes256CbcHmac256AlgorithmTests.algorithm = new AeadAes256CbcHmac256Algorithm(AeadAes256CbcHmac256AlgorithmTests.key, EncryptionType.Randomized, algorithmVersion: 1);
        }

        [TestMethod]
        public void EncryptUsingBufferDecryptsSuccessfully()
        {
            byte[] plainTextBytes = new byte[4] { 0, 1, 2, 3 } ;

            int cipherTextLength = algorithm.GetEncryptByteCount(plainTextBytes.Length);
            byte[] cipherTextBytes = new byte[cipherTextLength];

            int encrypted = algorithm.EncryptData(plainTextBytes, 0, plainTextBytes.Length, cipherTextBytes, 0);
            Assert.AreEqual(encrypted, cipherTextLength);

            byte[] decrypted = algorithm.DecryptData(cipherTextBytes);

            Assert.IsTrue(plainTextBytes.SequenceEqual(decrypted));
        }

        [TestMethod]
        public void DecryptUsingBufferWithOffsets_VerifiesTagBeforeWritingOutput()
        {
            const int cipherTextOffset = 3;
            const int outputOffset = 2;
            const byte sentinel = 0xA5;
            byte[] plainTextBytes = new byte[4] { 0, 1, 2, 3 };
            byte[] encrypted = algorithm.EncryptData(plainTextBytes);
            byte[] input = Enumerable.Repeat(sentinel, cipherTextOffset + encrypted.Length + 1).ToArray();
            encrypted.CopyTo(input, cipherTextOffset);

            int plainTextMaxLength = algorithm.GetDecryptByteCount(encrypted.Length);
            byte[] untouchedOutput = Enumerable.Repeat(sentinel, outputOffset + plainTextMaxLength + 1).ToArray();
            byte[] decrypted = (byte[])untouchedOutput.Clone();

            int decryptedBytes = algorithm.DecryptData(input, cipherTextOffset, encrypted.Length, decrypted, outputOffset);

            Assert.AreEqual(plainTextBytes.Length, decryptedBytes);
            byte[] expected = (byte[])untouchedOutput.Clone();
            plainTextBytes.CopyTo(expected, outputOffset);
            CollectionAssert.AreEqual(expected, decrypted);

            input[cipherTextOffset + 1] ^= 0xFF; // The authentication tag follows the version byte.
            Array.Fill(decrypted, sentinel);

            ArgumentException exception = Assert.ThrowsException<ArgumentException>(
                () => algorithm.DecryptData(input, cipherTextOffset, encrypted.Length, decrypted, outputOffset));
            StringAssert.Contains(exception.Message, "authentication tag");
            CollectionAssert.AreEqual(untouchedOutput, decrypted);
        }

        [TestMethod]
        public void DecryptData_TamperedAuthenticationTag_RejectedAtEveryBytePosition()
        {
            byte[] plainText = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            byte[] cipher = algorithm.EncryptData(plainText);

            // Cipher layout: [version:1][authTag:32][iv:16][ciphertext].
            const int tagOffset = 1;
            const int tagLength = 32;

            for (int i = 0; i < tagLength; i++)
            {
                byte[] tampered = (byte[])cipher.Clone();
                tampered[tagOffset + i] ^= 0xFF;

                ArgumentException ex = Assert.ThrowsException<ArgumentException>(
                    () => algorithm.DecryptData(tampered),
                    $"A flipped authentication-tag byte at position {i} must be rejected.");
                StringAssert.Contains(ex.Message, "authentication tag");
            }
        }

        [TestMethod]
        public void DecryptData_TamperedCipherText_Rejected()
        {
            byte[] plainText = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            byte[] cipher = algorithm.EncryptData(plainText);

            byte[] tampered = (byte[])cipher.Clone();
            tampered[tampered.Length - 1] ^= 0xFF;

            Assert.ThrowsException<ArgumentException>(() => algorithm.DecryptData(tampered));
        }
    }
}
