# Distributed Transaction (DTX) Retry & Idempotency Token Behavior

This document summarizes when the .NET SDK retries or does not retry distributed transaction (`DistributedWriteTransaction` and `DistributedReadTransaction`) requests, which retry layer handles each outcome, and when a new idempotency token is generated versus replayed.

## Idempotency Token Rule

`DistributedTransactionServerRequest.RotateIdempotencyToken(Guid.NewGuid())` generates a **new** idempotency token in **only two situations**:

1. The **initial commit attempt**.
2. An **outer-loop retry after HTTP `452` (`TransactionAborted`) with JSON `"isRetriable": true`** (including when a `207 MultiStatus` response promotes a `452` operation status). Rotating the token also creates a fresh `DistributedTransactionDispatchTracker` (for write DTX), resetting `x-ms-cosmos-internal-is-dtx-retry` and `x-ms-cosmos-internal-is-dtx-cross-region-redirect` to `False`.

**In every other retry case, the same idempotency token is replayed**, preserving server-side duplicate detection and retaining the same `DistributedTransactionDispatchTracker` across write retries.

*(Calling `ExecuteTransactionAsync` more than once on the same `DistributedWriteTransaction` or `DistributedReadTransaction` instance throws `InvalidOperationException`; constructing a new transaction instance always starts with a new token.)*

## Retry Pipeline Overview

1. **Outer loop (`DistributedTransactionCommitter.ExecuteCommitWithRetryAsync`)**: Handles non-2xx responses whose JSON payload sets `"isRetriable": true`.
2. **Inner loop (`ClientRetryPolicy` + `ResourceThrottleRetryPolicy`)**: Handles bodyless envelope failures (for DTX, a zero-length seekable `Content` stream counts as no body), DTX infrastructure `500` substatus failures, throttling, endpoint failover, and AAD CAE token revocation.
3. **HTTP transport layer (`CosmosHttpClientCore.SendHttpHelperAsync`)**: Always uses `HttpTimeoutPolicyDefault.Instance` (3 attempts × 65s timeout; `ShouldRetryBasedOnResponse == false`).
4. **Excluded mechanisms**:
   - `GatewayStoreModel` bypasses `GatewayRetryWithRetryPolicy` for `ResourceType.DistributedTransactionBatch` (and sends `x-ms-noretry-449: true` on Gateway V1).
   - Cross-region hedging (`CrossRegionHedgingAvailabilityStrategy`) is disabled because `ResourceType != Document`.
   - `ClientRetryPolicy` forces `isReadRequest = false` and `canUseMultipleWriteLocations = false` for all DTX requests (both read and write), keeping coordinator traffic routed to write regions.

## Retry & Idempotency Token Matrix

| Scenario (HTTP / Substatus / Exception) | Body / `isRetriable` | Retried? | Layer | Idempotency Token | Budget & Backoff / Notes |
|---|---|---|---|---|---|
| **`452` (`TransactionAborted`)** | JSON `isRetriable: true` | **Yes** | Outer (`DistributedTransactionCommitter`) | **New** | `MaxRetryAttemptsOnAbortedTransactions` (default 10) & `MaxRetryWaitTimeOnAbortedTransactions` (default 30s); `max(Retry-After, exp backoff 1s base, max exp 5, ±25% jitter)`. Resets dispatch tracker. |
| **`452` (`TransactionAborted`)** | No body, or `isRetriable: false`/absent | **No** | — | — | Returned as-is. |
| **Any other non-2xx** (e.g., `408`, `449/5352`, `429/3200`, `500`, `207` promoted) | JSON `isRetriable: true` | **Yes** | Outer (`DistributedTransactionCommitter`) | **Same** | Same outer budget (10 attempts / 30s default) & backoff. *(If `207` promotes `452`, token rotates to **New**.)* |
| **2xx with malformed / unmappable body** (converted to `500`) | Wire `isRetriable: true` | **Yes** | Outer (`DistributedTransactionCommitter`) | **Same** | Same outer budget; if wire `isRetriable` is `false`/absent, **No** retry. |
| **`408` (`RequestTimeout`)** *(incl. 65s write timeout → `408` in `TransportHandler`)* | No body (or empty seekable stream) | **Yes** | Inner (`ClientRetryPolicy`) | **Same** | Up to 10 retries (shared with `449/5352`); delay = `Retry-After ?? 1s`. Does not mark endpoint unavailable. |
| **`449/5352` (`DtcCoordinatorRaceConflict`)** | No body (or empty seekable stream) | **Yes** | Inner (`ClientRetryPolicy`) | **Same** | Shares 10-retry budget with `408`; delay = `Retry-After ?? 1s`. `GatewayRetryWithRetryPolicy` is bypassed. |
| **`449` (any other substatus)** | No body, or `isRetriable: false` | **No** | — | — | Not retried in inner loop; outer retries only if `isRetriable: true`. |
| **`429/3200` (`RUBudgetExceeded`)** | No body (or empty seekable stream) | **Yes** | Inner (`ResourceThrottleRetryPolicy`) | **Same** | `MaxRetryAttemptsOnThrottledRequests` & `MaxRetryWaitTimeInSeconds`; honors `Retry-After`. |
| **`429/3200` (`RUBudgetExceeded`)** | JSON body present, `isRetriable: false` | **No** | — | — | Inner defers body-bearing `429/3200` to outer loop; outer stops when `isRetriable: false`. |
| **`429` (substatus `!= 3200`)** | Any | **Yes** | Inner (`ResourceThrottleRetryPolicy`) | **Same** | Falls through `ShouldRetryDtxRequest` to `ResourceThrottleRetryPolicy`. |
| **`500` with `5411` / `5412` / `5413`** *(Ledger / AccountConfig / Dispatch failure)* | Any | **Yes** | Inner (`ClientRetryPolicy`) | **Same** | Separate budget of 9 retries; exp backoff (`100ms` base, `5s` cap, max exp `6`, ±25% jitter). |
| **`500` (any other substatus)** | No body, or `isRetriable: false` | **No** | — | — | Generic read-500 failover is skipped for DTX (both read & write). |
| **`HttpRequestException`** or **`403/3` (`WriteForbidden`)** | N/A / Any | **Yes** | Inner (`ClientRetryPolicy`) | **Same** | Up to 120 retries if `EnableEndpointDiscovery` is `true` (marks endpoint unavailable & refreshes). |
| **`404/1002` (`ReadSessionNotAvailable`)** | Any | **Yes** | Inner (`ClientRetryPolicy`) | **Same** | Up to 2 retries if `EnableEndpointDiscovery` is `true`. |
| **`503` (`ServiceUnavailable`)** or **`410/1022` (`LeaseNotFound`)** | No body, or `isRetriable: false` | **Conditional** | Inner (`ClientRetryPolicy`) | **Same** | **Yes (max 1 retry)** only if PPAF is enabled **and** `PreferredLocationCount > 1`; otherwise **No**. |
| **`401` (`Unauthorized`) + AAD CAE revocation** | Any | **Yes** | Inner (`ClientRetryPolicy`) | **Same** | Max 1 retry if CAE is enabled and using `TokenCredential`; otherwise **No**. |
| **HTTP 65s timeout / `HttpRequestException` / `WebException`** *(Read DTX only)* | N/A | **Yes** | HTTP (`CosmosHttpClientCore`) | **Same** | Up to 2 retries (`HttpTimeoutPolicyDefault`: 3 × 65s; 0s, 1s, 0s delays) because `IsReadOnlyRequest == true`. |
| **Pre-connect `WebException`** *(Write DTX)* | N/A | **Yes** | HTTP (`CosmosHttpClientCore`) | **Same** | Up to 2 retries when `WebExceptionUtility.IsWebExceptionRetriable` is `true`. |
| **2xx (valid response)** *(incl. `200/5425` → `304`)* | Valid JSON | **No** | — | — | Success; returned immediately. |
| **`400` (`5405`–`5410`), `403/1008`, `404` (`!= 1002`), `409`, `412`, `413`** | No body, or `isRetriable: false` | **No** | — | — | Terminal failure; returned as-is. |
| **Caller `CancellationToken` cancelled** (`OperationCanceledException`) | N/A | **No** | — | — | Propagates immediately; latest dispatched token stays exposed on transaction. |
| **Unhandled exceptions** / **Reusing transaction instance** | N/A | **No** | — | — | Propagates / throws `InvalidOperationException` (single-use). |

## Source References

- `Microsoft.Azure.Cosmos/src/DistributedTransaction/DistributedTransactionCommitter.cs`
- `Microsoft.Azure.Cosmos/src/DistributedTransaction/DistributedTransactionServerRequest.cs`
- `Microsoft.Azure.Cosmos/src/DistributedTransaction/DistributedTransactionResponse.cs`
- `Microsoft.Azure.Cosmos/src/DistributedTransaction/DistributedTransactionDispatchTracker.cs`
- `Microsoft.Azure.Cosmos/src/DistributedTransaction/DistributedTransactionRetryHelpers.cs`
- `Microsoft.Azure.Cosmos/src/ClientRetryPolicy.cs`
- `Microsoft.Azure.Cosmos/src/ResourceThrottleRetryPolicy.cs`
- `Microsoft.Azure.Cosmos/src/GatewayStoreModel.cs`
- `Microsoft.Azure.Cosmos/src/HttpClient/HttpTimeoutPolicy.cs`
- `Microsoft.Azure.Cosmos/src/HttpClient/CosmosHttpClientCore.cs`
- `Microsoft.Azure.Cosmos/src/Handler/TransportHandler.cs`
