//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption
{
    using System;
    using global::Azure.Core.Cryptography;
    using Microsoft.Data.Encryption.Cryptography;

    /// <summary>
    /// The purpose/intention to introduce this class is to utilize the cache provide by the <see cref="EncryptionKeyStoreProvider"/> abstract class. This class basically
    /// redirects all the corresponding calls to <see cref="IKeyEncryptionKeyResolver"/> 's methods and thus allowing us
    /// to utilize the virtual method <see cref="EncryptionKeyStoreProvider.GetOrCreateDataEncryptionKey"/> to access the cache.
    ///
    /// Note: Since <see cref="EncryptionKeyStoreProvider.Sign"/> and <see cref="EncryptionKeyStoreProvider.Verify"/> methods are not exposed, <see cref="EncryptionKeyStoreProvider.GetOrCreateSignatureVerificationResult"/> is not supported either.
    ///
    /// <remark>
    /// The call hierarchy is as follows. Note, all core MDE API's used in internal cosmos encryption code are passed an EncryptionKeyStoreProviderImpl object.
    /// ProtectedDataEncryptionKey -> KeyEncryptionKey(containing EncryptionKeyStoreProviderImpl object) -> EncryptionKeyStoreProviderImpl.WrapKey -> this.keyEncryptionKeyResolver.WrapKey
    /// ProtectedDataEncryptionKey -> KeyEncryptionKey(containing EncryptionKeyStoreProviderImpl object) -> EncryptionKeyStoreProviderImpl.UnWrapKey -> this.keyEncryptionKeyResolver.UnwrapKey
    /// </remark>
    /// </summary>
    internal class EncryptionKeyStoreProviderImpl : EncryptionKeyStoreProvider
    {
        public const string RsaOaepWrapAlgorithm = "RSA-OAEP";
        public const string RsaOaep256WrapAlgorithm = "RSA-OAEP-256";
        public const string Aes256WrapAlgorithm = "A256KW";

        private readonly IKeyEncryptionKeyResolver keyEncryptionKeyResolver;

        public EncryptionKeyStoreProviderImpl(IKeyEncryptionKeyResolver keyEncryptionKeyResolver, string providerName)
        {
            this.keyEncryptionKeyResolver = keyEncryptionKeyResolver;
            this.ProviderName = providerName;
            this.DataEncryptionKeyCacheTimeToLive = TimeSpan.Zero;
        }

        public override string ProviderName { get; }

        public override byte[] UnwrapKey(string encryptionKeyId, KeyEncryptionKeyAlgorithm algorithm, byte[] encryptedKey)
        {
            // since we do not expose GetOrCreateDataEncryptionKey we first look up the cache.
            // Cache miss results in call to UnWrapCore which updates the cache after UnwrapKeyAsync is called.
            return this.GetOrCreateDataEncryptionKey($"{encryptionKeyId}|{algorithm}|{encryptedKey.ToHexString()}", UnWrapKeyCore);

            // delegate that is called by GetOrCreateDataEncryptionKey, which unwraps the key and updates the cache in case of cache miss.
            byte[] UnWrapKeyCore()
            {
                return this.keyEncryptionKeyResolver
                    .Resolve(encryptionKeyId)
                    .UnwrapKey(EncryptionKeyStoreProviderImpl.GetNameForKeyEncryptionKeyAlgorithm(algorithm), encryptedKey);
            }
        }

        public override byte[] WrapKey(string encryptionKeyId, KeyEncryptionKeyAlgorithm algorithm, byte[] key)
        {
            return this.keyEncryptionKeyResolver
                .Resolve(encryptionKeyId)
                .WrapKey(EncryptionKeyStoreProviderImpl.GetNameForKeyEncryptionKeyAlgorithm(algorithm), key);
        }

        /// <Remark>
        /// The public facing Cosmos Encryption library interface does not expose this method, hence not supported.
        /// </Remark>
        public override byte[] Sign(string encryptionKeyId, bool allowEnclaveComputations)
        {
            throw new NotSupportedException("The Sign operation is not supported.");
        }

        /// <Remark>
        /// The public facing Cosmos Encryption library interface does not expose this method, hence not supported.
        /// </Remark>
        public override bool Verify(string encryptionKeyId, bool allowEnclaveComputations, byte[] signature)
        {
            throw new NotSupportedException("The Verify operation is not supported.");
        }

        internal static KeyEncryptionKeyAlgorithm ParseWrapAlgorithm(string algorithm) => algorithm switch
        {
            RsaOaepWrapAlgorithm => KeyEncryptionKeyAlgorithm.RSA_OAEP,
            RsaOaep256WrapAlgorithm => KeyEncryptionKeyAlgorithm.RSA_OAEP_256,
            Aes256WrapAlgorithm => KeyEncryptionKeyAlgorithm.AES_256_KW,
            _ => throw new ArgumentException($"Invalid key wrap algorithm '{algorithm}' passed. Please refer to https://aka.ms/CosmosClientEncryption for more details."),
        };

        private static string GetNameForKeyEncryptionKeyAlgorithm(KeyEncryptionKeyAlgorithm algorithm) => algorithm switch
        {
            KeyEncryptionKeyAlgorithm.RSA_OAEP => RsaOaepWrapAlgorithm,
            KeyEncryptionKeyAlgorithm.RSA_OAEP_256 => RsaOaep256WrapAlgorithm,
            KeyEncryptionKeyAlgorithm.AES_256_KW => Aes256WrapAlgorithm,
            _ => throw new InvalidOperationException($"Unexpected algorithm {algorithm}"),
        };
    }
}
