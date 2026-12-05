# Encryption.Custom compatibility matrix

The `net8.0` Encryption.Custom emulator tests build two isolated workers:

- `Released` references the exact public package `Microsoft.Azure.Cosmos.Encryption.Custom` `1.0.0-preview07`.
- `Current` references the Encryption.Custom project in this repository.

`CrossVersionCompatibilityTests` runs both workers against one temporary emulator database with one shared key container and one shared item container. Role-scoped DEK and document IDs keep writes isolated while verifying that each worker can consume the other worker's key metadata and ciphertext. The matrix checks hardened payload fidelity, raw ciphertext metadata, point/query/read-feed behavior, processor selection on supported Stream paths, exact worker identity, and strict structured results.

Processor evidence is captured separately for writes, typed reads, and stream reads. A Stream request is recorded independently from the processor that completed the read. The Current worker allows Newtonsoft as a fallback for filtered queries but requires Stream when requested for MDE point and read-feed operations.

This test-only change targets `main`. For runtime validation, compose it with the feed processor spans (`c1d68748224bfae2b40f5e9b056eb77c3c128c6e`) and a verified integration of the focused [item/feed](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6108) change (`c7deb008d413395f4ee9a23dadd836d47740b834`), including its migration and preview prerequisites. Record the exact integrated item/feed commit before running the matrix. Item/feed supplies buffering and per-document legacy handling; the spans report which page processor ran without changing that routing.

The workers are built automatically by `Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.csproj` and are registered in `Microsoft.Azure.Cosmos.sln` under `Encryption.Custom`. Their solution configuration mappings match the emulator tests so that Release solution builds produce the Release worker paths recorded in `CompatMatrix.Workers.txt`. No local package feed, custom NuGet configuration, or standalone launcher is required. The emulator account key is supplied to child processes through the `COSMOS_COMPAT_MATRIX_KEY` environment variable rather than command-line arguments.

Before running the matrix, verify that the configured endpoint is an isolated local emulator. The workers use the emulator test project's configured endpoint; the harness does not establish that it is local. Building the project only compiles the workers and does not verify compatibility.

```powershell
dotnet test ..\EmulatorTests\Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.csproj `
  -f net8.0 `
  --filter "FullyQualifiedName~CrossVersionCompatibilityTests"
```
