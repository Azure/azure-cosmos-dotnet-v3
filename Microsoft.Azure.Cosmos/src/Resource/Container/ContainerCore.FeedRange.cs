//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if PREVIEW
#nullable enable
namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Resource.CosmosExceptions;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;

    internal abstract partial class ContainerCore
    {
        public override Task<FeedRangeOwnershipContext> CreateFeedRangeOwnershipContextAsync(
            IReadOnlyList<FeedRange> feedRanges,
            CancellationToken cancellationToken = default)
        {
            return this.CreateFeedRangeOwnershipContextAsync(feedRanges, NoOpTrace.Singleton, cancellationToken);
        }

        internal async Task<FeedRangeOwnershipContext> CreateFeedRangeOwnershipContextAsync(
            IReadOnlyList<FeedRange> feedRanges,
            ITrace trace,
            CancellationToken cancellationToken)
        {
            FeedRangeEpkIndex index = FeedRangeEpkIndex.Create(
                feedRanges,
                this.ClientContext.ClientOptions.UseLengthAwareRangeComparer,
                cancellationToken);

            try
            {
                ContainerProperties properties = await this.GetCachedContainerPropertiesAsync(
                    forceRefresh: false,
                    trace,
                    cancellationToken);
                FeedRangeOwnershipContext context = new FeedRangeOwnershipContext(
                    this, index, properties.PartitionKey, properties.GetNoneValue());
                cancellationToken.ThrowIfCancellationRequested();
                return context;
            }
            catch (DocumentClientException exception)
            {
                throw CosmosExceptionFactory.Create(exception, trace);
            }
        }

        public override FeedRange? GetFeedRangeForPartitionKey(
            FeedRangeOwnershipContext context,
            PartitionKey partitionKey,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            try
            {
                return context.GetFeedRange(this, partitionKey, cancellationToken);
            }
            catch (DocumentClientException exception)
            {
                throw CosmosExceptionFactory.Create(exception, NoOpTrace.Singleton);
            }
        }
    }
}
#endif
