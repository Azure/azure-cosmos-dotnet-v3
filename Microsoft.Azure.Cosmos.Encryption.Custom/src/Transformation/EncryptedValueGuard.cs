// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.Transformation
{
    using System;
#if NET8_0_OR_GREATER
    using System.Text.Json;
#endif
    using Microsoft.Data.Encryption.Cryptography.Serializers;

    /// <summary>
    /// Shared validation applied by every MDE decrypt path to encrypted property values.
    /// </summary>
    internal static class EncryptedValueGuard
    {
        // Widths come from the serializers that produce the plaintext, e.g. SqlBitSerializer does not emit sizeof(bool).
        private static readonly int LongLength = new SqlBigIntSerializer().Serialize(0L).Length;
        private static readonly int DoubleLength = new SqlFloatSerializer().Serialize(0d).Length;
        private static readonly int BooleanLength = new SqlBitSerializer().Serialize(true).Length;

        internal static bool UsesAuthenticatedTypeMarker(int encryptionFormatVersion)
        {
            return encryptionFormatVersion == EncryptionFormatVersion.MdeAuthenticatedTypeMarker;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Strict JSON reader options; depth matches the Cosmos DB document nesting limit.
        /// </summary>
        internal static readonly JsonReaderOptions DocumentReaderOptions = new () { MaxDepth = 128 };

#endif
        internal static int GetWriteFormatVersion(EncryptionOptions encryptionOptions)
        {
            return encryptionOptions.UseAuthenticatedTypeMarkers
                ? EncryptionFormatVersion.MdeAuthenticatedTypeMarker
                : EncryptionFormatVersion.Mde;
        }

        internal static TypeMarker GetTypeMarker(ReadOnlySpan<byte> cipherTextWithTypeMarker, string path)
        {
            if (cipherTextWithTypeMarker.Length < 2)
            {
                throw InvalidValue(path, "cipher text is too short");
            }

            TypeMarker typeMarker = (TypeMarker)cipherTextWithTypeMarker[0];
            switch (typeMarker)
            {
                case TypeMarker.String:
                case TypeMarker.Double:
                case TypeMarker.Long:
                case TypeMarker.Boolean:
                case TypeMarker.Array:
                case TypeMarker.Object:
                    return typeMarker;
                default:
                    throw InvalidValue(path, "unsupported type marker");
            }
        }

        /// <summary>
        /// Returns the offset of the serialized value within the decrypted bytes, verifying the inner type marker when the format authenticates it.
        /// </summary>
        internal static int GetPlainTextOffset(TypeMarker typeMarker, ReadOnlySpan<byte> plainText, int encryptionFormatVersion, string path)
        {
            if (!UsesAuthenticatedTypeMarker(encryptionFormatVersion))
            {
                return 0;
            }

            if (plainText.IsEmpty || plainText[0] != (byte)typeMarker)
            {
                throw InvalidValue(path, "type marker mismatch");
            }

            return 1;
        }

        /// <summary>
        /// Ensures fixed-width scalar payloads have exactly the serialized width for their type marker.
        /// </summary>
        internal static void ValidateScalarLength(TypeMarker typeMarker, int length, string path)
        {
            int expected = typeMarker switch
            {
                TypeMarker.Long => LongLength,
                TypeMarker.Double => DoubleLength,
                TypeMarker.Boolean => BooleanLength,
                _ => -1,
            };

            if (expected != -1 && length != expected)
            {
                throw InvalidValue(path, "decrypted value length does not match its type marker");
            }
        }

        internal static (byte[] buffer, int length) PrependTypeMarker(TypeMarker typeMarker, byte[] plainText, int plainTextLength, ArrayPoolManager arrayPoolManager)
        {
            int length = checked(plainTextLength + 1);
            byte[] buffer = arrayPoolManager.Rent(length);
            buffer[0] = (byte)typeMarker;
            Buffer.BlockCopy(plainText, 0, buffer, 1, plainTextLength);
            return (buffer, length);
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Ensures an Array/Object payload is exactly one JSON value of the matching kind.
        /// </summary>
        internal static void ValidateJsonContainer(TypeMarker typeMarker, ReadOnlySpan<byte> utf8Json, string path)
        {
            JsonTokenType expected = typeMarker == TypeMarker.Array ? JsonTokenType.StartArray : JsonTokenType.StartObject;
            try
            {
                Utf8JsonReader reader = new (utf8Json, DocumentReaderOptions);
                if (!reader.Read() || reader.TokenType != expected)
                {
                    throw InvalidValue(path, "decrypted value does not match its type marker");
                }

                reader.Skip();
                if (reader.Read())
                {
                    throw InvalidValue(path, "decrypted value has unexpected trailing content");
                }
            }
            catch (JsonException ex)
            {
                throw InvalidValue(path, "decrypted value is not valid JSON", ex);
            }
        }
#endif

        internal static InvalidOperationException InvalidValue(string path, string reason, Exception innerException = null)
        {
            return new InvalidOperationException($"Invalid encrypted value for property '{path}': {reason}.", innerException);
        }
    }
}
