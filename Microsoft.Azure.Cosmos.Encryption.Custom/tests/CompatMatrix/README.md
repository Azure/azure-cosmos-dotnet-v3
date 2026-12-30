# Encryption.Custom compatibility matrix

The `net8.0` Encryption.Custom emulator tests build two isolated workers:

- `Released` references the exact public package `Microsoft.Azure.Cosmos.Encryption.Custom` `1.0.0-preview07`.
- `Current` references the Encryption.Custom project in this repository.

`CrossVersionCompatibilityTests` runs both workers against one temporary emulator database with one shared key container and one shared item container. Role-scoped DEK and document IDs isolate writes while verifying that each worker can consume the other worker's key metadata and ciphertext. The matrix checks exact worker identity, ciphertext metadata, typed and stream point/query/feed reads, and JSON fidelity.

Incremental change-feed tests use separate logical partitions in another item container. They carry an opaque continuation from Preview 07 to Current and back, assert that typed and stream readers see the peer's next encrypted item without replay, and check decrypted values delivered to a stream change-feed processor callback. Current must actually use both JSON processors in separate cases. All-versions/deletes and change-feed processor lease migration are not covered.

On source that includes the [batch routing change](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6109), also set `COSMOS_RUN_COMPAT_BATCH=1` in the same process. This checks that one Current batch encrypts two creates with distinct operation-level JSON processors and that Preview 07 decrypts both through point reads and item read feeds. The ordinary change-feed run reports when this optional batch case was not run.

The Current worker checks the actual MDE processor separately for writes, typed reads, and stream reads. An explicit Newtonsoft request must use Newtonsoft. A Stream request must use Stream for point reads and unfiltered feeds; filtered queries may fall back to Newtonsoft.

Typed and stream queries check complete, duplicate-free results. For unfiltered item feeds, both APIs also require a page containing both peer encryption families and a separate one-item-page pass that resumes from returned continuation tokens until the full fixture is read. Stream checks cover escaped names and values, nested JSON, and exact numeric representations.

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

Building or running the offline infrastructure tests verifies the harness, including the JSON, page and processor checks against synthetic inputs. It does not verify emulator compatibility.

## Worker transport design

Keep the released package and current source in separate processes so version-specific types and dependencies cannot mix. The fork spike compared long-lived workers over stdio/NDJSON and loopback HTTP. It reported the same 42 console cells through either path and chose stdio: no Kestrel, listening ports or health polling, and it could expose individual cells in MSTest. HTTP only earns that cost if an independently callable shim is needed. A single-process AssemblyLoadContext loses the clean process boundary and needs reflective access to version-specific values; per-version containers add overhead without a demonstrated need. Long-lived stdio was a maintainability and test-granularity experiment, not a correctness prerequisite. The upstream matrix keeps process isolation with one invocation per worker action and aggregates named scenario results in its emulator test. Revisit long-lived workers or individually selectable cells only if we can show a need.

Build the Current worker from the source under test; do not use a fixed local preview package as evidence about HEAD. The spike recorded 24 failed and 21 passed when it packed its own historical source: the hardened Stream cases exposed a double-escape regression that a locally patched preview01 package masked. That is a historical negative control, not a result for the current upstream draft. Preserve the escaped plaintext fixture and strict version/assembly and processor checks. Only claim compatibility after an actual released-versus-source run on a verified isolated local emulator with the exact feed prerequisites; a build, skipped run or green lint is not runtime proof.

Source: [transport decision](https://github.com/adamnova/azure-cosmos-dotnet-v3/blob/09d4a1e47bb5cae9536883e00ed2806950198996/Microsoft.Azure.Cosmos.Encryption.Custom/tests/CompatMatrix.Server/EXPLORATION.md#L156-L174) and [source-built negative control](https://github.com/adamnova/azure-cosmos-dotnet-v3/blob/09d4a1e47bb5cae9536883e00ed2806950198996/Microsoft.Azure.Cosmos.Encryption.Custom/tests/CompatMatrix.Server/EXPLORATION.md#L203-L211).
