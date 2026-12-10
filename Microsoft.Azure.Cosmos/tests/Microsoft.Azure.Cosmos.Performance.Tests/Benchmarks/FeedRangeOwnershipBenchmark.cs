//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if PREVIEW
namespace Microsoft.Azure.Cosmos.Performance.Tests.Benchmarks
{
    using System;
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using BenchmarkDotNet.Attributes;
    using Microsoft.Azure.Documents.Routing;

    [MemoryDiagnoser]
    public class FeedRangeOwnershipBenchmark
    {
        private CosmosClient client;
        private Container container;
        private IReadOnlyList<FeedRange> ranges;
        private PartitionKey partitionKey;
        private FeedRange logicalRange;
        private FeedRangeOwnershipContext context;

        internal IReadOnlyList<FeedRange> Input => this.ranges;

        internal FeedRange ExpectedOwner { get; private set; }

        [Params(100, 4000)]
        public int RangeCount { get; set; }

        [Params("First", "Middle", "Last", "Missing")]
        public string Position { get; set; }

        [Params("Sorted", "Shuffled", "Reversed")]
        public string RangeOrder { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            this.SetupAsync().GetAwaiter().GetResult();
        }

        internal async Task SetupAsync()
        {
            this.client = MockDocumentClient.CreateMockCosmosClient();
            this.container = this.client.GetContainer("myDB", "myColl");
            this.partitionKey = new PartitionKey("feed-range-ownership");
            this.logicalRange = FeedRange.FromPartitionKey(this.partitionKey);
            Documents.PartitionKeyDefinition definition = await ((ContainerInternal)this.container).GetPartitionKeyDefinitionAsync(default);
            string epk = this.partitionKey.InternalKey.GetEffectivePartitionKeyString(definition);
            int ownerIndex = this.Position switch
            {
                "First" => 0,
                "Middle" => this.RangeCount / 2,
                _ => this.RangeCount - 1,
            };

            List<FeedRange> generated = new List<FeedRange>(this.RangeCount);
            for (int i = 0; i < this.RangeCount; i++)
            {
                string min = i == 0 ? "" : (i <= ownerIndex ? i.ToString("X32") : epk + i.ToString("X8"));
                string max = i == this.RangeCount - 1 ? "FF" : (i < ownerIndex ? (i + 1).ToString("X32") : epk + (i + 1).ToString("X8"));
                generated.Add(new FeedRangeEpk(new Range<string>(min, max, true, false)));
            }

            if (this.Position == "Missing")
            {
                generated[ownerIndex] = new FeedRangeEpk(new Range<string>(epk + "00000001", "FF", true, false));
            }

            FeedRange expected = this.Position == "Missing" ? null : generated[ownerIndex];
            if (this.RangeOrder == "Shuffled")
            {
                Random random = new Random(42);
                for (int i = generated.Count - 1; i > 0; i--)
                {
                    int otherIndex = random.Next(i + 1);
                    (generated[i], generated[otherIndex]) = (generated[otherIndex], generated[i]);
                }

                // Keep scan depth constant when comparing sorted and shuffled inputs.
                if (expected != null)
                {
                    int shuffledOwnerIndex = generated.IndexOf(expected);
                    (generated[ownerIndex], generated[shuffledOwnerIndex]) = (generated[shuffledOwnerIndex], generated[ownerIndex]);
                }
            }
            else if (this.RangeOrder == "Reversed")
            {
                generated.Reverse();
            }

            this.ranges = generated;
            this.ExpectedOwner = expected;
            this.context = await this.CreateContext(this.ranges);
            if (!object.ReferenceEquals(expected, this.PreparedLookup()) ||
                !object.ReferenceEquals(expected, await this.CreateContextAndLookup()) ||
                !object.ReferenceEquals(expected, await this.ContainmentScan()))
            {
                throw new InvalidOperationException("Benchmark ranges do not have the expected owner.");
            }
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            this.client.Dispose();
        }

        [Benchmark(Baseline = true)]
        public async Task<FeedRange> ContainmentScan()
        {
            foreach (FeedRange range in this.ranges)
            {
                if (await this.container.IsFeedRangePartOfAsync(range, this.logicalRange))
                {
                    return range;
                }
            }

            return null;
        }

        [Benchmark]
        public Task<FeedRangeOwnershipContext> CreateContext() => this.CreateContext(this.ranges);

        [Benchmark]
        public async Task<FeedRange> CreateContextAndLookup()
        {
            FeedRangeOwnershipContext prepared = await this.CreateContext(this.ranges);
            return this.LookupContext(prepared);
        }

        [Benchmark]
        public FeedRange PreparedLookup() => this.LookupContext(this.context);

        internal Task<FeedRangeOwnershipContext> CreateContext(IReadOnlyList<FeedRange> input) =>
            this.container.CreateFeedRangeOwnershipContextAsync(input);

        internal FeedRange LookupContext(FeedRangeOwnershipContext prepared) =>
            this.container.TryGetFeedRangeForPartitionKey(prepared, this.partitionKey);
    }
}
#endif
