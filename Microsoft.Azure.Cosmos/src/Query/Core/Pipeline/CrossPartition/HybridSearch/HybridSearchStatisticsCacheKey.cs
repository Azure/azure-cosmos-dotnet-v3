//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.Pipeline.CrossPartition.HybridSearch
{
    using System;
    using System.Collections.Generic;

    // Identifies one cached scalar statistic.
    internal sealed class HybridSearchStatisticsCacheKey : IEquatable<HybridSearchStatisticsCacheKey>
    {
        private readonly string containerResourceId;
        private readonly string containerETag;
        private readonly KeyKind kind;
        private readonly IReadOnlyList<string> path;
        private readonly string term;
        private readonly int? distance;
        private readonly StatisticsTargetRanges statisticsTargetRanges;
        private readonly int hashCode;

        public static HybridSearchStatisticsCacheKey CreateTotalDocumentCount(string containerResourceId, string containerETag)
        {
            return CreateTotalDocumentCount(containerResourceId, containerETag, null);
        }

        public static HybridSearchStatisticsCacheKey CreateTotalDocumentCount(
            string containerResourceId,
            string containerETag,
            StatisticsTargetRanges statisticsTargetRanges)
        {
            return new HybridSearchStatisticsCacheKey(
                containerResourceId ?? throw new ArgumentNullException(nameof(containerResourceId)),
                containerETag ?? throw new ArgumentNullException(nameof(containerETag)),
                KeyKind.TotalDocumentCount,
                null,
                null,
                null,
                statisticsTargetRanges);
        }

        public static HybridSearchStatisticsCacheKey CreateDocumentPathWordCount(
            string containerResourceId,
            string containerETag,
            IReadOnlyList<string> path)
        {
            return CreateDocumentPathWordCount(containerResourceId, containerETag, path, null);
        }

        public static HybridSearchStatisticsCacheKey CreateDocumentPathWordCount(
            string containerResourceId,
            string containerETag,
            IReadOnlyList<string> path,
            StatisticsTargetRanges statisticsTargetRanges)
        {
            return new HybridSearchStatisticsCacheKey(
                containerResourceId ?? throw new ArgumentNullException(nameof(containerResourceId)),
                containerETag ?? throw new ArgumentNullException(nameof(containerETag)),
                KeyKind.DocumentPathWordCount,
                path ?? throw new ArgumentNullException(nameof(path)),
                null,
                null,
                statisticsTargetRanges);
        }

        public static HybridSearchStatisticsCacheKey CreateDocumentPathTermHitCount(
            string containerResourceId,
            string containerETag,
            IReadOnlyList<string> path,
            string term,
            int? distance)
        {
            return CreateDocumentPathTermHitCount(containerResourceId, containerETag, path, term, distance, null);
        }

        public static HybridSearchStatisticsCacheKey CreateDocumentPathTermHitCount(
            string containerResourceId,
            string containerETag,
            IReadOnlyList<string> path,
            string term,
            int? distance,
            StatisticsTargetRanges statisticsTargetRanges)
        {
            return new HybridSearchStatisticsCacheKey(
                containerResourceId ?? throw new ArgumentNullException(nameof(containerResourceId)),
                containerETag ?? throw new ArgumentNullException(nameof(containerETag)),
                KeyKind.DocumentPathTermHitCount,
                path ?? throw new ArgumentNullException(nameof(path)),
                term ?? throw new ArgumentNullException(nameof(term)),
                distance,
                statisticsTargetRanges);
        }

        private HybridSearchStatisticsCacheKey(
            string containerResourceId,
            string containerETag,
            KeyKind kind,
            IReadOnlyList<string> path,
            string term,
            int? distance,
            StatisticsTargetRanges statisticsTargetRanges)
        {
            HashCode hash = new ();
            hash.Add(containerResourceId);
            hash.Add(containerETag);
            hash.Add(kind);

            // The path is not copied: query plans are not mutated after they are created.
            if (path != null)
            {
                for (int index = 0; index < path.Count; index++)
                {
                    hash.Add(path[index]);
                }
            }

            hash.Add(term);
            hash.Add(distance);

            if (statisticsTargetRanges != null)
            {
                hash.Add(statisticsTargetRanges.GetHashCode());
            }

            this.containerResourceId = containerResourceId;
            this.containerETag = containerETag;
            this.kind = kind;
            this.path = path;
            this.term = term;
            this.distance = distance;
            this.statisticsTargetRanges = statisticsTargetRanges;
            this.hashCode = hash.ToHashCode();
        }

        public bool Equals(HybridSearchStatisticsCacheKey other)
        {
            if (other == null ||
                this.kind != other.kind ||
                this.distance != other.distance ||
                !string.Equals(this.containerResourceId, other.containerResourceId, StringComparison.Ordinal) ||
                !string.Equals(this.containerETag, other.containerETag, StringComparison.Ordinal) ||
                !string.Equals(this.term, other.term, StringComparison.Ordinal) ||
                !object.Equals(this.statisticsTargetRanges, other.statisticsTargetRanges))
            {
                return false;
            }

            if (this.path == null || other.path == null)
            {
                return this.path == other.path;
            }

            if (this.path.Count != other.path.Count)
            {
                return false;
            }

            for (int index = 0; index < this.path.Count; index++)
            {
                if (!string.Equals(this.path[index], other.path[index], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object obj) => obj is HybridSearchStatisticsCacheKey other && this.Equals(other);

        public override int GetHashCode() => this.hashCode;

        private enum KeyKind
        {
            TotalDocumentCount,
            DocumentPathWordCount,
            DocumentPathTermHitCount,
        }

        internal sealed class StatisticsTargetRanges : IEquatable<StatisticsTargetRanges>
        {
            private readonly (string Min, string Max, bool IsMinInclusive, bool IsMaxInclusive)[] ranges;
            private readonly int count;
            private readonly int hashCode;

            public StatisticsTargetRanges(IReadOnlyList<FeedRangeEpk> ranges)
            {
                if (ranges == null)
                {
                    throw new ArgumentNullException(nameof(ranges));
                }

                this.ranges = new (string Min, string Max, bool IsMinInclusive, bool IsMaxInclusive)[ranges.Count];
                for (int index = 0; index < ranges.Count; index++)
                {
                    FeedRangeEpk feedRange = ranges[index] ?? throw new ArgumentException("Ranges must not contain null elements.", nameof(ranges));
                    this.ranges[index] = (feedRange.Range.Min, feedRange.Range.Max, feedRange.Range.IsMinInclusive, feedRange.Range.IsMaxInclusive);
                }

                Array.Sort(this.ranges, (left, right) =>
                {
                    int comparison = string.CompareOrdinal(left.Min, right.Min);
                    if (comparison != 0)
                    {
                        return comparison;
                    }

                    comparison = string.CompareOrdinal(left.Max, right.Max);
                    if (comparison != 0)
                    {
                        return comparison;
                    }

                    comparison = left.IsMinInclusive.CompareTo(right.IsMinInclusive);
                    return comparison != 0 ? comparison : left.IsMaxInclusive.CompareTo(right.IsMaxInclusive);
                });

                // Validate before coalescing so overlaps and duplicates retain their exact identity.
                bool canCoalesce = true;
                for (int index = 0; index < this.ranges.Length; index++)
                {
                    (string min, string max, bool isMinInclusive, bool isMaxInclusive) = this.ranges[index];
                    if (!isMinInclusive || isMaxInclusive ||
                        string.CompareOrdinal(min, max) >= 0 ||
                        (index > 0 && string.CompareOrdinal(this.ranges[index - 1].Max, min) > 0))
                    {
                        canCoalesce = false;
                        break;
                    }
                }

                int count = this.ranges.Length;
                if (canCoalesce && count > 0)
                {
                    int last = 0;
                    for (int index = 1; index < this.ranges.Length; index++)
                    {
                        if (string.Equals(this.ranges[last].Max, this.ranges[index].Min, StringComparison.Ordinal))
                        {
                            this.ranges[last] = (this.ranges[last].Min, this.ranges[index].Max, true, false);
                        }
                        else
                        {
                            this.ranges[++last] = this.ranges[index];
                        }
                    }

                    count = last + 1;
                    Array.Clear(this.ranges, count, this.ranges.Length - count);
                }

                HashCode hash = new ();
                hash.Add(count);
                for (int index = 0; index < count; index++)
                {
                    hash.Add(this.ranges[index]);
                }

                this.count = count;
                this.hashCode = hash.ToHashCode();
            }

            public bool Equals(StatisticsTargetRanges other)
            {
                if (ReferenceEquals(this, other))
                {
                    return true;
                }

                if (other == null || this.count != other.count || this.hashCode != other.hashCode)
                {
                    return false;
                }

                for (int index = 0; index < this.count; index++)
                {
                    if (!this.ranges[index].Equals(other.ranges[index]))
                    {
                        return false;
                    }
                }

                return true;
            }

            public override bool Equals(object obj) => obj is StatisticsTargetRanges other && this.Equals(other);

            public override int GetHashCode() => this.hashCode;
        }
    }
}
