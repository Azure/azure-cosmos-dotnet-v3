# Query routing in .NET V3

The [shared routing contract](https://github.com/Azure/azure-sdk-for-rust/blob/main/sdk/cosmos/docs/specs/0031-query-routing.md)
and [test plan](https://github.com/Azure/azure-sdk-for-rust/blob/main/sdk/cosmos/docs/specs/0032-query-routing-e2e-test-plan.md)
are authoritative for header selection, full-prefix PPK fallback, and preservation
of explicit scopes and continuation boundaries. This document covers .NET specifics.

## Implementation

- .NET supports Direct, Gateway V1 (Routing Gateway and Compute Gateway), and
  Gateway V2. Native ServiceInterop and gateway query plans are independent of
  data transport; routing consumes their ranges without additional SQL parsing.
- [RequestInvokerHandler](../Microsoft.Azure.Cosmos/src/Handler/RequestInvokerHandler.cs)
  resolves physical leaves and selects backend filters. PPK queries retain the
  full-prefix EPK fallback unless a stricter caller/continuation slice is needed.
- [QueryRangeUtils](../Microsoft.Azure.Cosmos/src/Query/Core/QueryRangeUtils.cs)
  and the query pipeline preserve leaf and continuation ranges. Clipping those
  execution ranges must not clip a redundant full-prefix backend fallback.
- [ThinClientTransportSerializer](../Microsoft.Azure.Cosmos/src/ThinClientTransportSerializer.cs)
  separates backend filters from Gateway V2 dispatch: PPK requests use physical-leaf
  proxy hashes even when the backend fallback spans partitions. Complete-PK requests
  use the PK-derived proxy EPK without backend range filtering.

## Validation

- See [CI setup and local commands](./builds-and-pipelines.md#query-routing-tests)
  for pipeline ownership and secret-variable preparation.
- MSTest categories: `QueryRoutingEmulator`, `QueryRoutingLive`, and the separately
  selectable `QueryRoutingCalibration`. Set `AZURE_COSMOS_QUERY_ROUTING_TEST_MODE`
  to `emulator` or `live`; `AZURE_COSMOS_QUERY_ROUTING_REQUIRED=true` makes missing
  prerequisites fail rather than skip.
- Emulator tests use isolated loopback fixtures, Direct/Gateway V1, both gateway
  endpoints, and native/gateway planning. Live tests use read-only prepared
  Hash V1/V2 and HPK fixtures with the EPK index enabled/disabled, including Direct,
  Gateway V1/V2, fixed total-query RU limits, and exact-result assertions.
- Live connection strings use
  `AZURE_COSMOS_QUERY_ROUTING_{V1,V2}_EPK_{OFF,ON}_CONNECTION_STRING`.
- Three HPK live cases are temporarily disabled by a known service issue in
  backend EPK-bound handling. Their comments identify the issue; re-enable
  them after its deployment. All other cases retain their assertions.
  To run only those cases locally, set
  `AZURE_COSMOS_QUERY_ROUTING_RUN_KNOWN_SVC_ISSUE=true` with live opt-in and
  filter `FullyQualifiedName~QueryRoutingLiveTests.AggregateRoutingAsync`.
  CI forces this diagnostic opt-in off. Failures retain their assertions and
  report activity IDs and page diagnostics; outgoing wire logs contain routing
  headers/tokens, never authorization metadata.
  Activity IDs and transport/planning checks use internal trace objects, not
  JSON parsed from rendered diagnostics.
