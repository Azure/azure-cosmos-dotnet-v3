//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Common;
    using Microsoft.Azure.Cosmos.Core.Trace;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Newtonsoft.Json;

    // Marking it as non-sealed in order to unit test it using Moq framework
    internal class GatewayStoreModel : IStoreModelExtension, IDisposable
    {
        private static readonly string sessionConsistencyAsString = ConsistencyLevel.Session.ToString();

        private readonly DocumentClientEventSource eventSource;

        internal readonly GlobalEndpointManager endpointManager;
        internal readonly ConsistencyLevel defaultConsistencyLevel;

        // The globalPartitionEndpointManager and sessionContainer are needed by ThinClientStoreModel
        // for partition-key-range resolution and session-token handling on the thin-client path.
        protected readonly GlobalPartitionEndpointManager globalPartitionEndpointManager;
        protected readonly ISessionContainer sessionContainer;

        // Caches to resolve the PartitionKeyRange from request. For Session Token Optimization.
        protected PartitionKeyRangeCache partitionKeyRangeCache;
        protected ClientCollectionCache clientCollectionCache;

        // Store Client to send requests to the gateway endpoint.
        // Marked protected so ThinClientStoreModel can dispatch through it when a request is
        // thin-client-enabled but not currently routable.
        protected GatewayStoreClient gatewayStoreClient;

        public GatewayStoreModel(
             GlobalEndpointManager endpointManager,
             ISessionContainer sessionContainer,
             ConsistencyLevel defaultConsistencyLevel,
             DocumentClientEventSource eventSource,
             JsonSerializerSettings serializerSettings,
             CosmosHttpClient httpClient,
             GlobalPartitionEndpointManager globalPartitionEndpointManager,
             bool useReducedControlPlaneRetries = false)
        {
            this.endpointManager = endpointManager;
            this.sessionContainer = sessionContainer;
            this.defaultConsistencyLevel = defaultConsistencyLevel;
            this.eventSource = eventSource;
            this.globalPartitionEndpointManager = globalPartitionEndpointManager;
            this.gatewayStoreClient = new GatewayStoreClient(
                httpClient,
                this.eventSource,
                globalPartitionEndpointManager,
                serializerSettings,
                useReducedControlPlaneRetries);

            this.globalPartitionEndpointManager.SetBackgroundConnectionPeriodicRefreshTask(
                this.MarkEndpointsToHealthyAsync);
        }

        public virtual async Task<DocumentServiceResponse> ProcessMessageAsync(DocumentServiceRequest request, CancellationToken cancellationToken = default)
        {
            DocumentServiceResponse response;

            await GatewayStoreModel.ApplySessionTokenAsync(
                request,
                this.defaultConsistencyLevel,
                this.sessionContainer,
                this.partitionKeyRangeCache,
                this.clientCollectionCache,
                this.endpointManager);
            try
            {
                if (request.ResourceType.Equals(ResourceType.Document) &&
                this.endpointManager.TryGetLocationForGatewayDiagnostics(request.RequestContext.LocationEndpointToRoute, out string regionName))
                {
                    request.RequestContext.RegionName = regionName;
                }

                // The PartitionKeyRange is resolved up-front when either per partition automatic
                // failover / circuit breaker needs it to pin the override location, or a subclass
                // (e.g. ThinClientStoreModel) always needs it for its own dispatch decision. The
                // location override is only applied when PPAF / PPCB is actually enabled.
                bool isPartitionLevelFailoverEnabled = this.IsPartitionLevelFailoverEnabled();
                // The gateway generates the plan; a supplied partition key scopes the query, not the plan's endpoint.
                if (request.OperationType != OperationType.QueryPlan
                    && this.ShouldResolvePartitionKeyRange()
                    && !ReplicatedResourceClient.IsMasterResource(request.ResourceType)
                    && (request.ResourceType.IsPartitioned() || request.ResourceType == ResourceType.StoredProcedure))
                {
                    (bool isSuccess, PartitionKeyRange partitionKeyRange) = await TryResolvePartitionKeyRangeAsync(
                        request: request,
                        sessionContainer: this.sessionContainer,
                        partitionKeyRangeCache: this.partitionKeyRangeCache,
                        clientCollectionCache: this.clientCollectionCache,
                        refreshCache: false);

                    request.RequestContext.ResolvedPartitionKeyRange = partitionKeyRange;

                    if (isPartitionLevelFailoverEnabled)
                    {
                        this.globalPartitionEndpointManager.TryAddPartitionLevelLocationOverride(request, false);
                    }
                }

                Uri physicalAddress = GatewayStoreClient.IsFeedRequest(request.OperationType)
                        ? this.GetFeedUri(request)
                        : this.GetEntityUri(request);

                // Distributed-transaction requests own their 449 (RetryWith) retry orchestration
                // (ClientRetryPolicy + DistributedTransactionCommitter), so they bypass the generic
                // client-side gateway 449 retry loop to keep that budget authoritative. The
                // x-ms-noretry-449 server-side opt-out header is applied at the Gateway V1 transport in
                // DispatchAsync (so thin-client fall-backs to Gateway V1 opt out too), not here.
                if (GatewayStoreModel.IsClientRetryWith449Applicable(request))
                {
                    response = await BackoffRetryUtility<DocumentServiceResponse>.ExecuteAsync(
                        () => this.DispatchAsync(request, physicalAddress, cancellationToken),
                        new GatewayRetryWithRetryPolicy(this.GetRetryWithWaitTimeInSeconds()),
                        cancellationToken);
                }
                else
                {
                    response = await this.DispatchAsync(request, physicalAddress, cancellationToken);
                }
            }
            catch (DocumentClientException exception)
            {
                if ((!ReplicatedResourceClient.IsMasterResource(request.ResourceType)) &&
                    GatewayStoreModel.IsSessionTokenCapturableErrorStatus(exception.StatusCode, exception.GetSubStatus()))
                {
                    await this.CaptureSessionTokenAndHandleSplitAsync(exception.StatusCode, exception.GetSubStatus(), request, exception.Headers);
                }

                throw;
            }

            await this.CaptureSessionTokenAndHandleSplitAsync(response.StatusCode, response.SubStatusCode, request, response.Headers);
            return response;
        }

        /// <summary>
        /// Determines whether the <see cref="PartitionKeyRange"/> should be resolved up-front for
        /// the request. The base gateway path only needs it when per partition automatic failover /
        /// circuit breaker is enabled. Subclasses (e.g. <see cref="ThinClientStoreModel"/>) override
        /// this to always resolve it when they need the PKR for their own dispatch.
        /// </summary>
        protected virtual bool ShouldResolvePartitionKeyRange()
        {
            return this.IsPartitionLevelFailoverEnabled();
        }

        /// <summary>
        /// Determines whether the generic client-side gateway 449 (<see cref="StatusCodes.RetryWith"/>)
        /// retry loop (<see cref="GatewayRetryWithRetryPolicy"/>) applies to the request.
        /// Distributed-transaction requests are excluded because they own their 449 retry orchestration
        /// (<see cref="ClientRetryPolicy"/> + the DistributedTransactionCommitter outer loop); wrapping
        /// them here would let this inner loop retry a coordinator 449 before the authoritative
        /// distributed-transaction budget is consulted.
        /// </summary>
        internal static bool IsClientRetryWith449Applicable(DocumentServiceRequest request)
        {
            return request.ResourceType != ResourceType.DistributedTransactionBatch;
        }

        /// <summary>
        /// Returns the total client-side budget, in seconds, for retrying 449
        /// (<see cref="StatusCodes.RetryWith"/>) responses. Strong consistency gets a larger budget
        /// because RetryWith is more likely under contention.
        /// </summary>
        private int GetRetryWithWaitTimeInSeconds()
        {
            return this.defaultConsistencyLevel == ConsistencyLevel.Strong
                ? GatewayRetryWithRetryPolicy.StrongWaitTimeInSeconds
                : GatewayRetryWithRetryPolicy.DefaultWaitTimeInSeconds;
        }

        /// <summary>
        /// Dispatches the request to the underlying transport. The base implementation sends the
        /// request through the gateway HTTP path. Subclasses (e.g. <see cref="ThinClientStoreModel"/>)
        /// override this seam to route to a different transport, while reusing the shared
        /// session-token, partition-key-range and split-handling logic in
        /// <see cref="ProcessMessageAsync"/>.
        /// </summary>
        protected virtual Task<DocumentServiceResponse> DispatchAsync(
            DocumentServiceRequest request,
            Uri physicalAddress,
            CancellationToken cancellationToken)
        {
            // Opt this Gateway V1 HTTP request out of the gateway's server-side 449 (RetryWith) retry
            // loop so the SDK is the single client-side authority for 449 retries (see
            // GatewayRetryWithRetryPolicy). The header is applied here — at the actual Gateway V1
            // transport — rather than in ProcessMessageAsync so that a thin-client request that
            // transparently falls back to this path (ThinClientStoreModel.DispatchAsync) also opts out,
            // while requests dispatched to the thin-client proxy (which has no server-side 449 loop) do
            // not carry the header.
            request.Headers.Set(HttpConstants.HttpHeaders.NoRetryOn449StatusCode, bool.TrueString);

            return this.gatewayStoreClient.InvokeAsync(
                request,
                request.ResourceType,
                physicalAddress,
                cancellationToken);
        }

        public virtual async Task<AccountProperties> GetDatabaseAccountAsync(Func<ValueTask<HttpRequestMessage>> requestMessage,
                                                        IClientSideRequestStatistics clientSideRequestStatistics,
                                                        CancellationToken cancellationToken = default)
        {
            AccountProperties databaseAccount = null;

            // Get the ServiceDocumentResource from the gateway.
            using (HttpResponseMessage responseMessage = await this.gatewayStoreClient.SendHttpAsync(
                requestMessage,
                ResourceType.DatabaseAccount,
                HttpTimeoutPolicyControlPlaneRead.Instance,
                clientSideRequestStatistics,
                cancellationToken))
            {
                using (DocumentServiceResponse documentServiceResponse = await ClientExtensions.ParseResponseAsync(responseMessage))
                {
                    databaseAccount = CosmosResource.FromStream<AccountProperties>(documentServiceResponse);
                }

                long longValue;
                if (responseMessage.Headers.TryGetValues(HttpConstants.HttpHeaders.MaxMediaStorageUsageInMB, out IEnumerable<string> headerValues) &&
                    (headerValues.Count() != 0))
                {
                    if (long.TryParse(headerValues.First(), out longValue))
                    {
                        databaseAccount.MaxMediaStorageUsageInMB = longValue;
                    }
                }

                if (responseMessage.Headers.TryGetValues(HttpConstants.HttpHeaders.CurrentMediaStorageUsageInMB, out headerValues) &&
                    (headerValues.Count() != 0))
                {
                    if (long.TryParse(headerValues.First(), out longValue))
                    {
                        databaseAccount.MediaStorageUsageInMB = longValue;
                    }
                }

                if (responseMessage.Headers.TryGetValues(HttpConstants.HttpHeaders.DatabaseAccountConsumedDocumentStorageInMB, out headerValues) &&
                   (headerValues.Count() != 0))
                {
                    if (long.TryParse(headerValues.First(), out longValue))
                    {
                        databaseAccount.ConsumedDocumentStorageInMB = longValue;
                    }
                }

                if (responseMessage.Headers.TryGetValues(HttpConstants.HttpHeaders.DatabaseAccountProvisionedDocumentStorageInMB, out headerValues) &&
                   (headerValues.Count() != 0))
                {
                    if (long.TryParse(headerValues.First(), out longValue))
                    {
                        databaseAccount.ProvisionedDocumentStorageInMB = longValue;
                    }
                }

                if (responseMessage.Headers.TryGetValues(HttpConstants.HttpHeaders.DatabaseAccountReservedDocumentStorageInMB, out headerValues) &&
                   (headerValues.Count() != 0))
                {
                    if (long.TryParse(headerValues.First(), out longValue))
                    {
                        databaseAccount.ReservedDocumentStorageInMB = longValue;
                    }
                }
            }

            return databaseAccount;
        }

        public void SetCaches(PartitionKeyRangeCache partitionKeyRangeCache,
            ClientCollectionCache clientCollectionCache)
        {
            this.clientCollectionCache = clientCollectionCache;
            this.partitionKeyRangeCache = partitionKeyRangeCache;
        }

        public void Dispose()
        {
            this.Dispose(true);
        }

        /// <summary>
        /// Determines whether a non-success response status permits capturing its session token.
        /// </summary>
        /// <remarks>
        /// A failed request still observes real replica progress, so its token remains a valid
        /// causal marker for these statuses. Every other error status, including throttles, gone,
        /// service unavailable, and <see cref="SubStatusCodes.ReadSessionNotAvailable"/>,
        /// carries no trustworthy progress and must not update the session container.
        /// Only error statuses are covered. Callers supply their own success term, because they reach
        /// this check from different response shapes.
        /// </remarks>
        internal static bool IsSessionTokenCapturableErrorStatus(
            HttpStatusCode? statusCode,
            SubStatusCodes subStatusCode)
        {
            return statusCode == HttpStatusCode.PreconditionFailed
                || statusCode == HttpStatusCode.Conflict
                || (statusCode == HttpStatusCode.NotFound && subStatusCode != SubStatusCodes.ReadSessionNotAvailable);
        }

        internal async Task CaptureSessionTokenAndHandleSplitAsync(
            HttpStatusCode? statusCode,
            SubStatusCodes subStatusCode,
            DocumentServiceRequest request,
            INameValueCollection responseHeaders)
        {
            // Exceptionless can try to capture session token from CompleteResponse
            if (request.IsValidStatusCodeForExceptionlessRetry((int)statusCode, subStatusCode))
            {
                // Not capturing on master resources
                if (ReplicatedResourceClient.IsMasterResource(request.ResourceType))
                {
                    return;
                }

                // Only capturing on 409, 412, 404 && !1002
                if (!GatewayStoreModel.IsSessionTokenCapturableErrorStatus(statusCode, subStatusCode))
                {
                    return;
                }
            }

            if (request.ResourceType == ResourceType.Collection && request.OperationType == OperationType.Delete)
            {
                string resourceId;

                if (request.IsNameBased)
                {
                    resourceId = responseHeaders[HttpConstants.HttpHeaders.OwnerId];
                }
                else
                {
                    resourceId = request.ResourceId;
                }

                this.sessionContainer.ClearTokenByResourceId(resourceId);
            }
            else
            {
                this.sessionContainer.SetSessionToken(request, responseHeaders);
                await PartitionKeyRangeCache.RefreshRoutingCacheIfPartitionMovedAsync(
                    this.partitionKeyRangeCache,
                    request.RequestContext.ResolvedCollectionRid,
                    request.RequestContext.ResolvedPartitionKeyRange?.Id,
                    responseHeaders[HttpConstants.HttpHeaders.PartitionKeyRangeId],
                    NoOpTrace.Singleton);
            }
        }

        /// <summary>
        /// Determines whether a session token applies to a request, given the consistency in effect
        /// and the request's write/multi-master characteristics.
        /// </summary>
        /// <param name="defaultConsistencyLevel">The account's default consistency level.</param>
        /// <param name="requestConsistencyLevel">
        /// The raw per-request consistency header value, or null/empty when the request does not
        /// override consistency. Only read and batch requests may override it.
        /// </param>
        /// <param name="isReadOrBatchRequest">Whether the request is read-only or a batch.</param>
        /// <param name="isMultiMasterEnabled">Whether the request can use multiple write locations.</param>
        /// <remarks>
        /// Takes scalars rather than a <see cref="DocumentServiceRequest"/> so callers that have no
        /// request to hand can share this policy instead of duplicating it.
        /// </remarks>
        internal static bool IsSessionTokenApplicable(
            ConsistencyLevel defaultConsistencyLevel,
            string requestConsistencyLevel,
            bool isReadOrBatchRequest,
            bool isMultiMasterEnabled)
        {
            // Only read requests can have their consistency modified
            bool requestHasConsistencySet = !string.IsNullOrEmpty(requestConsistencyLevel) && isReadOrBatchRequest;

            bool sessionConsistencyApplies =
                (!requestHasConsistencySet && defaultConsistencyLevel == ConsistencyLevel.Session) ||
                (requestHasConsistencySet
                    && string.Equals(requestConsistencyLevel, GatewayStoreModel.sessionConsistencyAsString, StringComparison.OrdinalIgnoreCase));

            // Only apply the session token in case of session consistency and the request is read only or read/write on multimaster
            return sessionConsistencyApplies
                && (isReadOrBatchRequest || isMultiMasterEnabled);
        }

        internal static async Task ApplySessionTokenAsync(
            DocumentServiceRequest request,
            ConsistencyLevel defaultConsistencyLevel,
            ISessionContainer sessionContainer,
            PartitionKeyRangeCache partitionKeyRangeCache,
            CollectionCache clientCollectionCache,
            IGlobalEndpointManager globalEndpointManager)
        {
            if (request.Headers == null)
            {
                Debug.Fail("DocumentServiceRequest does not have headers.");
                return;
            }

            // Master resource operations don't require session token.
            if (GatewayStoreModel.IsMasterOperation(request.ResourceType, request.OperationType) 
                || DistributedTransactionConstants.IsDistributedTransactionRequest(request.OperationType, request.ResourceType))
            {
                if (!string.IsNullOrEmpty(request.Headers[HttpConstants.HttpHeaders.SessionToken]))
                {
                    request.Headers.Remove(HttpConstants.HttpHeaders.SessionToken);
                }

                return;
            }

            if (!string.IsNullOrEmpty(request.Headers[HttpConstants.HttpHeaders.SessionToken]))
            {
                return; // User is explicitly controlling the session.
            }

            if (!GatewayStoreModel.IsSessionTokenApplicable(request, defaultConsistencyLevel, globalEndpointManager))
            {
                return;
            }

            (bool isSuccess, string sessionToken) = await GatewayStoreModel.TryResolveSessionTokenAsync(
                request,
                sessionContainer,
                partitionKeyRangeCache,
                clientCollectionCache);

            if (isSuccess && !string.IsNullOrEmpty(sessionToken))
            {
                request.Headers[HttpConstants.HttpHeaders.SessionToken] = sessionToken;
            }
        }

        /// <summary>
        /// Only apply the session token in case of session consistency and the request is read only or read/write on multimaster.
        /// Shared with <see cref="ThinClientStoreModel"/> so both paths agree on when a session token is sent.
        /// </summary>
        internal static bool IsSessionTokenApplicable(
            DocumentServiceRequest request,
            ConsistencyLevel defaultConsistencyLevel,
            IGlobalEndpointManager globalEndpointManager)
        {
            string requestConsistencyLevel = request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel];
            bool isReadOrBatchRequest = request.IsReadOnlyRequest || request.OperationType == OperationType.Batch;
            bool requestHasConsistencySet = !string.IsNullOrEmpty(requestConsistencyLevel) && isReadOrBatchRequest; // Only read requests can have their consistency modified
            
            bool sessionConsistencyApplies =
                (!requestHasConsistencySet && defaultConsistencyLevel == ConsistencyLevel.Session) ||
                (requestHasConsistencySet
                    && string.Equals(requestConsistencyLevel, GatewayStoreModel.sessionConsistencyAsString, StringComparison.OrdinalIgnoreCase));

            bool isMultiMasterEnabledForRequest = globalEndpointManager.CanUseMultipleWriteLocations(request);

            return sessionConsistencyApplies
                && (isReadOrBatchRequest
                    || isMultiMasterEnabledForRequest);
        }

        internal static async Task<Tuple<bool, string>> TryResolveSessionTokenAsync(
            DocumentServiceRequest request,
            ISessionContainer sessionContainer,
            PartitionKeyRangeCache partitionKeyRangeCache,
            CollectionCache clientCollectionCache)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (sessionContainer == null)
            {
                throw new ArgumentNullException(nameof(sessionContainer));
            }

            if (partitionKeyRangeCache == null)
            {
                throw new ArgumentNullException(nameof(partitionKeyRangeCache));
            }

            if (clientCollectionCache == null)
            {
                throw new ArgumentNullException(nameof(clientCollectionCache));
            }

            if (request.ResourceType.IsPartitioned())
            {
                (bool isSuccess, PartitionKeyRange partitionKeyRange) = await TryResolvePartitionKeyRangeAsync(
                    request: request,
                    sessionContainer: sessionContainer,
                    partitionKeyRangeCache: partitionKeyRangeCache,
                    clientCollectionCache: clientCollectionCache,
                    refreshCache: false);

                if (isSuccess && sessionContainer is SessionContainer gatewaySessionContainer)
                {
                    request.RequestContext.ResolvedPartitionKeyRange = partitionKeyRange;
                    string localSessionToken = gatewaySessionContainer.ResolvePartitionLocalSessionTokenForGateway(request, partitionKeyRange.Id);
                    if (!string.IsNullOrEmpty(localSessionToken))
                    {
                        return new Tuple<bool, string>(true, localSessionToken);
                    }
                }
            }

            return new Tuple<bool, string>(false, null);
        }

        protected bool IsPartitionLevelFailoverEnabled()
        {
            return this.globalPartitionEndpointManager.IsPartitionLevelCircuitBreakerEnabled()
                || this.globalPartitionEndpointManager.IsPartitionLevelAutomaticFailoverEnabled();
        }

        internal static async Task<Tuple<bool, PartitionKeyRange>> TryResolvePartitionKeyRangeAsync(
            DocumentServiceRequest request,
            ISessionContainer sessionContainer,
            PartitionKeyRangeCache partitionKeyRangeCache,
            CollectionCache clientCollectionCache,
            bool refreshCache)
        {
            if (refreshCache)
            {
                request.ForceMasterRefresh = true;
                request.ForceNameCacheRefresh = true;
            }

            PartitionKeyRange partitonKeyRange = null;
            ContainerProperties collection = await clientCollectionCache.ResolveCollectionAsync(
                request,
                CancellationToken.None,
                NoOpTrace.Singleton);

            string partitionKeyString = request.Headers[HttpConstants.HttpHeaders.PartitionKey];
            if (partitionKeyString != null)
            {
                CollectionRoutingMap collectionRoutingMap = await partitionKeyRangeCache.TryLookupAsync(
                    collectionRid: collection.ResourceId,
                    previousValue: null,
                    request: request,
                    NoOpTrace.Singleton);

                if (refreshCache && collectionRoutingMap != null)
                {
                    collectionRoutingMap = await partitionKeyRangeCache.TryLookupAsync(
                        collectionRid: collection.ResourceId,
                        previousValue: collectionRoutingMap,
                        request: request,
                        NoOpTrace.Singleton);
                }

                if (collectionRoutingMap != null)
                {
                    partitonKeyRange = AddressResolver.TryResolveServerPartitionByPartitionKey(
                        request: request,
                        partitionKeyString: partitionKeyString,
                        collectionCacheUptoDate: false,
                        collection: collection,
                        routingMap: collectionRoutingMap);
                }
            }
            else if (request.PartitionKeyRangeIdentity != null)
            {
                PartitionKeyRangeIdentity partitionKeyRangeId = request.PartitionKeyRangeIdentity;
                partitonKeyRange = await partitionKeyRangeCache.TryGetPartitionKeyRangeByIdAsync(
                    collection.ResourceId,
                    partitionKeyRangeId.PartitionKeyRangeId,
                    NoOpTrace.Singleton,
                    refreshCache);
            }
            else if (request.RequestContext.ResolvedPartitionKeyRange != null)
            {
                partitonKeyRange = request.RequestContext.ResolvedPartitionKeyRange;
            }

            if (partitonKeyRange == null)
            {
                if (refreshCache)
                {
                    return new Tuple<bool, PartitionKeyRange>(false, null);
                }

                // need to refresh cache. Maybe split happened.
                return await GatewayStoreModel.TryResolvePartitionKeyRangeAsync(
                    request: request,
                    sessionContainer: sessionContainer,
                    partitionKeyRangeCache: partitionKeyRangeCache,
                    clientCollectionCache: clientCollectionCache,
                    refreshCache: true);
            }

            return new Tuple<bool, PartitionKeyRange>(true, partitonKeyRange);
        }

        /// <summary>
        /// Attempts to mark the unhealthy endpoints for a faulty partition to healthy state, un-deterministically. This is done
        /// specifically for the gateway mode to get the faulty partition failed back to the original location.
        /// </summary>
        /// <param name="pkRangeUriMappings">A dictionary mapping partition key ranges to their corresponding collection resource ID, original failed location, and health status.</param>
        public Task MarkEndpointsToHealthyAsync(
            Dictionary<PartitionKeyRange, Tuple<string, Uri, TransportAddressHealthState.HealthStatus>> pkRangeUriMappings)
        {
            foreach (PartitionKeyRange pkRange in pkRangeUriMappings?.Keys)
            {
                string collectionRid = pkRangeUriMappings[pkRange].Item1;
                Uri originalFailedLocation = pkRangeUriMappings[pkRange].Item2;

                DefaultTrace.TraceVerbose("Un-deterministically marking the original failed endpoint: {0}, for the PkRange: {1}, collectionRid: {2} back to healthy.",
                    originalFailedLocation,
                    pkRange.Id,
                    collectionRid);

                pkRangeUriMappings[pkRange] = new Tuple<string, Uri, TransportAddressHealthState.HealthStatus>(collectionRid, originalFailedLocation, TransportAddressHealthState.HealthStatus.Connected);
            }

            return Task.CompletedTask;
        }

        // DEVNOTE: This can be replace with ReplicatedResourceClient.IsMasterOperation on next Direct sync
        internal static bool IsMasterOperation(
            ResourceType resourceType,
            OperationType operationType)
        {
            // Stored procedures, trigger, and user defined functions CRUD operations are done on
            // master so they do not require the session token. Stored procedures execute is not a master operation
            return ReplicatedResourceClient.IsMasterResource(resourceType) ||
                   GatewayStoreModel.IsStoredProcedureCrudOperation(resourceType, operationType) ||
                   resourceType == ResourceType.Trigger ||
                   resourceType == ResourceType.UserDefinedFunction ||
                   operationType == OperationType.QueryPlan;
        }

        internal static bool IsStoredProcedureCrudOperation(
            ResourceType resourceType,
            OperationType operationType)
        {
            return resourceType == ResourceType.StoredProcedure &&
                   operationType != Documents.OperationType.ExecuteJavaScript;
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (this.gatewayStoreClient != null)
                {
                    try
                    {
                        this.gatewayStoreClient.Dispose();
                    }
                    catch (Exception exception)
                    {
                        DefaultTrace.TraceWarning("Exception {0} thrown during dispose of HttpClient, this could happen if there are inflight request during the dispose of client",
                            exception.Message);
                    }

                    this.gatewayStoreClient = null;
                }
            }
        }

        internal Uri GetEntityUri(DocumentServiceRequest entity)
        {
            string contentLocation = entity.Headers[HttpConstants.HttpHeaders.ContentLocation];

            if (!string.IsNullOrEmpty(contentLocation))
            {
                return new Uri(this.endpointManager.ResolveServiceEndpoint(entity), new Uri(contentLocation).AbsolutePath);
            }

            return new Uri(this.endpointManager.ResolveServiceEndpoint(entity), PathsHelper.GeneratePath(entity.ResourceType, entity, false));
        }

        internal Uri GetFeedUri(DocumentServiceRequest request)
        {
            return new Uri(this.endpointManager.ResolveServiceEndpoint(request), PathsHelper.GeneratePath(request.ResourceType, request, true));
        }

        public Task OpenConnectionsToAllReplicasAsync(string databaseName, string containerLinkUri, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
