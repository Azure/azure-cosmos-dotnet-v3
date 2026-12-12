//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Common
{
    internal sealed class NoOpSecondaryIndexMetadataInvalidationTarget : ISecondaryIndexMetadataInvalidationTarget
    {
        public static readonly NoOpSecondaryIndexMetadataInvalidationTarget Instance = new NoOpSecondaryIndexMetadataInvalidationTarget();

        private NoOpSecondaryIndexMetadataInvalidationTarget()
        {
        }

        public void Invalidate(string sourceCollectionRid)
        {
        }
    }
}
