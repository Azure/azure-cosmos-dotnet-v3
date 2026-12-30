// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    internal static class EncryptionFormatVersion
    {
        public const int AeAes = 2;
        public const int Mde = 3;

        // MDE with the type marker also encrypted, so it is covered by the cipher text authentication tag.
        public const int MdeAuthenticatedTypeMarker = 4;
    }
}
