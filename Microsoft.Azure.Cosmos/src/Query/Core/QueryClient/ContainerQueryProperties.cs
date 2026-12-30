//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.QueryClient
{
    using System;
    using System.Collections.Generic;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;

    internal readonly struct ContainerQueryProperties
    {
        public ContainerQueryProperties(
            string resourceId,
            string etag,
            IReadOnlyList<Range<string>> effectivePartitionKeyRanges,
            PartitionKeyDefinition partitionKeyDefinition,
            Cosmos.VectorEmbeddingPolicy vectorEmbeddingPolicy,
            Cosmos.GeospatialType geospatialType,
            bool useLengthAwareRangeComparer,
            IEnumerable<ISecondaryIndexMetadata> globalSecondaryIndexes,
            SecondaryIndexQueryPlan secondaryIndexQueryPlan = null)
        {
            this.ResourceId = resourceId;
            this.ETag = etag;
            this.EffectiveRangesForPartitionKey = effectivePartitionKeyRanges;
            this.PartitionKeyDefinition = partitionKeyDefinition;
            this.VectorEmbeddingPolicy = vectorEmbeddingPolicy;
            this.GeospatialType = geospatialType;
            this.UseLengthAwareRangeComparer = useLengthAwareRangeComparer;
            this.GlobalSecondaryIndexes = globalSecondaryIndexes ?? throw new ArgumentNullException(nameof(globalSecondaryIndexes));
            this.SecondaryIndexQueryPlan = secondaryIndexQueryPlan;
        }

        public string ResourceId { get; }

        public string ETag { get; }

        //A PartitionKey has one range when it is a full PartitionKey value.
        //It can span many  it is a prefix PartitionKey for a sub-partitioned container.
        public IReadOnlyList<Range<string>> EffectiveRangesForPartitionKey { get; }

        public PartitionKeyDefinition PartitionKeyDefinition { get; }

        public Cosmos.VectorEmbeddingPolicy VectorEmbeddingPolicy { get; }

        public Cosmos.GeospatialType GeospatialType { get; }

        public bool UseLengthAwareRangeComparer { get; }

        public IEnumerable<ISecondaryIndexMetadata> GlobalSecondaryIndexes { get; }

        public SecondaryIndexQueryPlan SecondaryIndexQueryPlan { get; }

        public ContainerQueryProperties WithSecondaryIndexQueryPlan(SecondaryIndexQueryPlan secondaryIndexQueryPlan)
        {
            return new ContainerQueryProperties(
                this.ResourceId,
                this.ETag,
                this.EffectiveRangesForPartitionKey,
                this.PartitionKeyDefinition,
                this.VectorEmbeddingPolicy,
                this.GeospatialType,
                this.UseLengthAwareRangeComparer,
                this.GlobalSecondaryIndexes,
                secondaryIndexQueryPlan);
        }
    }
}