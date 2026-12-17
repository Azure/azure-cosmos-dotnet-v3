//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if PREVIEW
namespace Microsoft.Azure.Cosmos.Performance.Tests.Benchmarks
{
    using System;
    using System.Threading.Tasks;
    using BenchmarkDotNet.Attributes;

    [MemoryDiagnoser]
    public class FeedRangeOwnershipBatchBenchmark
    {
        private FeedRangeOwnershipBenchmark workload;

        [Params(100, 4000)]
        public int RangeCount { get; set; }

        [Params("First", "Middle", "Last", "Missing")]
        public string Position { get; set; }

        [Params("Sorted", "Shuffled", "Reversed")]
        public string RangeOrder { get; set; }

        [Params(1, 10, 100)]
        public int Lookups { get; set; }

        [GlobalSetup]
        public void Setup() => this.SetupAsync().GetAwaiter().GetResult();

        private async Task SetupAsync()
        {
            this.workload = new FeedRangeOwnershipBenchmark
            {
                RangeCount = this.RangeCount,
                Position = this.Position,
                RangeOrder = this.RangeOrder,
            };
            await this.workload.SetupAsync();
            if (!object.ReferenceEquals(this.workload.ExpectedOwner, await this.ContainmentScanLookups()) ||
                !object.ReferenceEquals(this.workload.ExpectedOwner, await this.CreateContextOnceThenLookups()))
            {
                throw new InvalidOperationException("Benchmark ranges do not have the expected owner.");
            }
        }

        [GlobalCleanup]
        public void Cleanup() => this.workload.Cleanup();

        [Benchmark(Baseline = true)]
        public async Task<FeedRange> ContainmentScanLookups()
        {
            FeedRange result = null;
            for (int i = 0; i < this.Lookups; i++)
            {
                result = await this.workload.ContainmentScan();
            }

            return result;
        }

        [Benchmark]
        public async Task<FeedRange> CreateContextOnceThenLookups()
        {
            FeedRangeOwnershipContext context = await this.workload.CreateContext(this.workload.Input);
            FeedRange result = null;
            for (int i = 0; i < this.Lookups; i++)
            {
                result = this.workload.LookupContext(context);
            }

            return result;
        }
    }
}
#endif
