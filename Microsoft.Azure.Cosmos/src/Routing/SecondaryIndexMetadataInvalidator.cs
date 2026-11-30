//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Common
{
    using System;

    internal sealed class SecondaryIndexMetadataInvalidator
    {
        // The GSI metadata cache is created after the collection cache, so use a no-op target until it registers.
        private ISecondaryIndexMetadataInvalidationTarget target = NoOpImpl.Instance;

        public bool HasTarget => !ReferenceEquals(this.target, NoOpImpl.Instance);

        public void Register(ISecondaryIndexMetadataInvalidationTarget target)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            this.target = target;
        }

        public void Invalidate(string sourceCollectionRid)
        {
            if (sourceCollectionRid == null)
            {
                throw new ArgumentNullException(nameof(sourceCollectionRid));
            }

            this.target.Invalidate(sourceCollectionRid);
        }

        private sealed class NoOpImpl : ISecondaryIndexMetadataInvalidationTarget
        {
            public static readonly NoOpImpl Instance = new NoOpImpl();

            private NoOpImpl()
            {
            }

            public void Invalidate(string sourceCollectionRid)
            {
            }
        }
    }
}
