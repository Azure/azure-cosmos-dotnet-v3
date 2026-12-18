// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
#if NET8_0_OR_GREATER
    using System.Text.Json;
#endif
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// Integrity requirements an <see cref="EncryptionContainer"/> applies to the documents it reads and writes.
    /// </summary>
    internal sealed class EncryptionIntegrityPolicy
    {
        internal static readonly EncryptionIntegrityPolicy Default = new (requireAuthenticatedTypeMarkers: false, Array.Empty<string>());

        internal static readonly EncryptionIntegrityPolicy AuthenticatedTypeMarkersRequired = new (requireAuthenticatedTypeMarkers: true, Array.Empty<string>());

#if NET8_0_OR_GREATER
        private static readonly JsonReaderOptions DocumentScanOptions = new () { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 128 };

#endif
        private readonly HashSet<string> requiredPropertyNames;

        private EncryptionIntegrityPolicy(bool requireAuthenticatedTypeMarkers, string[] requiredEncryptedPaths)
        {
            this.RequiresAuthenticatedTypeMarkers = requireAuthenticatedTypeMarkers;
            this.RequiredEncryptedPaths = requiredEncryptedPaths;
            this.requiredPropertyNames = new HashSet<string>(requiredEncryptedPaths.Select(p => p.Substring(1)), StringComparer.Ordinal);
        }

        internal bool RequiresAuthenticatedTypeMarkers { get; }

        /// <summary>
        /// Gets top-level paths (for example <c>/ssn</c>) whose non-null values must be listed as encrypted in every document read.
        /// </summary>
        internal IReadOnlyList<string> RequiredEncryptedPaths { get; }

        internal bool HasRequiredEncryptedPaths => this.RequiredEncryptedPaths.Count > 0;

        internal static EncryptionIntegrityPolicy Create(IEnumerable<string> requiredEncryptedPaths)
        {
            ArgumentValidation.ThrowIfNull(requiredEncryptedPaths, nameof(requiredEncryptedPaths));

            string[] paths = requiredEncryptedPaths.Distinct(StringComparer.Ordinal).ToArray();
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || path[0] != '/' || path.Length == 1 || path.IndexOf('/', 1) != -1
                    || string.Equals(path, "/id", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Invalid required encrypted path '{path ?? string.Empty}'. Paths must be top-level, for example '/property'.", nameof(requiredEncryptedPaths));
                }
            }

            return paths.Length == 0 ? AuthenticatedTypeMarkersRequired : new EncryptionIntegrityPolicy(requireAuthenticatedTypeMarkers: true, paths);
        }

        internal static EncryptionIntegrityPolicy OrDefault(EncryptionIntegrityPolicy policy)
        {
            return policy ?? Default;
        }

        internal void ValidateFormatVersion(int encryptionFormatVersion)
        {
            if (encryptionFormatVersion != EncryptionFormatVersion.Mde
                && encryptionFormatVersion != EncryptionFormatVersion.MdeAuthenticatedTypeMarker)
            {
                throw new NotSupportedException($"Unknown encryption format version: {encryptionFormatVersion}. Please upgrade your SDK to the latest version.");
            }

            if (encryptionFormatVersion != EncryptionFormatVersion.MdeAuthenticatedTypeMarker && this.RequiresAuthenticatedTypeMarkers)
            {
                throw new InvalidOperationException(
                    $"Encryption format version {encryptionFormatVersion} is not accepted because authenticated type markers are required on this container.");
            }
        }

        /// <summary>
        /// Rejects legacy (non-MDE) algorithms when authenticated type markers are required; they cannot provide them.
        /// </summary>
        internal void ValidateAlgorithm(string encryptionAlgorithm)
        {
            if (this.RequiresAuthenticatedTypeMarkers
                && !string.Equals(encryptionAlgorithm, CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Encryption algorithm '{encryptionAlgorithm}' is not accepted because authenticated type markers are required on this container.");
            }
        }

        /// <summary>
        /// Returns the options to use for a write, forcing authenticated type markers when they are required.
        /// </summary>
        internal EncryptionOptions ApplyToWrite(EncryptionOptions encryptionOptions)
        {
            if (!this.RequiresAuthenticatedTypeMarkers || encryptionOptions == null)
            {
                return encryptionOptions;
            }

            this.ValidateAlgorithm(encryptionOptions.EncryptionAlgorithm);
            if (encryptionOptions.UseAuthenticatedTypeMarkers)
            {
                return encryptionOptions;
            }

            return new EncryptionOptions
            {
                DataEncryptionKeyId = encryptionOptions.DataEncryptionKeyId,
                EncryptionAlgorithm = encryptionOptions.EncryptionAlgorithm,
                PathsToEncrypt = encryptionOptions.PathsToEncrypt,
                UseAuthenticatedTypeMarkers = true,
            };
        }

        /// <summary>
        /// Validates a Newtonsoft document before decryption; <paramref name="encryptedPaths"/> is null when the document has no encryption metadata.
        /// </summary>
        internal void ValidateRequiredPaths(JObject document, IEnumerable<string> encryptedPaths)
        {
            if (!this.HasRequiredEncryptedPaths)
            {
                return;
            }

            foreach (string path in this.GetUnlistedRequiredPaths(encryptedPaths))
            {
                if (document.TryGetValue(path.Substring(1), StringComparison.Ordinal, out JToken value) && value.Type != JTokenType.Null)
                {
                    throw RequiredPathNotEncrypted(path);
                }
            }
        }

        /// <summary>
        /// Returns the required paths that the document's encryption metadata does not list.
        /// </summary>
        internal IReadOnlyList<string> GetUnlistedRequiredPaths(IEnumerable<string> encryptedPaths)
        {
            if (!this.HasRequiredEncryptedPaths)
            {
                return Array.Empty<string>();
            }

            if (encryptedPaths == null)
            {
                return this.RequiredEncryptedPaths;
            }

            HashSet<string> listed = new (encryptedPaths, StringComparer.Ordinal);
            return this.RequiredEncryptedPaths.Where(p => !listed.Contains(p)).ToArray();
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Validates a raw JSON document that has no encryption metadata.
        /// </summary>
        internal void ValidateUnencryptedDocument(ReadOnlySpan<byte> utf8Json)
        {
            if (!this.HasRequiredEncryptedPaths)
            {
                return;
            }

            Utf8JsonReader reader = new (utf8Json, DocumentScanOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string name = reader.GetString();
                reader.Read();
                if (reader.TokenType != JsonTokenType.Null && this.requiredPropertyNames.Contains(name))
                {
                    throw RequiredPathNotEncrypted("/" + name);
                }

                reader.Skip();
            }
        }
#endif

        internal static InvalidOperationException RequiredPathNotEncrypted(string path)
        {
            return new InvalidOperationException($"Property '{path}' is required to be encrypted on this container but the document does not list it as encrypted.");
        }
    }
}
