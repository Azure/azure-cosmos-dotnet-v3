//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Routing
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Common;
    using Microsoft.Azure.Cosmos.Core.Trace;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Routing;

    internal class PartitionKeyRangeCache : IRoutingMapProvider, ICollectionRoutingMapCache
    {
        private const string PageSizeString = "-1";

        private readonly AsyncCacheNonBlocking<string, CollectionRoutingMap> routingMapCache;
        // AsyncCacheNonBlocking serializes initialization and refresh callbacks per collection RID.
        // This sibling cache therefore only holds the uncommitted pages belonging to that single
        // callback generation; ownership-aware removal prevents an older generation from clearing
        // a newer one if the async-cache implementation ever replaces an entry between callbacks.
        private readonly ConcurrentDictionary<string, PartitionKeyRangeChangeFeedState> inProgressChangeFeedStates;

        private readonly ICosmosAuthorizationTokenProvider authorizationTokenProvider;
        private readonly IStoreModel storeModel;
        private readonly CollectionCache collectionCache;
        private readonly IGlobalEndpointManager endpointManager;
        private readonly bool useLengthAwareRangeComparer;
        private readonly MetadataHedgingStrategy metadataHedgingStrategy;

        public PartitionKeyRangeCache(
            ICosmosAuthorizationTokenProvider authorizationTokenProvider,
            IStoreModel storeModel,
            CollectionCache collectionCache,
            IGlobalEndpointManager endpointManager,
            bool useLengthAwareRangeComparer,
            bool enableAsyncCacheExceptionNoSharing = true,
            MetadataHedgingStrategy metadataHedgingStrategy = null)
        {
            this.routingMapCache = new AsyncCacheNonBlocking<string, CollectionRoutingMap>(
                    keyEqualityComparer: StringComparer.Ordinal,
                    enableAsyncCacheExceptionNoSharing: enableAsyncCacheExceptionNoSharing);
            this.inProgressChangeFeedStates = new ConcurrentDictionary<string, PartitionKeyRangeChangeFeedState>(StringComparer.Ordinal);
            this.authorizationTokenProvider = authorizationTokenProvider;
            this.storeModel = storeModel;
            this.collectionCache = collectionCache;
            this.endpointManager = endpointManager;
            this.useLengthAwareRangeComparer = useLengthAwareRangeComparer;
            this.metadataHedgingStrategy = metadataHedgingStrategy;
        }

        public virtual async Task<IReadOnlyList<PartitionKeyRange>> TryGetOverlappingRangesAsync(
            string collectionRid,
            Range<string> range,
            ITrace trace,
            bool forceRefresh = false)
        {
            using (ITrace childTrace = trace.StartChild("Try Get Overlapping Ranges", TraceComponent.Routing, Tracing.TraceLevel.Info))
            {
                Debug.Assert(ResourceId.TryParse(collectionRid, out ResourceId collectionRidParsed), "Could not parse CollectionRid from ResourceId.");

                CollectionRoutingMap routingMap = await this.TryLookupAsync(
                    collectionRid: collectionRid,
                    previousValue: null,
                    request: null,
                    trace: childTrace);

                if (forceRefresh && routingMap != null)
                {
                    routingMap = await this.TryLookupAsync(
                        collectionRid: collectionRid,
                        previousValue: routingMap,
                        request: null,
                        trace: childTrace);
                }

                if (routingMap == null)
                {
                    DefaultTrace.TraceWarning(string.Format("Routing Map Null for collection: {0} for range: {1}, forceRefresh:{2}", collectionRid, range.ToString(), forceRefresh));
                    return null;
                }

                return routingMap.GetOverlappingRanges(range);
            }
        }

        /// <summary>
        /// Force-refreshes the routing cache for a single collection when the partition key range the server
        /// actually served differs from the range the client resolved for the request — i.e. the partition
        /// moved (split/merge) to a range the client did not know about. If the ids match, or any input is
        /// missing, this is a no-op.
        /// </summary>
        /// <remarks>
        /// The method only detects the move and issues the refresh; the caller decides which responses to feed in
        /// and how to handle a refresh failure. The returned task carries any failure so a caller can await and
        /// retry, or ignore it. The method is stateless and safe to call concurrently. A caller that processes many
        /// operations at once and wants repeated moves to the same range to refresh only once should dedupe the
        /// distinct (collection, served range) pairs itself and call this once per distinct pair.
        /// </remarks>
        public static Task RefreshRoutingCacheIfPartitionMovedAsync(
            PartitionKeyRangeCache partitionKeyRangeCache,
            string collectionResourceId,
            string clientResolvedPartitionKeyRangeId,
            string serverServedPartitionKeyRangeId,
            ITrace trace)
        {
            if (partitionKeyRangeCache == null
                || string.IsNullOrEmpty(collectionResourceId)
                || string.IsNullOrEmpty(clientResolvedPartitionKeyRangeId)
                || string.IsNullOrWhiteSpace(serverServedPartitionKeyRangeId)
                || serverServedPartitionKeyRangeId.Equals(clientResolvedPartitionKeyRangeId, StringComparison.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }

            // The request ended up on a different partition unknown to the client, so refresh the caches.
            return partitionKeyRangeCache.TryGetPartitionKeyRangeByIdAsync(
                collectionResourceId,
                serverServedPartitionKeyRangeId,
                trace ?? NoOpTrace.Singleton,
                forceRefresh: true);
        }

        public virtual async Task<PartitionKeyRange> TryGetPartitionKeyRangeByIdAsync(
            string collectionResourceId,
            string partitionKeyRangeId,
            ITrace trace,
            bool forceRefresh = false)
        {
            Debug.Assert(ResourceId.TryParse(collectionResourceId, out _), "Could not parse CollectionRid from ResourceId.");

            CollectionRoutingMap routingMap = await this.TryLookupAsync(
                collectionRid: collectionResourceId,
                previousValue: null,
                request: null,
                trace: trace);

            if (forceRefresh && routingMap != null)
            {
                routingMap = await this.TryLookupAsync(
                    collectionRid: collectionResourceId,
                    previousValue: routingMap,
                    request: null,
                    trace: trace);
            }

            if (routingMap == null)
            {
                DefaultTrace.TraceInformation(string.Format("Routing Map Null for collection: {0}, PartitionKeyRangeId: {1}, forceRefresh:{2}", collectionResourceId, partitionKeyRangeId, forceRefresh));
                return null;
            }

            return routingMap.TryGetRangeByPartitionKeyRangeId(partitionKeyRangeId);
        }

        internal async Task<IReadOnlyList<PartitionKeyRange>> TryGetAllRangesAsync(
            string collectionRid,
            ITrace trace,
            bool forceRefresh)
        {
            using (ITrace childTrace = trace.StartChild("Try Get All Ranges", TraceComponent.Routing, Tracing.TraceLevel.Info))
            {
                CollectionRoutingMap routingMap = await this.TryLookupAsync(
                    collectionRid,
                    previousValue: null,
                    request: null,
                    trace: childTrace,
                    refreshIfCached: forceRefresh);

                return routingMap?.OrderedPartitionKeyRanges;
            }
        }

        public virtual Task<CollectionRoutingMap> TryLookupAsync(
            string collectionRid,
            CollectionRoutingMap previousValue,
            DocumentServiceRequest request,
            ITrace trace)
        {
            return this.TryLookupAsync(collectionRid, previousValue, request, trace, refreshIfCached: false);
        }

        private async Task<CollectionRoutingMap> TryLookupAsync(
            string collectionRid,
            CollectionRoutingMap previousValue,
            DocumentServiceRequest request,
            ITrace trace,
            bool refreshIfCached)
        {
            try
            {
                return await this.routingMapCache.GetAsync(
                    key: collectionRid,
                    singleValueInitFunc: (currentValue) => this.GetRoutingMapForCollectionAsync(
                        collectionRid: collectionRid,
                        previousRoutingMap: refreshIfCached ? currentValue : previousValue,
                        trace: trace,
                        clientSideRequestStatistics: request?.RequestContext?.ClientRequestStatistics),
                    forceRefresh: (currentValue) => refreshIfCached || PartitionKeyRangeCache.ShouldForceRefresh(previousValue, currentValue),
                    refreshAfterInitialization: !refreshIfCached);
            }
            catch (DocumentClientException ex)
            {
                if (previousValue != null)
                {
                    StringBuilder rangesString = new StringBuilder();
                    foreach (PartitionKeyRange range in previousValue.OrderedPartitionKeyRanges)
                    {
                        rangesString.Append(range.ToRange().ToString());
                        rangesString.Append(", ");
                    }
                    DefaultTrace.TraceInformation(string.Format("DocumentClientException in TryLookupAsync Collection: {0}, previousValue: {1} Exception: {2}", collectionRid, rangesString.ToString(), ex.Message));
                }

                if (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                throw;
            }
        }

        private static bool ShouldForceRefresh(
            CollectionRoutingMap previousValue,
            CollectionRoutingMap currentValue)
        {
            // Previous is null then no need to force a refresh
            // The request didn't access the cache before
            if (previousValue == null)
            {
                return false;
            }

            // currentValue is null then the value just got initialized so
            // is not possible for it to be stale
            if (currentValue == null)
            {
                return false;
            }

            // CollectionRoutingMap uses changefeed to update the cache. The ChangeFeedNextIfNoneMatch
            // is the continuation token for the changefeed operation. If the values do not match
            // then another operation has already refresh the cache since this request was sent. So
            // there is no reason to do another refresh.
            return previousValue.ChangeFeedNextIfNoneMatch == currentValue.ChangeFeedNextIfNoneMatch; 
        }

        private async Task<CollectionRoutingMap> GetRoutingMapForCollectionAsync(
            string collectionRid,
            CollectionRoutingMap previousRoutingMap,
            ITrace trace,
            IClientSideRequestStatistics clientSideRequestStatistics)
        {
            string initialChangeFeedContinuation = previousRoutingMap?.ChangeFeedNextIfNoneMatch;
            PartitionKeyRangeChangeFeedState changeFeedState = this.GetChangeFeedState(
                collectionRid,
                initialChangeFeedContinuation);

            try
            {
                return await this.DrainChangeFeedAndCreateRoutingMapAsync(
                    collectionRid,
                    previousRoutingMap,
                    changeFeedState,
                    trace,
                    clientSideRequestStatistics);
            }
            catch (Exception exception)
            {
                // A 429 leaves the server-issued continuation valid and is the scenario for which
                // partial progress is retained. Other failures can indicate an invalid continuation,
                // deleted resource, authorization failure, cancellation, or malformed response; do
                // not allow those failures to leave stale partial state behind.
                if (!PartitionKeyRangeCache.IsThrottlingException(exception))
                {
                    this.TryRemoveChangeFeedState(collectionRid, changeFeedState);
                }

                throw;
            }
        }

        private async Task<CollectionRoutingMap> DrainChangeFeedAndCreateRoutingMapAsync(
            string collectionRid,
            CollectionRoutingMap previousRoutingMap,
            PartitionKeyRangeChangeFeedState changeFeedState,
            ITrace trace,
            IClientSideRequestStatistics clientSideRequestStatistics)
        {
            List<PartitionKeyRange> ranges = changeFeedState.Ranges;
            string changeFeedNextIfNoneMatch = changeFeedState.NextIfNoneMatch;

            HttpStatusCode lastStatusCode = HttpStatusCode.OK;

            RetryOptions retryOptions = new RetryOptions();
            MetadataRequestThrottleRetryPolicy metadataRetryPolicy = new (
                    endpointManager: this.endpointManager,
                    maxRetryAttemptsOnThrottledRequests: retryOptions.MaxRetryAttemptsOnThrottledRequests,
                    maxRetryWaitTimeInSeconds: retryOptions.MaxRetryWaitTimeInSeconds);

            // Only the first change-feed page is hedged. If a hedge wins on the first page,
            // subsequent pages are pinned to the winning region so the continuation ETag chain
            // stays consistent (a continuation token is meaningful only to the region that issued it).
            bool isFirstReadFeedPage = changeFeedState.IsFirstReadFeedPage;
            Uri pinnedEndpoint = changeFeedState.PinnedEndpoint;
            do
            {
                INameValueCollection headers = new RequestNameValueCollection();

                headers.Set(HttpConstants.HttpHeaders.PageSize, PageSizeString);
                headers.Set(HttpConstants.HttpHeaders.A_IM, HttpConstants.A_IMHeaderValues.IncrementalFeed);
                if (changeFeedNextIfNoneMatch != null)
                {
                    headers.Set(HttpConstants.HttpHeaders.IfNoneMatch, changeFeedNextIfNoneMatch);
                }

                bool currentIsFirstReadFeedPage = isFirstReadFeedPage;
                Uri currentPinnedEndpoint = pinnedEndpoint;
                using (DocumentServiceResponse response = await BackoffRetryUtility<DocumentServiceResponse>.ExecuteAsync(
                    () => this.ExecutePartitionKeyRangeReadChangeFeedAsync(
                        collectionRid,
                        headers,
                        trace,
                        clientSideRequestStatistics,
                        metadataRetryPolicy,
                        currentIsFirstReadFeedPage,
                        currentPinnedEndpoint,
                        winningEndpoint => pinnedEndpoint = winningEndpoint),
                    retryPolicy: metadataRetryPolicy))
                {
                    lastStatusCode = response.StatusCode;
                    changeFeedNextIfNoneMatch = response.Headers[HttpConstants.HttpHeaders.ETag]
                        ?? (lastStatusCode == HttpStatusCode.NotModified ? changeFeedNextIfNoneMatch : null);

                    DefaultTrace.TraceInformation("PartitionKeyRangeCache GetRoutingMapForCollectionAsync collectionRid: {0}, StatusCode: {1}, SubstatusCode {2}, request Etag {3}, response ETag: {4}, RegionsContacted {5}", 
                        collectionRid,
                        lastStatusCode,
                        response.GetSubStatusCodes(),
                        headers.GetHeaderValue<string>(HttpConstants.HttpHeaders.IfNoneMatch),
                        changeFeedNextIfNoneMatch,
                        response.RequestStats?.RegionsContacted != null
                            ? string.Join(", ", response.RequestStats.RegionsContacted)
                            : string.Empty);

                    FeedResource<PartitionKeyRange> feedResource = response.GetResource<FeedResource<PartitionKeyRange>>();
                    if (feedResource != null)
                    {
                        ranges.AddRange(feedResource);
                    }

                    isFirstReadFeedPage = false;
                    changeFeedState.Update(
                        nextIfNoneMatch: changeFeedNextIfNoneMatch,
                        isFirstReadFeedPage: isFirstReadFeedPage,
                        pinnedEndpoint: pinnedEndpoint);
                    this.inProgressChangeFeedStates.TryAdd(collectionRid, changeFeedState);
                }
            }
            while (lastStatusCode != HttpStatusCode.NotModified);

            IEnumerable<Tuple<PartitionKeyRange, ServiceIdentity>> tuples = ranges.Select(range => Tuple.Create(range, (ServiceIdentity)null));

            CollectionRoutingMap routingMap;
            if (previousRoutingMap == null)
            {
                // Splits could have happened during change feed query and we might have a mix of gone and new ranges.
                HashSet<string> goneRanges = new HashSet<string>(ranges.SelectMany(range => range.Parents ?? Enumerable.Empty<string>()));
                routingMap = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                    tuples.Where(tuple => !goneRanges.Contains(tuple.Item1.Id)),
                    string.Empty,
                    this.useLengthAwareRangeComparer,
                    changeFeedNextIfNoneMatch);
            }
            else if (ranges.Count == 0 && previousRoutingMap.ChangeFeedNextIfNoneMatch == changeFeedNextIfNoneMatch)
            {
                routingMap = previousRoutingMap;
            }
            else
            {
                routingMap = previousRoutingMap.TryCombine(tuples, changeFeedNextIfNoneMatch, this.useLengthAwareRangeComparer);
            }

            if (routingMap == null)
            {
                // Range information either doesn't exist or is not complete.
                throw new NotFoundException($"{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}: GetRoutingMapForCollectionAsync(collectionRid: {collectionRid}), Range information either doesn't exist or is not complete.");
            }

            this.TryRemoveChangeFeedState(collectionRid, changeFeedState);

            trace.AddDatum($"PKRangeCache Info({previousRoutingMap?.ChangeFeedNextIfNoneMatch}#{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)})",
                                          new PartitionKeyRangeCacheTraceDatum(
                                              previousContinuationToken: previousRoutingMap?.ChangeFeedNextIfNoneMatch,
                                              continuationToken: routingMap.ChangeFeedNextIfNoneMatch));
            return routingMap;
        }

        private PartitionKeyRangeChangeFeedState GetChangeFeedState(
            string collectionRid,
            string initialChangeFeedContinuation)
        {
            if (this.inProgressChangeFeedStates.TryGetValue(
                    collectionRid,
                    out PartitionKeyRangeChangeFeedState existingState))
            {
                if (existingState.CanResumeFrom(initialChangeFeedContinuation))
                {
                    return existingState;
                }

                this.TryRemoveChangeFeedState(collectionRid, existingState);
            }

            return new PartitionKeyRangeChangeFeedState(initialChangeFeedContinuation);
        }

        private bool TryRemoveChangeFeedState(
            string collectionRid,
            PartitionKeyRangeChangeFeedState expectedState)
        {
            return ((ICollection<KeyValuePair<string, PartitionKeyRangeChangeFeedState>>)this.inProgressChangeFeedStates).Remove(
                new KeyValuePair<string, PartitionKeyRangeChangeFeedState>(collectionRid, expectedState));
        }

        private static bool IsThrottlingException(Exception exception)
        {
            return (exception is DocumentClientException documentClientException
                    && documentClientException.StatusCode.HasValue
                    && (int)documentClientException.StatusCode.Value == (int)StatusCodes.TooManyRequests)
                || (exception is CosmosException cosmosException
                    && (int)cosmosException.StatusCode == (int)StatusCodes.TooManyRequests);
        }

        private async Task<DocumentServiceResponse> ExecutePartitionKeyRangeReadChangeFeedAsync(string collectionRid, 
                                                                                INameValueCollection headers, 
                                                                                ITrace trace,
                                                                                IClientSideRequestStatistics clientSideRequestStatistics,
                                                                                IDocumentClientRetryPolicy retryPolicy,
                                                                                bool isFirstReadFeedPage,
                                                                                Uri pinnedEndpoint,
                                                                                Action<Uri> onWinningEndpoint)
        {
            using (ITrace childTrace = trace.StartChild("Read PartitionKeyRange Change Feed", TraceComponent.Transport, Tracing.TraceLevel.Info))
            {
                using (DocumentServiceRequest request = DocumentServiceRequest.Create(
                    OperationType.ReadFeed,
                    collectionRid,
                    ResourceType.PartitionKeyRange,
                    AuthorizationTokenType.PrimaryMasterKey,
                    headers))
                {
                    retryPolicy.OnBeforeSendRequest(request);

                    // Pages 2..N after a first-page hedge win: pin to the winning region so the
                    // change-feed continuation completes against the region that issued the ETag.
                    if (pinnedEndpoint != null)
                    {
                        request.RequestContext.RouteToLocation(pinnedEndpoint);
                    }

                    string authorizationToken = null;
                    try
                    {
                        authorizationToken = await this.authorizationTokenProvider.GetUserAuthorizationTokenAsync(
                            request.ResourceAddress,
                            PathsHelper.GetResourcePath(request.ResourceType),
                            HttpConstants.HttpMethods.Get,
                            request.Headers,
                            AuthorizationTokenType.PrimaryMasterKey,
                            childTrace);
                    }
                    catch (UnauthorizedException)
                    {
                    }

                    if (authorizationToken == null)
                    {
                        // User doesn't have rid based resource token. Maybe he has name based.
                        throw new NotSupportedException("Resource tokens are not supported");

                        ////CosmosContainerSettings collection = await this.collectionCache.ResolveCollectionAsync(request, CancellationToken.None);
                        ////authorizationToken =
                        ////    this.authorizationTokenProvider.GetUserAuthorizationTokenAsync(
                        ////        collection.AltLink,
                        ////        PathsHelper.GetResourcePath(request.ResourceType),
                        ////        HttpConstants.HttpMethods.Get,
                        ////        request.Headers,
                        ////        AuthorizationTokenType.PrimaryMasterKey);
                    }

                    request.Headers[HttpConstants.HttpHeaders.Authorization] = authorizationToken;
                    request.RequestContext.ClientRequestStatistics = clientSideRequestStatistics ?? new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
                    if (clientSideRequestStatistics == null)
                    {
                        childTrace.AddDatum("Client Side Request Stats", request.RequestContext.ClientRequestStatistics);
                    }

                    using (new ActivityScope(Guid.NewGuid()))
                    {
                        try
                        {
                            // Hedge only the first change-feed page (and only when not already
                            // pinned to a prior page's winning region). Later pages take the
                            // pinned/primary path unchanged.
                            if (this.metadataHedgingStrategy != null && isFirstReadFeedPage && pinnedEndpoint == null)
                            {
                                MetadataHedgingStrategy.MetadataHedgingResult hedgeResult = await this.metadataHedgingStrategy.ExecuteAsync(
                                    request,
                                    sendToEndpoint: MetadataHedgingStrategy.StoreModelSender(this.storeModel),
                                    isFirstReadFeedPage: true,
                                    cancellationToken: default);

                                // Emit the hedge trace datum ONLY when a hedge actually fired, so the
                                // common no-hedge path leaves the trace tree (and its baselines) unchanged.
                                if (hedgeResult.HedgeFired)
                                {
                                    childTrace.AddDatum(
                                        MetadataHedgingStrategy.TraceDatumKey,
                                        $"HedgeFired={hedgeResult.HedgeFired}; HedgeWon={hedgeResult.HedgeWon}; WinningRegion={hedgeResult.WinningRegion}");
                                }

                                // Pin later pages to the winning region ONLY when the hedge actually
                                // won (moved the region). When the primary won -- whether or not a hedge
                                // fired -- pages 2..N stay on the normal per-page resolution path so the
                                // metadata retry policy can still fail over across regions.
                                if (hedgeResult.HedgeWon)
                                {
                                    onWinningEndpoint?.Invoke(hedgeResult.WinningEndpoint);
                                }

                                return hedgeResult.Response;
                            }

                            return await this.storeModel.ProcessMessageAsync(request);
                        }
                        catch (DocumentClientException ex)
                        {
                            childTrace.AddDatum("Exception Message", ex.Message);
                            throw;
                        }
                        catch (CosmosException ce)
                        {
                            childTrace.AddDatum("Exception Message", ce.Message);
                            throw;
                        }
                    }
                }
            }
        }

        private sealed class PartitionKeyRangeChangeFeedState
        {
            private readonly string initialChangeFeedContinuation;

            public PartitionKeyRangeChangeFeedState(string initialChangeFeedContinuation)
            {
                this.initialChangeFeedContinuation = initialChangeFeedContinuation;
                this.NextIfNoneMatch = initialChangeFeedContinuation;
                this.Ranges = new List<PartitionKeyRange>();
                this.IsFirstReadFeedPage = true;
            }

            public List<PartitionKeyRange> Ranges { get; }

            public string NextIfNoneMatch { get; private set; }

            public bool IsFirstReadFeedPage { get; private set; }

            public Uri PinnedEndpoint { get; private set; }

            public bool CanResumeFrom(string changeFeedContinuation)
            {
                return string.Equals(
                    this.initialChangeFeedContinuation,
                    changeFeedContinuation,
                    StringComparison.Ordinal);
            }

            public void Update(
                string nextIfNoneMatch,
                bool isFirstReadFeedPage,
                Uri pinnedEndpoint)
            {
                this.NextIfNoneMatch = nextIfNoneMatch;
                this.IsFirstReadFeedPage = isFirstReadFeedPage;
                this.PinnedEndpoint = pinnedEndpoint;
            }
        }
    }
}
