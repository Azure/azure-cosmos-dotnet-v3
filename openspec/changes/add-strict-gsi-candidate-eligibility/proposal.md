## Why

V1 global secondary index lookup routing needs a small, deterministic SDK-side gate so only metadata candidates that exactly match the supported MVP contract can reach later routing stages. Strict validation now prevents ambiguous projections and unusable indexes from becoming hidden dependencies as the remaining routing pipeline is developed.

## What Changes

- Add static eligibility evaluation for GSI candidates using existing metadata and routing decision types.
- Require an Online candidate with Eventual consistency, a single partition-key path, the exact two-property direct projection shape, and a usable scalar index on the candidate partition-key path.
- Reject wildcard, computed, aliased, partial, extra, duplicate, or ambiguous projection mappings; source-partition-key omissions; candidate-partition-key mismatches; hierarchical partition keys; and unsupported indexing policies.
- Deduplicate eligible candidates by RID, enforce the existing candidate bound, and preserve deterministic selection and rejection behavior.
- Add focused unit tests for the accepted shape and representative rejection cases.
- Keep query analysis, lookup execution, continuation tokens, backend metadata changes, ServiceInterop changes, and metadata refresh behavior out of scope.
- Limit the V1 query-eligibility contract to direct `=` predicates; `IN` predicate support is deferred.

## Capabilities

### New Capabilities
- `gsi-candidate-eligibility`: Defines the strict static metadata contract a GSI candidate must satisfy before V1 lookup routing may consider it.

### Modified Capabilities
<!-- No existing OpenSpec capability requirements are being modified. -->

## Impact

- **Query routing internals**: existing GSI metadata discovery/selection code gains a strict static eligibility gate.
- **Tests**: focused unit coverage is added around candidate metadata, projection, partition-key, consistency, state, indexing, deduplication, and bounds.
- **Public API and service behavior**: no public API, wire contract, query-plan, lookup, or ServiceInterop change.
- **Operational behavior**: existing fail-fast metadata refresh semantics remain unchanged.
