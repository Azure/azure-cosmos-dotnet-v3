# Running the in-memory emulator tests

These tests build this checkout's .NET SDK and run it against owned Rust
`azure_data_cosmos_emulator` processes. No Azure account or Windows emulator is needed.

## Prerequisites and host build

Use macOS/arm64 or Linux/amd64 with Git, rustup, a C compiler/linker, Python 3, the
.NET 8 SDK and .NET 6 runtime. Keep host source and build output outside this checkout.

The host is temporarily pinned to a commit on the `kushagraThapar/azure-sdk-for-rust`
fork that fixes RID-addressed metadata routing and Gateway session scoping, and makes the
Gateway 1.x endpoint absorb split/merge partition locks: it retries a locked partition
internally (`account.gatewaySplitRetryBudgetMs`, default 30s; `0` surfaces the raw 410/1007)
and returns 503/21003 when the budget runs out, while retired parent ranges still answer
410/1002. Its Gateway 2.0 (thin-client) endpoint instead retries only requests not routed
by partition key range id (503/13012 on exhaustion) and passes 410/1007 through for
range-routed requests; these tests configure no Gateway 2.0 endpoint and do not enable
thin-client mode, so they exercise Gateway 1.x only. The fork also advertises a distinct host
per region where the platform can bind one (`127.0.0.1`, `localhost`, `[::1]`, then
`127.0.0.2` and up; macOS without `lo0` aliases gets only the first three) and a
`globalEndpoint` on `[::ffff:7f00:1]` that differs from them, so gateway diagnostics can
label contacted regions. These tests exercise contacted-region labels for two regions only;
they do not cover diagnostics for more regions.

The pin also includes the upstream binary-negotiation fix from
`Azure/azure-sdk-for-rust@1dbbc6d1ea3cbddb9cfaeea3fc2d97f28ba1fcf6`, so
feature-qualified format tokens still select binary responses without dropping
the fork's routing, split-retry and regional-endpoint support.

Keep the README and `templates/build-inmemory-emulator.yml` on the same fork
revision until an official `Azure/azure-sdk-for-rust` revision includes the
required fixes. The upstream binary-negotiation fix alone does not provide the
Gateway partition-lock retry option or the distinct global endpoint.

Suspected SDK issue, not fixed here (this is a test-only change): when a single-write
client's default endpoint is a regional endpoint, `LocationCache.TryGetLocationForGatewayDiagnostics`
returns no region for that host, and `GatewayStoreModel` leaves the previous attempt's
`RegionName` on the request. A West→East session-read retry is then reported as
`West US` for the East authority. `SessionReadRetryRecordsBothContactedRegions` therefore
uses `globalEndpoint`; pointing it at the East regional endpoint reproduces the mislabel.

```sh
source_dir=/absolute/path/cosmos-emulator-source
target_dir=/absolute/path/cosmos-emulator-target
git init "$source_dir"
git -C "$source_dir" fetch --depth=1 https://github.com/kushagraThapar/azure-sdk-for-rust.git \
  350ee51e2eb6d7bbe801af17ea62c72ffe1a8f9e
git -C "$source_dir" checkout --detach FETCH_HEAD
rustup toolchain install 1.95.0 --profile minimal
```

For the Azure SDK Rust Cargo feed, copy the pinned source's
`eng/templates/config.toml.template` to an isolated `$CARGO_HOME/config.toml`.
Configure your approved Cargo credentials for `azure-sdk-for-rust-public` with
read/upstream access before building. Do not commit credentials, bypass an
authentication failure or replace the feed with crates.io. The existing CI job
performs feed authentication with `NuGetAuthenticate@1` and `CargoAuthenticate@0`.

```sh
export CARGO_HOME=/absolute/path/cosmos-emulator-cargo
mkdir -p "$CARGO_HOME"
cp "$source_dir/eng/templates/config.toml.template" "$CARGO_HOME/config.toml"
# Configure the feed credentials for this CARGO_HOME before the next command.
cargo +1.95.0 build --locked --release -p azure_data_cosmos_emulator \
  --manifest-path "$source_dir/Cargo.toml" --target-dir "$target_dir"
export COSMOS_IN_MEMORY_EMULATOR_PATH="$target_dir/release/azure_data_cosmos_emulator"
export COSMOS_IN_MEMORY_EMULATOR_SOURCE_REVISION=350ee51e2eb6d7bbe801af17ea62c72ffe1a8f9e
```

## Run from the .NET repository root

Use the gated runner for the same disjoint groups as CI:

```sh
python3 -B Microsoft.Azure.Cosmos/tests/Microsoft.Azure.Cosmos.InMemoryEmulatorTests/run_ci.py \
  --group Items --results-directory /tmp/cosmos-inmemory-items
python3 -B Microsoft.Azure.Cosmos/tests/Microsoft.Azure.Cosmos.InMemoryEmulatorTests/run_ci.py \
  --group Reads --results-directory /tmp/cosmos-inmemory-reads
python3 -B -m unittest discover \
  -s Microsoft.Azure.Cosmos/tests/Microsoft.Azure.Cosmos.InMemoryEmulatorTests \
  -p test_run_ci.py
```

The runner selects the shared backend for its child processes and checks
`ci-scenarios.json` against actual discovery and passing leaf results. Missing,
extra, duplicate, skipped or failed cases fail the run. Keep the executable
manifest and assertions authoritative; do not weaken them to accommodate the host.
Results directories contain the assignments, discovery, TRX and verified summary.

The pinned host must recognize feature-qualified binary negotiation tokens such as
`CosmosBinary+Base64Strings+NumberArrays+UInt64`. The shared numeric wire tests
require actual binary responses for their binary cases; accepting text responses
or removing those cases would hide a negotiation regression.

For host-project-only debugging:

```sh
dotnet test Microsoft.Azure.Cosmos/tests/Microsoft.Azure.Cosmos.InMemoryEmulatorTests \
  --configuration Release --logger "console;verbosity=normal"
```

Without the executable variable, process-backed cases skip; configured invalid
paths/startup fail. Direct `dotnet test` lacks the gated runner's outer crash
cleanup and is not equivalent to CI. Do not set `COSMOS_EMULATOR_BACKEND=InMemory`
for the entire normal emulator suite: only the selected methods are host-eligible.
Leave that variable unset (or `Emulator`) for existing Windows/full-emulator tests.

## Adding host tests

Host tests start their own fixture (`EmulatorControlFixture.StartAsync`, optionally
with another copied config such as `emulator-throttling-config.json`) and assert
wire behavior through `ObservingHttpHandler`; `ObservedRequest.Header(name)` returns
any request header that reached the wire. Its `Sent` list includes requests a
hedging winner cancels. Use `BeforeSend` to hold a request deterministically
instead of relying on timing. Register every new method's leaf count in
`ci-scenarios.json` and the totals in `test_run_ci.py`. Then run the focused tests
repeatedly in Debug and in Release with `/p:IsPreview=true`, for example:

```sh
dotnet test Microsoft.Azure.Cosmos/tests/Microsoft.Azure.Cosmos.InMemoryEmulatorTests \
  --configuration Release /p:IsPreview=true --filter "FullyQualifiedName~ThrottlingRetryTests"
```

Before targeting SDK behavior, confirm that the pinned host serves the requests
the SDK sends. On single-write accounts the pinned host issues `pk:ver#globalLSN`
session tokens with no serving-region entry, so one client can write in East US and
read from West US.

Gateway lock tests send point reads, creates, queries and change-feed reads during
both split and merge `Swapping`. The merge test starts its change-feed iterators
without saved checkpoints; it does not certify resuming saved pre-merge tokens.
The host honors the original EPK bounds, but renumbers item LSNs on merge without
translating old change-feed checkpoints. Resuming from two independently saved
checkpoints can therefore replay already consumed items on this host.

The throttling fixture starts with a 400 RU/s container split across two physical
ranges. A single write costs more than either range's budget but fits the merged
range's budget. The retry-success case merges the ranges after the first real
429 and before sending the SDK retry; it does not depend on filling a timed RU
window with a burst of writes.

## Safety and limitations

Fixtures own volatile stores and processes on dynamic loopback HTTP ports; cleanup
stops owned hosts, and the runner also cleans up after testhost crash/cancellation.
Never use real keys, remote/live endpoints or exposed listeners: the host does not
enforce authentication. Shared fixtures delete databases; keep them serial within
a job and do not point them at a shared account.

Only the selected Gateway scenarios are supported here. Passing the selected
RID-addressed metadata and item SQL paths does not establish general support for
those paths or for managed binary transactional batch. Do not run unselected
candidates as if they were certified. Logical-partition topology tests do not
establish full routing-cache recovery. Retain normal Windows/live coverage for unsupported behavior; a passing
host run is not complete service or cross-SDK parity.

The shared CI template is `templates/build-inmemory-emulator.yml`. Inspect the
group's test results and `inmemory-emulator-Items-results` or
`inmemory-emulator-Reads-results` diagnostics. To request a focused branch run:

```sh
az pipelines run --id 87 --branch <feature-branch> \
  --organization https://dev.azure.com/cosmos-db-sdk-public \
  --project cosmos-db-sdk-public
```

Normal PR CI targets `main` and `releases/*` with existing path/fork approval
filters; docs-only and dependent feature-target PRs may not trigger it. Observe
manual and automatic/native-stack runs separately; do not broaden triggers or
change security to force a run.
