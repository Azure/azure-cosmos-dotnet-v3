# LeaseNotFound Quorum Short-Circuit

**Status:** Proposed  
**Scope:** Direct-mode Strong reads  
**Baseline test:** `LeaseNotFoundAcrossThreeRegionsWithoutHedgingDiagnosticsTest` remains unchanged

## Problem

A 410 with substatus 1022 (`LeaseNotFound`) means that the contacted replica no longer owns a valid lease for the partition. The intended behavior is to leave the local replica/address retry loop quickly and trigger regional failover.

Today, the original `LeaseNotFoundException` can be consumed by `StoreReader` and represented as an invalid `StoreResult`. When the local quorum cannot be formed, the Strong-read path performs another replica pass with a forced address refresh. A primary 410/1022 can later be converted to a generic `GoneException`, which causes `GoneAndRetryWithRequestRetryPolicy` to use its normal Gone retry budget instead of the specialized LeaseNotFound short-circuit.

This can produce a large number of immediate or concurrent local retries. The production diagnostic contained 573 Direct 410/1022 responses in about 39.7 seconds. A no-hedging reproduction contained 422 Direct 410/1022 responses in about 120.7 seconds, split across two approximately 60-second Direct transport attempts.

Outer Gone backoffs exist, but the backoff windows are used for in-backoff alternate-region work. Within each regional attempt, replica fan-out, forced address refresh, primary fallback, and the alternate-region request continue issuing work. As a result, diagnostics show continuous traffic despite the nominal backoff sequence.

## Impact

The retry amplification consumes resources across both client and service:

- repeated RNTBD requests and channel acquisition;
- repeated address resolution and force-refresh traffic;
- connection, request serialization, authorization, tracing, and diagnostics work;
- async scheduling and CPU pressure on client and application hosts;
- additional backend load on replicas that are already reporting lease loss;
- larger diagnostic payloads and slower failure completion.

## Goal

Short-circuit a regional Direct Strong read once 410/1022 reaches an authoritative failure threshold.

The failure is authoritative when either condition is true:

1. the primary returns 410/1022; or
2. the number of distinct secondary replicas returning 410/1022 reaches the required read quorum $R$.

For a four-replica set, $R=2$. For a five-replica set, $R=3$. A single secondary 410/1022 must not fail the request on its own.

## Proposed path

1. Preserve the original `LeaseNotFoundException` when a primary read receives 410/1022, instead of replacing it with a generic `GoneException`.
2. Track distinct secondary replica URIs returning 410/1022 for the current regional operation. Repeated responses from the same physical replica count once.
3. Compare the distinct-secondary count with the existing `replicaCountToRead` supplied to the Strong-read path. That value is already the read quorum $R$ calculated by `ConsistencyReader`.
4. If the primary reports LeaseNotFound, or the secondary count reaches $R$, rethrow the original exception before starting another local replica pass, force refresh, primary fallback, or alternate-region retry for that condition.
5. Keep the tracking isolated by logical region and operation so failures from different regions or requests cannot be combined.
6. Harden `GoneAndRetryWithRequestRetryPolicy.IsGoneWithLeaseNotFound` to inspect a thrown `DocumentClientException`'s own status and substatus. This is a defensive fallback for any remaining wrapped 410/1022 path.
7. The existing policy then converts 410/1022 to 503/1022 and `ClientRetryPolicy` performs the normal regional failover without consuming the local Gone retry budget.

Calls in the same parallel batch may already be in flight and can still complete. The requirement is to stop starting additional local batches or refresh/retry cycles after the authoritative threshold is reached.

## Non-goals

- Do not short-circuit on the first secondary 410/1022.
- Do not change 410 handling for unrelated substatuses.
- Do not redesign the public retry configuration or cross-region availability strategy.
- Do not modify `CosmosAvailabilityStrategyTests` or `LeaseNotFoundAcrossThreeRegionsWithoutHedgingDiagnosticsTest`; it remains the reproduction baseline.

## Validation

Add focused coverage outside the baseline class for:

- immediate primary 410/1022 propagation;
- $R$ distinct secondary replicas causing propagation;
- repeated responses from one secondary counting once;
- fewer than $R$ secondary failures allowing continued quorum evaluation;
- $R=2$ and $R=3$ replica-set scenarios;
- reset/isolation across regions and operations;
- no forced address-refresh pass after the threshold is reached;
- final 503/1022 regional-failover handoff;
- no normal Gone exponential retry burst after the LeaseNotFound threshold.

The existing reproduction should then retain only the initial in-flight calls needed to establish the condition, followed by immediate regional failover, rather than hundreds of local 410/1022 responses. 
