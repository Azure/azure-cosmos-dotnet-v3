# Encryption.Custom compatibility matrix

The `net8.0` Encryption.Custom emulator tests build two isolated workers:

- `Released` references the exact public package `Microsoft.Azure.Cosmos.Encryption.Custom` `1.0.0-preview07`.
- `Current` references the Encryption.Custom project in this repository.

`CrossVersionCompatibilityTests` runs both workers against one temporary emulator database with one shared key container and one shared item container. Role-scoped DEK and document IDs isolate writes while verifying that each worker can consume the other worker's key metadata and ciphertext. The matrix checks exact worker identity, ciphertext metadata, typed and stream point/query/feed reads, and JSON fidelity.

The Current worker checks the actual MDE processor separately for writes, typed reads, and stream reads. An explicit Newtonsoft request must use Newtonsoft. A Stream request must use Stream for point reads and unfiltered feeds; filtered queries may fall back to Newtonsoft.

Before running this layer, build the Current worker from a checkout that includes both [feed processor scopes](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6262) and the [focused item/feed change](https://github.com/adamnova/azure-cosmos-dotnet-v3/commit/ab86f492ec7d8facd1ac7dd31a566db8e1eef3d8) with its migration and Preview 07 prerequisites. The scopes report which processor ran. Item/feed keeps Stream selected for read-only or nonseekable pages and handles legacy AEAD documents within mixed pages. Record the exact integrated production revision with the test results.

The workers are built automatically by `Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.csproj` and are registered in `Microsoft.Azure.Cosmos.sln` under `Encryption.Custom`. Their solution configuration mappings match the emulator tests so that Release solution builds produce the Release worker paths recorded in `CompatMatrix.Workers.txt`. No local package feed, custom NuGet configuration, or standalone launcher is required. The emulator account key is supplied to child processes through the `COSMOS_COMPAT_MATRIX_KEY` environment variable rather than command-line arguments.

Before opting in, verify that you own the local emulator listening on the configured `GatewayEndpoint` and that `MasterKey` belongs to that emulator. Do not run against a shared or unknown listener. The harness requires a loopback HTTPS origin (it maps `localhost` to `127.0.0.1`) before launching either worker. The worker and cleanup clients reject requests outside that origin, disable proxying and redirects, and accept the emulator's certificate only for that origin. The loopback check does not establish the listener's identity.

The test is categorized as `Functional` and does not dispatch workers unless `COSMOS_RUN_COMPAT_MATRIX=1`. From this directory, run the focused test in a dedicated PowerShell process:

```powershell
$env:COSMOS_RUN_COMPAT_MATRIX = '1'
try {
    dotnet test ..\EmulatorTests\Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.csproj `
      -f net8.0 `
      --filter "FullyQualifiedName~CrossVersionCompatibilityTests"
} finally {
    Remove-Item Env:\COSMOS_RUN_COMPAT_MATRIX
}
```

Building or running the offline infrastructure tests verifies the harness, not emulator compatibility.
