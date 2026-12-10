//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if PREVIEW
#nullable enable
namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Threading;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;

    /// <summary>
    /// A reusable snapshot of feed ranges and partition-key metadata.
    /// </summary>
    /// <remarks>
    /// Create with <see cref="Container.CreateFeedRangeOwnershipContextAsync"/> and pass to
    /// <see cref="Container.TryGetFeedRangeForPartitionKey"/> on the creating container instance.
    /// Recreate after assignment or metadata changes; contexts do not refresh automatically.
    /// </remarks>
    public sealed class FeedRangeOwnershipContext
    {
        private readonly ContainerCore container;
        private readonly ContainerCore.FeedRangeEpkIndex index;
        private readonly PartitionKeyDefinition partitionKeyDefinition;
        private readonly PartitionKeyInternal nonePartitionKey;

        internal FeedRangeOwnershipContext(
            ContainerCore container,
            ContainerCore.FeedRangeEpkIndex index,
            PartitionKeyDefinition partitionKeyDefinition,
            PartitionKeyInternal nonePartitionKey)
        {
            this.container = container;
            this.index = index;
            this.partitionKeyDefinition = new PartitionKeyDefinition
            {
                Kind = partitionKeyDefinition.Kind,
                Version = partitionKeyDefinition.Version,
                IsSystemKey = partitionKeyDefinition.IsSystemKey,
                Paths = new Collection<string>(new List<string>(partitionKeyDefinition.Paths)),
            };
            // Kind initializes a lazy field; publish only fully initialized lookup metadata.
            _ = this.partitionKeyDefinition.Kind;
            this.nonePartitionKey = nonePartitionKey;
        }

        internal FeedRange? TryGetFeedRange(
            ContainerCore container,
            PartitionKey partitionKey,
            CancellationToken cancellationToken)
        {
            if (!object.ReferenceEquals(this.container, container))
            {
                throw new ArgumentException("The context must be used with the container instance that created it.", "context");
            }

            cancellationToken.ThrowIfCancellationRequested();
            PartitionKeyInternal internalKey = partitionKey.IsNone
                ? this.nonePartitionKey
                : partitionKey.InternalKey ?? PartitionKey.Null.InternalKey;

            // Empty is the complete missing-key representation for legacy, unpartitioned containers.
            if (!(partitionKey.IsNone && internalKey.Equals(PartitionKeyInternal.Empty)) &&
                internalKey.Components.Count != this.partitionKeyDefinition.Paths.Count)
            {
                throw new ArgumentException("The partition key must specify every component of the container's partition key.", nameof(partitionKey));
            }

            string effectivePartitionKey = internalKey.GetEffectivePartitionKeyString(this.partitionKeyDefinition);
            cancellationToken.ThrowIfCancellationRequested();
            return this.index.TryGetFeedRange(effectivePartitionKey);
        }
    }
}
#endif
