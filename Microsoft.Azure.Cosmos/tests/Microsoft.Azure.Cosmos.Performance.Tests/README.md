# Cosmos Performance Testing

The goal of this project is to provide a set of benchmarks to measure the performance of Cosmos SDK. The benchmarks are written using the BenchmarkDotNet. This project contains both end-to-end benchmarks and benchmarks using a mocked version of the Cosmos SDK to removed variablility from the network layer. 

## Running the benchmarks

To run all benchmarks for gates use the command:

```bash
dotnet run -c Release --framework net6.0 --allCategories=GateBenchmark -- -j Medium  -m  --BaselineValidation
```

To run a particular benchmark or set of benchmarks use the command:

```bash
dotnet run -c Release --framework net6.0 --allCategories=GateBenchmark -- -j Medium -f *SpecifyBenchmarkHere* -m --allStats --join
```

When doing this you can specify the name of the benchmark or benchmark class between the `*`s in the command above.

## Feed range ownership benchmarks

Preview-only fixtures for `CreateFeedRangeOwnershipContextAsync` and
`TryGetFeedRangeForPartitionKey`. Both use a mocked client, synthetic ranges
(100 or 4,000), First/Middle/Last/Missing owners, and Sorted/Shuffled/Reversed
inputs. From this directory, build Release preview and run the built DLL to
avoid Windows apphost path-length limits:

```powershell
dotnet build Microsoft.Azure.Cosmos.Performance.Tests.csproj -c Release -f net6.0 /p:IsPreview=true /p:OS=Windows
dotnet .\bin\Release\net6.0\Microsoft.Azure.Cosmos.Performance.Tests.dll --filter '*FeedRangeOwnership*' --inProcess --job Dry
```

Drop `--job Dry` and add `--warmupCount 3 --iterationCount 5 --launchCount 1`
for measurements. Dry runs only check correctness. Setup throws if a method
returns the wrong owner.

| Fixture | Method | Measures |
|---|---|---|
| `FeedRangeOwnershipBenchmark` | `ContainmentScan` (baseline) | Calling `IsFeedRangePartOfAsync` per range until one matches. |
| | `CreateContext` | Async factory: validation, ordering, metadata capture. |
| | `PreparedLookup` | Synchronous lookup with a context built in setup. |
| | `CreateContextAndLookup` | Factory plus one lookup. |
| `FeedRangeOwnershipBatchBenchmark` | `ContainmentScanLookups` (baseline) | `Lookups` (1/10/100) containment scans. |
| | `CreateContextOnceThenLookups` | One factory call, then `Lookups` synchronous lookups. |

Batch results are per batch: divide time and allocation by `Lookups` for
per-lookup values. Allocation is managed allocation per operation, not retained
memory. Results come from synthetic ranges, warmed mocked metadata and
in-process tooling; no live account or emulator is used.
