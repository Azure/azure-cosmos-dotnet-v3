## 1. Candidate Eligibility

- [x] 1.1 Deduplicate candidate references by RID while preserving first-reference order.
- [x] 1.2 Enforce Online state, Eventual normalization, and supported source/candidate partition-key shapes.
- [x] 1.3 Enforce the exact two-property unaliased direct projection and partition-key mappings.
- [x] 1.4 Enforce automatic Consistent scalar indexing for the candidate partition-key path.

## 2. Focused Coverage

- [x] 2.1 Add accepted-candidate coverage for top-level, nested, and escaped direct paths.
- [x] 2.2 Add rejection coverage for lifecycle, partition-key, projection, indexing, duplicate, and ambiguous candidates.
- [x] 2.3 Update affected materialized-view integration expectations without broadening emulator scope.

## 3. Repository Integration

- [x] 3.1 Apply the changelog classifier and document this internal disabled-by-default change in the PR template.
- [x] 3.2 Run focused unit tests, formatting checks, and diff review.
- [x] 3.3 Clarify that V1 query eligibility supports direct `=` predicates only and defers `IN`.
