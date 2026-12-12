# Fault Injection — Development & Maintenance Guide

This guide is for **contributors and maintainers** of the
`Microsoft.Azure.Cosmos.FaultInjection` library. If you are a *consumer* of the
package (writing tests against your own app), start with [README.md](./README.md)
instead.

- [Project layout](#project-layout)
- [How it plugs into the SDK](#how-it-plugs-into-the-sdk)
- [Building](#building)
- [Running the tests](#running-the-tests)
- [Verifying Direct source or version changes](#verifying-direct-source-or-version-changes)
- [Working on / maintaining the project](#working-on--maintaining-the-project)
- [Adding a new fault type](#adding-a-new-fault-type)
- [Changelog rules](#changelog-rules)
- [Release process](#release-process)
- [Common issues & troubleshooting](#common-issues--troubleshooting)

---

## Project layout

Everything lives under `Microsoft.Azure.Cosmos/FaultInjection/`:

```
FaultInjection/
├── README.md                     # Consumer-facing usage guide
├── DEVELOPMENT.md                # This file
├── changelog.md                  # Package release notes
├── LICENSE
├── src/
│   ├── FaultInjection.csproj      # The shipped package project (targets net6)
│   ├── FaultInjection.sln
│   ├── stylecop.json              # StyleCop config (enforced; warnings are errors)
│   ├── FaultInjector.cs           # Public entry point passed to the CosmosClient
│   ├── FaultInjection*Builder.cs  # Public fluent builders (rule/condition/result/endpoint)
│   ├── FaultInjection*Type.cs     # Public enums (server error, connection error, operation, connection)
│   └── implementation/            # Internal wiring (interceptor rules, stores, processors)
│       ├── FaultInjectionRuleProcessor.cs
│       ├── FaultInjectionRuleStore.cs
│       ├── FaultInjectionServerErrorResultInternal.cs
│       ├── FaultInjectionConnectionErrorRule.cs
│       ├── FaultInjectionApplicationContext.cs
│       └── ...
└── tests/
    ├── FaultInjectionTests.csproj
    ├── FaultInjectionUnitTests.cs            # Builder tests (no account)
    ├── FaultInjectionBuilderValidationTests.cs # Builder validation (no account)
    ├── FaultInjectionDirectModeTests.cs      # Integration (live account)
    ├── FaultInjectionGatewayModeTests.cs     # Integration (live account)
    ├── FaultInjectionMetadataTests.cs        # Integration (live account)
    ├── FaultInjectionProxyTests.cs           # Integration (ThinClient proxy)
    └── Utils/TestCommon.cs                   # Shared setup + env-var helpers
```

The **public surface** is the set of `FaultInjection*` types directly under `src/`.
The `src/implementation/` folder contains the internal classes that translate a
public `FaultInjectionRule` into the `IChaosInterceptor` the SDK understands.

## How it plugs into the SDK

The main SDK (`Microsoft.Azure.Cosmos`) exposes internal hook points that this
library implements:

- `Microsoft.Azure.Cosmos/src/FaultInjection/IFaultInjector.cs` — the public
  interface `FaultInjector` implements.
- `Microsoft.Azure.Cosmos/src/FaultInjection/IChaosInterceptorFactory.cs` — the
  internal factory the SDK calls to build the interceptor.
- `CosmosClientOptions.FaultInjector` (public) → sets the internal
  `CosmosClientOptions.ChaosInterceptorFactory`.
- `CosmosClientBuilder.WithFaultInjection(IFaultInjector)` (public) → same wiring
  through the fluent builder.

At runtime, `FaultInjector.GetChaosInterceptorFactory()` returns a
`ChaosInterceptorFactory` (backed by `Microsoft.Azure.Documents.FaultInjection`)
that the SDK invokes on every request to decide whether/how to inject a fault.

By default `FaultInjection.csproj` builds with `SdkProjectRef=True`, which uses a
**`ProjectReference`** to `..\..\src\Microsoft.Azure.Cosmos.csproj` (so you build
against your local SDK changes). When packaging, that switches to a
**`PackageReference`** on the published `Microsoft.Azure.Cosmos` version
(`$(ClientOfficialVersion)` from the root `Directory.Build.props`).

## Building

From the repo root:

```bash
# Build just the fault injection library
dotnet build Microsoft.Azure.Cosmos/FaultInjection/src/FaultInjection.csproj -c Release

# Or open the focused solution
#   Microsoft.Azure.Cosmos/FaultInjection/src/FaultInjection.sln
```

Notes:

- The project targets **`net6`**, has `Nullable` enabled, and sets
  **`TreatWarningsAsErrors=true`** with StyleCop analyzers — a stray warning will
  fail the build. Keep XML docs on public members.
- Release builds are **delay-signed** with `35MSSharedLib1024.snk`; local dev
  builds do not require the private key.

## Running the tests

The test project (`FaultInjection/tests/FaultInjectionTests.csproj`) contains
**both** pure unit tests and **live-account integration tests**. Despite the
`IsEmulatorTest`/`EmulatorFlavor` MSBuild flags on the project, the integration
tests run against a **real, multi-region Cosmos DB account** (multi-region is
required to exercise region-scoped and failover faults), not the emulator.

| Test class | Needs a live account? | Environment variable |
| ---------- | --------------------- | -------------------- |
| `FaultInjectionUnitTests` | No | — |
| `FaultInjectionBuilderValidationTests` | No | — |
| `FaultInjectionDirectModeTests` | Yes (multi-region) | `COSMOSDB_MULTI_REGION` |
| `FaultInjectionGatewayModeTests` | Yes (multi-region) | `COSMOSDB_MULTI_REGION` |
| `FaultInjectionMetadataTests` | Yes (multi-region) | `COSMOSDB_MULTI_REGION` |
| `FaultInjectionProxyTests` | Yes (ThinClient proxy, at least two readable regions) | `COSMOSDB_THIN_CLIENT` |

`COSMOSDB_MULTI_REGION` and `COSMOSDB_THIN_CLIENT` are **connection strings**.
The integration tests create (if missing) a `faultInjectionDatabase` with
`faultInjectionContainer` / `faultInjectionContainerHTP` on the target account
and reuse them across runs to reduce replication-lag flakiness.

### Run only the tests that need no account

```bash
dotnet test Microsoft.Azure.Cosmos/FaultInjection/tests/FaultInjectionTests.csproj \
  --filter "FullyQualifiedName~FaultInjectionUnitTests|FullyQualifiedName~FaultInjectionBuilderValidationTests"
```

### Run the full suite (integration)

```powershell
$env:COSMOSDB_MULTI_REGION = "<multi-region account connection string>"
$env:COSMOSDB_THIN_CLIENT  = "<thin client / proxy connection string>"   # only for proxy tests

dotnet test Microsoft.Azure.Cosmos/FaultInjection/tests/FaultInjectionTests.csproj -c Release
```

If a required variable is missing, the affected tests fail fast with
`Set environment variable COSMOSDB_MULTI_REGION to run the tests` (or the
`COSMOSDB_THIN_CLIENT` equivalent) rather than silently passing.

### How CI runs them

`azure-pipelines-faultinjection.yml` runs the integration tests on the internal
`OneES` pool via `templates/build-fault-injection.yml` with
`IncludeIntegration: true`. Configure these secrets on the
`dotnet-fault-injection-release` pipeline:

| Pipeline secret | Test-process environment variable |
| --------------- | --------------------------------- |
| `COSMOSDB_MULTI_REGION` | `COSMOSDB_MULTI_REGION` |
| `COSMOSDB_THINCLIENT` | `COSMOSDB_THIN_CLIENT` |

The regular integration suite runs with `AZURE_COSMOS_THIN_CLIENT_ENABLED=False`.
`FaultInjectionProxyTests` runs separately with `AZURE_COSMOS_THIN_CLIENT_ENABLED=True`.
Failures in either suite block package publication.

The **same template** runs on every PR from `azure-pipelines.yml` with
`IncludeIntegration: false` — it builds `src` + `tests`, runs the account-free
unit tests, and validates `dotnet pack`. That PR gate exists specifically so
Direct source or version changes cannot break this package unnoticed (see below).

## Verifying Direct source or version changes

`FaultInjection.csproj` and `FaultInjectionTests.csproj` both reference the local
`Microsoft.Azure.Cosmos/Direct/src/Microsoft.Azure.Cosmos.Direct.csproj` project
with `PrivateAssets="All"`, not the original Direct NuGet package. The local
assembly's `AssemblyVersion` is fixed at `3.44.4.0` in the Direct project for
binding compatibility. Its `Version`, `FileVersion`, and `InformationalVersion`
use the same value, independent of SDK release versions; there is no independent
package version to bump.
The FaultInjection implementation
binds to `Microsoft.Azure.Documents` internals (`IChaosInterceptor`,
`Rntbd.Channel`, `Rntbd.Dispatcher`, `StoreResponse`, `TransportException`, …).
A PR that changes those internals or the Direct assembly identity can break this
package while the main SDK still builds cleanly, so run the ladder below on the PR branch before
signing off. Internal OSS builds (`ProjectRef=True`) retain their original
internal Direct provider.

| # | Gate | Command | Catches |
| - | ---- | ------- | ------- |
| 1 | src compiles | `dotnet build Microsoft.Azure.Cosmos/FaultInjection/src/FaultInjection.csproj -c Release` | removed/renamed Direct APIs (`TreatWarningsAsErrors`, so warnings fail too) |
| 2 | tests compile | `dotnet build Microsoft.Azure.Cosmos/FaultInjection/tests/FaultInjectionTests.csproj -c Release` | test-only Direct API usage |
| 3 | unit tests | `dotnet test ...FaultInjectionTests.csproj -c Release --no-build --filter "FullyQualifiedName~FaultInjectionUnitTests\|FullyQualifiedName~FaultInjectionBuilderValidationTests"` | builder/validation regressions, no account needed |
| 4 | packaging | `dotnet pack ...FaultInjection.csproj -c Release --no-build -o <out>` | delay-signing / nuspec regressions |
| 5 | binding | compare `Microsoft.Azure.Cosmos.Direct.dll` in `tests/bin/Release/net6.0` with the local Direct project's build output | confirms the locally built Direct is what actually got bound |
| 6 | integration **diffed against a baseline** | see below | behavior changes in retry/failover paths |
| 7 | downlevel compat | see below | the shipped package meeting an *older* Direct at customer runtime |

Gates 1–4 are what the PR pipeline automates. Gates 5–7 are manual and matter
most when Direct implementation changes are the point of the PR.

### Gate 6 — always diff, never read the raw number

The integration suite has a standing set of failures (Gateway-mode `Gone` cases,
metadata response-delay timing). A raw pass/fail count from the PR branch is
meaningless on its own — you must compare it to the same run on `main`:

```powershell
$env:COSMOSDB_MULTI_REGION = "<multi-region account connection string>"
$proj = "Microsoft.Azure.Cosmos/FaultInjection/tests/FaultInjectionTests.csproj"
# proxy tests need COSMOSDB_THIN_CLIENT; skip them unless you have one
$skipProxy = '--filter', 'FullyQualifiedName!~FaultInjectionProxyTests'

# PR branch
dotnet build $proj -c Release
dotnet test $proj -c Release --no-build @skipProxy --logger "trx;LogFileName=fi-pr.trx"

# Baseline: the merge-base with main
git checkout --detach $(git merge-base HEAD origin/main)
dotnet build $proj -c Release
dotnet test $proj -c Release --no-build @skipProxy --logger "trx;LogFileName=fi-baseline.trx"
git checkout -   # back to the PR branch

# Diff the failing sets - only "fails on PR but not baseline" is a regression
$dir = "Microsoft.Azure.Cosmos/FaultInjection/tests/TestResults"
function Fails($p) { ([xml](Get-Content $p)).TestRun.Results.UnitTestResult |
    Where-Object outcome -eq 'Failed' | ForEach-Object testName | Sort-Object }
Compare-Object (Fails "$dir/fi-baseline.trx") (Fails "$dir/fi-pr.trx") |
    Where-Object SideIndicator -eq '=>'
```

An empty result from the final `Compare-Object` means **no regressions**.

### Gate 7 — downlevel compatibility with the released SDK

This is the failure mode a plain build cannot catch. The shipped
`Microsoft.Azure.Cosmos.FaultInjection` nupkg takes a dependency on
`Microsoft.Azure.Cosmos` `$(ClientOfficialVersion)` but does **not** ship Direct
itself (`PrivateAssets="All"`). At customer runtime it therefore binds to the
`Microsoft.Azure.Cosmos.Direct.dll` embedded in that *already-released* SDK,
which may contain an older Direct implementation.

FaultInjection is compiled against the local Direct source, but its consumers
use the Direct assembly bundled in the released SDK dependency. This distinction
matters even when a source change preserves the Direct assembly identity. If
FaultInjection uses a type or member absent from that released assembly, consumers get a
`TypeLoadException` / `MissingMethodException` at runtime.

To check, diff the `Microsoft.Azure.Documents` types and members that
`Microsoft.Azure.Cosmos.FaultInjection.dll` references against the *old* Direct
assembly bundled in the released SDK's NuGet cache entry
(`<globalPackagesFolder>/microsoft.azure.cosmos/<releasedSdkVersion>/lib/netstandard2.0/Microsoft.Azure.Cosmos.Direct.dll`).
Every referenced type and member must still exist there. If one does not, either
hold the FaultInjection release until the SDK ships with the new Direct, or avoid
the new API.

> `dotnet nuget locals global-packages --list` prints the cache location — this
> repo redirects it away from the default `~/.nuget/packages`.

## Working on / maintaining the project

- **Public API changes** must keep the fluent-builder style consistent
  (`WithXxx(...)` returns the builder; a terminal `Build()` produces the immutable
  result/rule). Validate arguments in the builder (`ArgumentOutOfRangeException`,
  `InvalidOperationException`) close to where they're set.
- **Mode restrictions** are enforced in `FaultInjectionRuleBuilder.Build()`
  (`ValidateDirectConnection` / `ValidateGatewayConnection`). Update these when a
  new fault type is only valid for one connection mode or for metadata operations.
- Keep the **README tables** (server error types, connection error types,
  operation types, properties) in sync with the enums and builders — they are the
  primary consumer reference and drift easily.
- Every public member needs an XML doc comment (StyleCop + warnings-as-errors).

## Adding a new fault type

Rough checklist for adding a new server error type (connection error types are
analogous):

1. Add the value + XML doc (status code) to
   `src/FaultInjectionServerErrorType.cs`.
2. Map it to the actual injected error in the internal implementation
   (`src/implementation/FaultInjectionServerErrorResultInternal.cs` and the
   rule processor).
3. If the fault only applies to Direct **or** Gateway mode, or to (or excludes)
   metadata operations, update the validation in
   `src/FaultInjectionRuleBuilder.cs`.
4. Add unit coverage in `FaultInjectionBuilderValidationTests.cs` and, if it
   needs a live account, integration coverage in the relevant `*ModeTests.cs`.
5. Add the row to the server-error table in [README.md](./README.md).
6. Add a changelog entry (see below).

## Changelog rules

The package has its **own** changelog:
[`Microsoft.Azure.Cosmos/FaultInjection/changelog.md`](./changelog.md). Any PR
that touches `Microsoft.Azure.Cosmos/FaultInjection/src/**` must add a bullet
under the `### Unreleased` section, in one of `Features Added` /
`Breaking Changes` / `Bugs Fixed` / `Other Changes`, written in customer-facing
language and linking the PR. This mirrors the main-SDK rules in the repo-root
[CONTRIBUTING.md](../../CONTRIBUTING.md). Docs/test/CI-only changes do not require
an entry.

PR titles still follow the repo regex, e.g.
`FaultInjection: Adds ServiceUnavailable injection for Gateway mode`.

## Release process

The package version is centrally managed in the **root**
[`Directory.Build.props`](../../Directory.Build.props):

```xml
<FaultInjectionVersion>1.0.0</FaultInjectionVersion>
<FaultInjectionSuffixVersion>beta.1</FaultInjectionSuffixVersion>
```

These combine into the NuGet version (e.g. `1.0.0-beta.1`). High-level steps:

1. **Bump the version** — update `FaultInjectionVersion` and/or
   `FaultInjectionSuffixVersion` in the root `Directory.Build.props`.
2. **Finalize the changelog** — move the `### Unreleased` bullets under a new
   version heading with the release date and a NuGet link, matching the existing
   entries in `changelog.md`.
3. **Run the release pipeline** `azure-pipelines-faultinjection.yml` (it is
   manually triggered — `trigger: none` / `pr: none`). It:
   - runs static analysis (`templates/static-tools.yml`),
   - runs regular integration tests on `OneES` with `COSMOSDB_MULTI_REGION`,
     and a separate proxy suite with `COSMOSDB_THIN_CLIENT`,
   - packs the NuGet + symbols package and stages artifacts via
     `templates/fault-injection-nuget-pack.yml`, publishing to the
     `azuresdkpartnerdrops` blob under
     `cosmosdb/faultInjection/<BlobVersion>` (set the `BlobVersion` variable).
4. Push the resulting `.nupkg` to NuGet.org through the standard partner-drop
   release flow.

> **Canonical runbook:** the detailed, step-by-step release procedure lives in
> the `cosmos-release-dotnet-faultinjection` skill in the
> [cosmos-sdk-copilot-toolkit](https://github.com/Azure/cosmos-sdk-copilot-toolkit).
> In the Copilot CLI you can just describe the task naturally (e.g. "release
> fault injection beta") and the routing agent loads that skill. Prefer the skill
> over hand-running the steps above so the version bump, changelog, pipeline, and
> blob drop stay consistent.

## Common issues & troubleshooting

| Symptom | Cause / fix |
| ------- | ----------- |
| Test fails with `Set environment variable COSMOSDB_MULTI_REGION to run the tests` | An integration test ran without a live multi-region account. Set the `COSMOSDB_MULTI_REGION` connection string (or filter to the unit tests). |
| Proxy test fails with `Set environment variable COSMOSDB_THIN_CLIENT` | Set the connection string in `COSMOSDB_THIN_CLIENT` locally or the pipeline secret `COSMOSDB_THINCLIENT` (mapped to `COSMOSDB_THIN_CLIENT`). |
| `InvalidOperationException: Delay is not applicable for server error type ...` | `WithDelay` was called for a non-delay error type. It is only valid for `SendDelay`, `ResponseDelay`, and `ConnectionDelay`. |
| `ArgumentNullException: Argument 'delay' required for server error type ...` on `Build()` | A delay error type (`SendDelay`/`ResponseDelay`/`ConnectionDelay`) was built without calling `WithDelay(...)`. |
| `ArgumentException: Gone error type is not supported for Gateway connection type.` | `Gone` is Direct-mode only. Use a Direct-mode condition or a different error type for Gateway. |
| `ArgumentException: DatabaseAccountNotFound error type is not supported for Direct connection type.` | `DatabaseAccountNotFound` is Gateway-mode only. |
| `ArgumentException: <Type> is not supported for metadata requests.` | Only a subset of server errors is valid for metadata operations in Gateway mode (see README). |
| `ArgumentOutOfRangeException` on `WithInjectionRate` / `WithThreshold` / `SetInjectionRate` | Rate/threshold must be a number within `(0, 1]`; `double.NaN` and infinities are rejected. Use `FaultInjectionRule.Disable()` rather than a rate of 0. |
| `InvalidOperationException` from `SetInjectionRate` | The rule is a connection error rule, which uses `WithThreshold` (fixed at build time) instead of an injection rate. |
| `ArgumentOutOfRangeException` on `WithHitLimit` / `WithInterval` | `HitLimit` must be `> 0`; connection-error `Interval` must be greater than zero. |
| Build fails on a warning | The project uses `TreatWarningsAsErrors=true` with StyleCop. Fix the warning or add the required XML doc comment. |
| Faults never fire | Confirm the `FaultInjector` was actually wired in (`WithFaultInjection(...)` on the builder, or `CosmosClientOptions.FaultInjector = ...`), the rule is enabled and its `Duration`/`StartDelay`/`HitLimit` window is active, and the `FaultInjectionCondition` (operation/connection/region/endpoint) matches the requests you are issuing. Use `FaultInjector.GetApplicationContext()` / `GetFaultInjectionRuleId(activityId)` to confirm which rules were applied. |
