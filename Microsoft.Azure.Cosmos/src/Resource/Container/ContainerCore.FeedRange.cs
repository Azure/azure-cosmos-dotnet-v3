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
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;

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

        public override FeedRange? TryGetFeedRangeForPartitionKey(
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
                return context.TryGetFeedRange(this, partitionKey, cancellationToken);
            }
            catch (DocumentClientException exception)
            {
                throw CosmosExceptionFactory.Create(exception, NoOpTrace.Singleton);
            }
        }

        internal sealed class FeedRangeEpkIndex
        {
            private static readonly IComparer<(FeedRange? Original, Range<string> Range)> OrdinalEntryMinComparer = CreateEntryMinComparer(false);
            private static readonly IComparer<(FeedRange? Original, Range<string> Range)> LengthAwareEntryMinComparer = CreateEntryMinComparer(true);
            private readonly (FeedRange? Original, Range<string> Range)[] entries;
            private readonly IComparer<(FeedRange? Original, Range<string> Range)> entryMinComparer;
            private readonly IComparer<Range<string>> maxComparer;

            private FeedRangeEpkIndex(
                (FeedRange? Original, Range<string> Range)[] entries,
                IComparer<(FeedRange? Original, Range<string> Range)> entryMinComparer,
                IComparer<Range<string>> maxComparer)
            {
                this.entries = entries;
                this.entryMinComparer = entryMinComparer;
                this.maxComparer = maxComparer;
            }

            internal static FeedRangeEpkIndex Create(
                IReadOnlyList<FeedRange> feedRanges,
                bool useLengthAwareRangeComparer,
                CancellationToken cancellationToken)
            {
                if (feedRanges == null)
                {
                    throw new ArgumentNullException(nameof(feedRanges));
                }

                cancellationToken.ThrowIfCancellationRequested();
                (IComparer<Range<string>> minComparer, IComparer<Range<string>> maxComparer) =
                    RangeComparerProvider.GetComparers(useLengthAwareRangeComparer);
                IComparer<(FeedRange? Original, Range<string> Range)> entryMinComparer = useLengthAwareRangeComparer
                    ? LengthAwareEntryMinComparer
                    : OrdinalEntryMinComparer;
                (FeedRange? Original, Range<string> Range)[] entries = new (FeedRange?, Range<string>)[feedRanges.Count];
                Range<string> maximumBoundary = Range<string>.GetPointRange(PartitionKeyInternal.MaximumExclusiveEffectivePartitionKey);
                bool isSorted = true;

                for (int i = 0; i < entries.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FeedRange original = feedRanges[i];
                    if (original == null)
                    {
                        throw new ArgumentException("The list must contain only non-null effective partition key feed ranges.", nameof(feedRanges));
                    }

                    FeedRangeInternal converted;
                    try
                    {
                        converted = ConvertToFeedRangeInternal(original, nameof(feedRanges));
                    }
                    catch (Exception exception) when (
                        exception is ArgumentException ||
                        exception is InvalidCastException)
                    {
                        throw new ArgumentException("The list contains an invalid feed range representation.", nameof(feedRanges), exception);
                    }

                    if (converted is not FeedRangeEpk epk)
                    {
                        throw new ArgumentException("The list must contain only effective partition key feed ranges.", nameof(feedRanges));
                    }

                    Range<string> range = epk.Range;
                    if (range.Min == null
                        || range.Max == null
                        || !range.IsMinInclusive
                        || !IsEffectivePartitionKeyBoundary(range.Min)
                        || !IsEffectivePartitionKeyBoundary(range.Max))
                    {
                        throw new ArgumentException("The list contains an invalid effective partition key range.", nameof(feedRanges));
                    }

                    Range<string> maxPointRange = Range<string>.GetPointRange(range.Max);
                    if (minComparer.Compare(maxPointRange, maximumBoundary) > 0)
                    {
                        throw new ArgumentException("The list contains an invalid effective partition key range.", nameof(feedRanges));
                    }

                    int boundaryComparison = minComparer.Compare(range, maxPointRange);
                    if (boundaryComparison > 0 || (boundaryComparison == 0 && !range.IsMaxInclusive))
                    {
                        throw new ArgumentException("The list contains an empty or inverted effective partition key range.", nameof(feedRanges));
                    }

                    entries[i] = (original, range);

                    if (isSorted && i > 0 && minComparer.Compare(entries[i - 1].Range, entries[i].Range) > 0)
                    {
                        isSorted = false;
                    }
                }

                if (!isSorted)
                {
                    Array.Sort(entries, entryMinComparer);
                }

                ValidateNonOverlappingRanges(entries, maxComparer, cancellationToken);

                return new FeedRangeEpkIndex(entries, entryMinComparer, maxComparer);
            }

            private static IComparer<(FeedRange? Original, Range<string> Range)> CreateEntryMinComparer(bool lengthAware)
            {
                (IComparer<Range<string>> minComparer, _) = RangeComparerProvider.GetComparers(lengthAware);
                return Comparer<(FeedRange? Original, Range<string> Range)>.Create(
                    (left, right) => minComparer.Compare(left.Range, right.Range));
            }

            private static void ValidateNonOverlappingRanges(
                (FeedRange? Original, Range<string> Range)[] feedRanges,
                IComparer<Range<string>> maxComparer,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();

                for (int i = 1; i < feedRanges.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (maxComparer.Compare(feedRanges[i - 1].Range, Range<string>.GetPointRange(feedRanges[i].Range.Min)) >= 0)
                    {
                        throw new ArgumentException("The list must not contain overlapping or duplicate effective partition key ranges.", nameof(feedRanges));
                    }
                }
            }

            private static bool IsEffectivePartitionKeyBoundary(string boundary)
            {
                foreach (char character in boundary)
                {
                    if (!((character >= '0' && character <= '9') || (character >= 'A' && character <= 'F')))
                    {
                        return false;
                    }
                }

                return true;
            }

            internal FeedRange? TryGetFeedRange(string effectivePartitionKey)
            {
                if (effectivePartitionKey == null)
                {
                    throw new ArgumentNullException(nameof(effectivePartitionKey));
                }

                Range<string> point = Range<string>.GetPointRange(effectivePartitionKey);
                // The search comparer uses only boundaries, so the lookup key needs no original feed range.
                (FeedRange? Original, Range<string> Range) searchEntry = (null, point);
                int index = Array.BinarySearch(this.entries, searchEntry, this.entryMinComparer);
                if (index < 0)
                {
                    index = ~index - 1;
                }

                return index >= 0 && this.maxComparer.Compare(this.entries[index].Range, point) >= 0
                    ? this.entries[index].Original
                    : null;
            }
        }
    }
}
#endif
