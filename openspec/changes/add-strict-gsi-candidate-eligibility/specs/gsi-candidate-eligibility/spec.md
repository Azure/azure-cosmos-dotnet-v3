## ADDED Requirements

### Requirement: Candidate lifecycle and consistency eligibility
The SDK SHALL consider a GSI candidate statically eligible only when its materialized-view state is Online and its normalized consistency level is Eventual.

#### Scenario: Online Eventual candidate
- **WHEN** a candidate is marked Online and is normalized as Eventual
- **THEN** lifecycle and consistency validation succeeds

#### Scenario: Candidate is not Online
- **WHEN** a candidate status is missing or is not Online
- **THEN** the SDK excludes the candidate

### Requirement: Exact projection eligibility
The SDK SHALL require exactly two unaliased direct source-property projections with unique flattened output names. One projection MUST equal the complete single source partition-key path, and the other output name MUST equal the candidate container partition-key property.

#### Scenario: Exact supported projection
- **WHEN** a definition directly projects the complete source partition key and one secondary property selected as the candidate partition key
- **THEN** projection validation succeeds

#### Scenario: Unsupported projection shape
- **WHEN** a definition uses a wildcard, alias, computed expression, partial source partition key, extra property, duplicate output, ambiguous output, or candidate partition-key mismatch
- **THEN** the SDK excludes the candidate

### Requirement: Partition-key eligibility
The SDK SHALL require the source and candidate containers to use one non-hierarchical Hash partition-key path, and the candidate path SHALL identify one flattened projected property.

#### Scenario: Hierarchical or multi-path partition key
- **WHEN** either container uses a hierarchical, multi-path, missing, or otherwise unsupported partition-key definition
- **THEN** the SDK excludes the candidate

### Requirement: Scalar index eligibility
The SDK SHALL require automatic Consistent indexing whose effective included scalar paths cover the candidate partition-key property.

#### Scenario: Candidate partition key is effectively included
- **WHEN** a matching included scalar path is more specific than every matching excluded path
- **THEN** index validation succeeds

#### Scenario: Candidate has no usable scalar index
- **WHEN** indexing is manual, non-Consistent, excluded, ambiguous, or represented only by composite, spatial, vector, or full-text indexes
- **THEN** the SDK excludes the candidate

### Requirement: Deterministic candidate discovery
The SDK SHALL return eligible candidates in source-reference order and SHALL return at most one candidate for each RID.

#### Scenario: Duplicate candidate references
- **WHEN** the source metadata references the same candidate RID more than once
- **THEN** the SDK evaluates and returns only the first occurrence

#### Scenario: Existing candidate bound
- **WHEN** the routing implementation defines a bounded candidate limit
- **THEN** discovery SHALL enforce that limit deterministically
