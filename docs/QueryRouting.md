# Query routing and backend EPK filtering

**Status:** Proposed .NET V3 contract; implementation and qualification pending.

This document applies the [Rust routing specification](https://github.com/Azure/azure-sdk-for-rust/blob/main/sdk/cosmos/docs/specs/0031-query-routing.md)
and [E2E test plan](https://github.com/Azure/azure-sdk-for-rust/blob/main/sdk/cosmos/docs/specs/0032-query-routing-e2e-test-plan.md),
introduced in [Azure/azure-sdk-for-rust#5615](https://github.com/Azure/azure-sdk-for-rust/pull/5615),
to the .NET V3 SDK. Those documents supply the protocol details; the rules below
define the .NET scope and integration points.

## Goal and scope

Routing chooses a physical partition; backend filtering chooses eligible documents.
Unnecessary `x-ms-start-epk` / `x-ms-end-epk` filters can make queries much more
expensive, even when a partition key, partial key, physical partition, or SQL
already enforces the same scope. Remove redundant filters without changing results
or repeating independently paged work.

Query correctness and RU consumption are the primary targets. The carrier rules
also apply to point operations, read feed, and change feed. They cover Direct,
Gateway V1 (Routing Gateway and Compute Gateway), and Gateway V2 (thin client).
No new public option, SQL parser, package dependency, or account configuration
change is required.

## Keep three kinds of range distinct

1. **Caller scope:** complete partition key (PK), partial hierarchical key (PPK),
   explicit EPK FeedRange, physical partition-key range ID (PKRID), or full container.
2. **Planner routing:** ranges returned by native ServiceInterop or a gateway query
   plan. These select candidate partitions; SQL still filters documents.
3. **Execution scope:** the work assigned to each leaf, including explicit slices,
   independent continuations, and boundaries retained after topology changes.

A range's bounds alone do not identify its origin. Preserve caller and execution
scope when removing planner-only filtering. .NET must consume existing query plans,
not independently extract PK predicates from SQL in the routing layer.

## Carrier selection

For each data leaf, select the semantic scope, preserve its remaining work, and
only then remove redundant backend EPK filters.

| Scope or operation | Backend filtering | Physical/proxy routing |
|---|---|---|
| Point operation or query with complete PK | PK; no PPK or backend EPK range/key type | Resolve PKRID when cached topology is available; Gateway V2 uses PK-derived proxy EPK |
| Query with partial HPK | PPK; additional EPK range only when necessary | PKRID per leaf; Gateway V2 range routing |
| SQL-only query or whole physical partition | SQL, or no semantic filter for non-query feeds; no redundant EPK range | PKRID per leaf; Gateway V2 range routing |
| Necessary explicit or execution EPK slice | Start/end EPK and range key type; PPK may coexist for queries | PKRID per leaf; Gateway V2 range routing |
| Change feed or read feed with partial HPK | EPK range, not a query-only PPK substitution | PKRID per leaf; Gateway V2 range routing where supported |
| Query-plan request | Planning inputs only; no synthesized backend EPK filter | No data PKRID or proxy data-range routing |

Complete PK takes precedence over PPK. Do not generate complete PK together with
backend start/end EPK: the backend rejects that combination, even with PKRID.
Existing raw/internal incompatible combinations must retain their service error
behavior, not acquire a new client-side validation rule or silently broaden scope.

All data leaves require PKRID except a complete-PK request when usable topology
is unavailable. Include it for complete PK when cached topology is available,
without introducing a topology fetch solely for that optional header. Preserve
existing topology-dependent operations and feature requirements. A SQL equality,
PPK, proxy hash, or one-EPK FeedRange does not qualify as a complete-PK header.
After topology refresh, use the newly resolved physical identity.

### When an EPK filter is redundant

Compare an additional explicit EPK range against the scope already enforced by
PPK or PKRID for that leaf, after protecting independent execution boundaries:

- Equal or containing range: omit backend start/end and the EPK range key type.
- Strict subset or partial overlap: retain the filter and enforce the intersection.
- Disjoint explicit constraint: preserve the constraints and existing service
  semantics; do not turn an aggregate over no matches into no aggregate result.
- Complete PK: omit a redundant EPK filter, but do not use PK plus a necessary
  backend EPK range as an intersection mechanism.

"Narrower" means a real restriction of eligible documents or remaining work, not
a percentage-width threshold. Query-plan bounds alone are not an explicit
additional scope: prefer SQL filtering with physical routing when that preserves
the leaf's assigned work.

For several planned `IN` / `OR` ranges on one PKRID, either execute once per
query/scope/partition or keep non-overlapping filtered leaves. Never remove filters
and then execute the same unfiltered query or aggregate repeatedly on that partition.

### Boundaries that must survive

- Preserve strict FeedRange edges; full-partition interior leaves need no EPK filter.
- Preserve independently advanced slices on every page, resume, retry, split, and
  merge. Sharing a PKRID after a merge does not make their progress interchangeable.
- Keep necessary one-EPK ranges as ranges with
  `ReadFeedKeyType=EffectivePartitionKeyRange`, not backend EPK equality filtering.
- Preserve empty minimums, half-open endpoints, HPK encoded widths, and the configured
  .NET range-comparison semantics. Reuse existing normalization/comparer helpers.
- Do not infer a recoverable PK/PPK from a deserialized FeedRange containing only
  EPK bounds. Preserve logical-key identity where the in-memory input provides it.
- Contradictory request scope and SQL must retain aggregate zero-input semantics:
  `SELECT VALUE COUNT(1)` returns one value, `0`, rather than no rows.
- Existing incomplete/raw headers keep their transmission and service error
  behavior; do not introduce blanket client rejection.

## .NET integration and transport projection

- [RequestInvokerHandler](../Microsoft.Azure.Cosmos/src/Handler/RequestInvokerHandler.cs)
  currently resolves partial keys to EPK ranges and adds PPK for queries. Filter
  selection must account for PPK plus the physical leaf, not merely compare the
  EPK bounds with the complete physical range.
- [QueryRangeUtils](../Microsoft.Azure.Cosmos/src/Query/Core/QueryRangeUtils.cs),
  [CosmosQueryExecutionContextFactory](../Microsoft.Azure.Cosmos/src/Query/Core/Pipeline/CosmosQueryExecutionContextFactory.cs),
  and [NetworkAttachedDocumentContainer](../Microsoft.Azure.Cosmos/src/Pagination/NetworkAttachedDocumentContainer.cs)
  carry routing and continuation ranges. Do not discard the provenance or progress
  needed to distinguish planner hints from caller/execution scope.
- [ThinClientStoreClient](../Microsoft.Azure.Cosmos/src/ThinClientStoreClient.cs)
  stages physical ranges for
  [ThinClientTransportSerializer](../Microsoft.Azure.Cosmos/src/ThinClientTransportSerializer.cs),
  which builds the Gateway V2 frame and reconstructs the outer HTTP request.
  Staged proxy bounds must not synthesize backend EPK filters.

Gateway V1 carries selected backend HTTP headers. Direct and Gateway V2 encode the
corresponding backend tokens. Gateway V2 additionally carries proxy routing EPK or
range hashes: those must survive removal of backend start/end and range key type.
Preserve .NET's required outer dispatch metadata; Rust-only staging conventions
are not a replacement for the .NET wire contract. The proxy must not reinterpret
routing-only metadata as a request for backend filtering.

Assert actual outgoing carriers, including absence. Inspect the final Gateway V1
request and Gateway V2 frame, not only QueryRequestOptions or pre-serialization
headers. Client capture does not prove what a service-owned proxy forwards.
Transport fallback must be reported, not counted as coverage of the requested mode.

## Qualification and delivery

Use the scenario definitions in the linked Rust E2E plan, including WHERE-only
COUNT, PPK-only COUNT, matching/disjoint PPK plus SQL, complete PK, explicit ranges,
colocated IN/OR, and continuation/topology recovery. Cover non-VALUE aggregate
shape as well as `SELECT VALUE COUNT(1)`. Keep ordinary PK paths indexed: the issue
can be an EPK-induced scan where those indexes otherwise answer efficiently.
Point/read-feed/change-feed carrier tests complement the query RU regressions.

- **Emulator:** Direct and Gateway V1 through configured Routing and Compute Gateway
  account endpoints. Direct data still uses RNTBD; the endpoint variation concerns
  bootstrap/metadata. Use isolated loopback fixtures, never account-wide cleanup.
- **Live:** Hash V1, Hash V2, and HPK fixtures with EPK index off/on. Use Direct and
  forced V1 controls on the prepared accounts, plus V2 on V2-capable accounts.
  Verify actual transport and representative native/gateway planner provenance.
  All live operations are read-only, including feed reads; no seeding, leases,
  topology changes, index changes, or account-wiping base helpers.
- **Oracles:** exact counts/identities and aggregate shape, no scope leaks or
  duplicate/missing work, resume equivalence, required routing/filter carriers,
  and total data-query RU across every leaf and page. Record query/index metrics,
  latency, request counts, and separately identified planning/metadata costs.
- **Calibration:** qualify data/index/topology equivalence, compare efficient and
  intentionally filtered controls, and freeze numerical RU limits with documented
  sampling/margins. Do not invent a universal ratio or automatically move limits.
  Throttling, retries, or fixture changes invalidate performance qualification.
- **Compatibility:** deterministic component tests cover retries/splits/merges;
  shared live accounts are not reconfigured for those tests. Required capabilities
  or history that are unavailable are explicit blockers, not silent passes.

Deliver four independently reviewed commits: this spec; tests and local
expected-red evidence; product fixes proving the same tests green; CI integration.
Wait for explicit stage-specific approval before each commit and before advancing.
After the test commit, freeze test source, helpers, configuration, and calibration:
any change during product fixes requires explicit manual approval, even in Autopilot.
CI uses PR emulator coverage and a strict scheduled/manual live lane with secret
ADO-variable injection. Provisioning instructions and concrete secret-variable
mappings are part of the CI stage; no credentials belong in source or diagnostics.

### Local test selection and calibrated fixture

The service tests require `AZURE_COSMOS_QUERY_ROUTING_TEST_MODE=emulator` or `live`.
Set `AZURE_COSMOS_QUERY_ROUTING_REQUIRED=true` for qualification: missing opt-in or
credentials is then a failure, not an inconclusive result. Use the existing .NET 6
test project and VSTest `--filter` syntax:

| Selection | Filter |
|---|---|
| Emulator correctness, both endpoints/transports and planner sources | `TestCategory=QueryRoutingEmulator` |
| Live qualification (33 aggregate cells and four expensive controls) | `TestCategory=QueryRoutingLive&TestCategory!=QueryRoutingCalibration` |
| Manual efficient-control calibration only | `TestCategory=QueryRoutingCalibration` |

Live tests read `TestDB/HashV1`, `TestDB/HashV2`, and `TestDB/HPK` from the four
`AZURE_COSMOS_QUERY_ROUTING_{V1,V2}_EPK_{OFF,ON}_CONNECTION_STRING` account roles.
They validate 200,000 total / 100,000 `abc` documents, completed index transformation,
and the frozen partition/index/topology fingerprints in the test helper.
The HPK prefix spans two physical partitions. EPK-index role expectations are
checked by the explicit-prefix control's document-load metrics, not inferred from
the public indexing policy.

Calibration used forced Gateway V1 on each same-account fixture, three excluded
warm-ups, and ten measured samples per scenario. Every measured sample equaled its
cell's median/p95. The fixed, rounded limits allow at least 25% headroom:

| Query scope | Worst efficient p95 RU | Fixed maximum RU |
|---|---|---|
| Hash V1/V2, full container | 8.68 | 11 |
| HPK, full container | 11.67 | 15 |
| Hash V1/V2, tenant | 3.09 | 4 |
| HPK, tenant | 5.89 | 8 |

PK/PPK-scoped aggregates use the equivalent indexed tenant query as the efficient
control, with exact-result assertions on both. An explicit HPK-prefix EPK FeedRange
must remain filtered and cost more than 32 RU on this prepared workload; otherwise
the calibration is no longer qualified. Measured aggregate executions are paced
serially, and rate-limit retries are disabled. Recalibration never changes the
qualification limits automatically.

Local emulator endpoint/port overrides belong only in the developer's uncommitted
test settings. Never commit machine-specific ports or redirect the emulator fixture
to a shared live account.
