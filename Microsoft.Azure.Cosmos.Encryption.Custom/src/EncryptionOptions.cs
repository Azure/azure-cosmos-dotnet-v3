//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System.Collections.Generic;

    /// <summary>
    /// Options for encryption of data.
    /// </summary>
    public sealed class EncryptionOptions
    {
        /// <summary>
        /// Gets or sets identifier of the data encryption key to be used for encrypting the data in the request payload.
        /// The data encryption key must be suitable for use with the <see cref="EncryptionAlgorithm"/> provided.
        /// </summary>
        /// <remarks>
        /// The <see cref="Encryptor"/> configured on the client is used to retrieve the actual data encryption key.
        /// </remarks>
        public string DataEncryptionKeyId { get; set; }

        /// <summary>
        /// Gets or sets algorithm to be used for encrypting the data in the request payload.
        /// </summary>
        /// <remarks>
        /// Authenticated Encryption algorithm based on https://tools.ietf.org/html/draft-mcgrew-aead-aes-cbc-hmac-sha2-05
        /// is the only one supported and is represented by "AEAes256CbcHmacSha256Randomized" value.
        /// </remarks>
        public string EncryptionAlgorithm { get; set; }

        /// <summary>
        /// Gets or sets list of JSON paths to encrypt on the payload.
        /// Only top level paths are supported.
        /// Example of a path specification: /sensitive
        /// </summary>
        public IEnumerable<string> PathsToEncrypt { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the value type of each encrypted property is included in the
        /// authenticated encrypted payload. Defaults to <c>false</c>.
        /// </summary>
        /// <remarks>
        /// Only supported with the <see cref="CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized"/> algorithm.
        /// Documents written with this option can only be read by SDK versions that support it, so enable it only
        /// after all readers have been upgraded.
        /// The format version is stored in unauthenticated document metadata, so this option protects a reader only
        /// when that reader also uses <see cref="EncryptionContainerExtensions.RequireAuthenticatedTypeMarkers(Container)"/>;
        /// otherwise a document can be relabelled to the previous format and decode to an altered value.
        /// </remarks>
        public bool UseAuthenticatedTypeMarkers { get; set; }
    }
}