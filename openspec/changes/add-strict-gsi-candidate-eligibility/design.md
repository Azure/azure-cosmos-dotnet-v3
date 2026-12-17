## Context

Current `main` discovers materialized-view containers in `SecondaryIndexMetadataProvider` and normalizes their definition query into `ISecondaryIndexMetadata`. The provider accepts broad projection shapes and preserves duplicate RID references, while no later production lookup-routing stage exists yet. The MVP therefore needs the provider to return only candidates that already satisfy the static V1 contract.

The service metadata used by this provider does not expose a configurable synchronization consistency; current materialized-view-backed secondary indexes are Eventual. Online state is available on the candidate's materialized-view definition.

## Goals / Non-Goals

**Goals:**

- Keep static eligibility in the existing provider with small private helpers.
- Accept only the exact two-property direct projection needed by V1.
- Validate source and candidate partition keys, online state, and scalar indexing.
- Deduplicate by RID while preserving first-reference order.
- Make every rejection deterministic and side-effect free.

**Non-Goals:**

- Source-query predicate extraction or query-shape routing decisions.
- `IN` predicate eligibility; the V1 contract permits direct `=` predicates only.
- GSI lookup execution, ranking, continuation tokens, or fallback.
- Backend metadata or ServiceInterop changes.
- Cache ownership, expiration, or metadata refresh changes.
- Introducing a candidate-count bound when current `main` defines none.

## Decisions

1. **Filter during metadata normalization.** `SecondaryIndexMetadataProvider.TryCreateMetadata` remains the single gate. This avoids a new validator abstraction and prevents later consumers from accidentally treating invalid candidates as routable.

2. **Parse only the existing definition query.** The provider will require a plain `SELECT` list with exactly two unaliased direct source paths and no filtering, grouping, ordering, distinct, top, or offset/limit clauses. Wildcards, computed expressions, duplicate flattened names, and ambiguous mappings fail eligibility.

3. **Match paths structurally.** Existing `PropertyPath` equality and `PathParser` will compare the complete single source partition-key path to one projected source path. The candidate partition key must be one non-hierarchical Hash path whose single flattened property name exactly matches the other projected property.

4. **Require usable scalar indexing.** Eligibility requires automatic consistent indexing and an included scalar indexing path that effectively covers the candidate partition key. Included and excluded wildcard paths are compared by specificity; exclusion wins ties so ambiguous policies are rejected. Composite, spatial, vector, and full-text collections do not independently satisfy this check.

5. **Keep the first RID occurrence.** A `HashSet<string>` in discovery skips later duplicate references before resolution, preserving deterministic source-reference order without sorting or additional data structures.

6. **Treat discovered candidates as Eventual.** The normalized metadata continues to use the provider's existing Eventual contract. Candidates not marked `Online` are rejected.

7. **Keep query eligibility equality-only.** This PR does not implement query-shape extraction, but the V1 contract it prepares for permits direct `=` predicates only. `IN` support is deferred.

## Risks / Trade-offs

- **Older candidates without online status become ineligible** -> This is intentional for strict routing safety; the source query remains available through primary routing.
- **Index-path precedence is implemented only for scalar candidate-PK eligibility** -> Keep the helper local and focused; broader index-policy interpretation remains out of scope.
- **Definition parsing remains SDK-side for the MVP** -> The helper is deliberately strict so backend-generated mappings can replace it later without expanding accepted behavior.
- **No candidate-count cap exists on current `main`** -> Do not invent one in this PR; future routing work can enforce a bound where the limit is defined.
