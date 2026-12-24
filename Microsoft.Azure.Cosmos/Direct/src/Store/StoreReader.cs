//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------
namespace Microsoft.Azure.Documents
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Runtime.CompilerServices;
    using System.Runtime.ExceptionServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Core.Trace;

    internal sealed class StoreReader
    {
        private readonly TransportClient transportClient;
        private readonly AddressSelector addressSelector;
        private readonly IAddressEnumerator addressEnumerator;
        private readonly ISessionContainer sessionContainer;
        private readonly bool canUseLocalLSNBasedHeaders;
        private readonly bool isReplicaAddressValidationEnabled;

        public StoreReader(
            TransportClient transportClient,
            AddressSelector addressSelector,
            IAddressEnumerator addressEnumerator,
            ISessionContainer sessionContainer,
            bool enableReplicaValidation)
        {
            this.transportClient = transportClient;
            this.addressSelector = addressSelector;
            this.addressEnumerator = addressEnumerator ?? throw new ArgumentNullException(nameof(addressEnumerator));
            this.sessionContainer = sessionContainer;
            this.canUseLocalLSNBasedHeaders = VersionUtility.IsLaterThan(HttpConstants.Versions.CurrentVersion, HttpConstants.Versions.v2018_06_18);
            this.isReplicaAddressValidationEnabled = enableReplicaValidation;
        }

        // Test hook
        internal string LastReadAddress
        {
            get;
            set;
        }

        /// <summary>
        /// Makes requests to multiple replicas at once and returns responses
        /// </summary>
        /// <param name="entity"> DocumentServiceRequest</param>
        /// <param name="includePrimary">flag to indicate whether to indicate primary replica in the reads</param>
        /// <param name="replicaCountToRead"> number of replicas to read from </param>
        /// <param name="requiresValidLsn"> flag to indicate whether a valid lsn is required to consider a response as valid </param>
        /// <param name="useSessionToken"> flag to indicate whether to use session token </param>
        /// <param name="readMode"> Read mode </param>
        /// <param name="checkMinLSN"> set minimum required session lsn </param>
        /// <param name="forceReadAll"> reads from all available replicas to gather result from readsToRead number of replicas </param>
        /// <param name="shouldStopReadBarrier">Return early when the collected replies prove the read barrier.</param>
        /// <returns> ReadReplicaResult which indicates the LSN and whether Quorum was Met / Not Met etc </returns>
        public async Task<IList<ReferenceCountedDisposable<StoreResult>>> ReadMultipleReplicaAsync(
            DocumentServiceRequest entity,
            bool includePrimary,
            int replicaCountToRead,
            bool requiresValidLsn,
            bool useSessionToken,
            ReadMode readMode,
            bool checkMinLSN = false,
            bool forceReadAll = false,
            Func<IList<ReferenceCountedDisposable<StoreResult>>, bool> shouldStopReadBarrier = null)
        {
            entity.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();

            if (shouldStopReadBarrier != null &&
                (useSessionToken || checkMinLSN ||
                    (entity.OperationType != OperationType.Head && entity.OperationType != OperationType.HeadFeed)))
            {
                throw new ArgumentException(
                    "Read-barrier collection requires HEAD or HEADFEED without session-token handling.",
                    nameof(shouldStopReadBarrier));
            }

            string originalSessionToken = entity.Headers[HttpConstants.HttpHeaders.SessionToken];
            try
            {
                using ReadReplicaResult readQuorumResult = await this.ReadMultipleReplicasInternalAsync(
                    entity, includePrimary, replicaCountToRead, requiresValidLsn, useSessionToken, readMode, checkMinLSN, forceReadAll, shouldStopReadBarrier);
                if (entity.RequestContext.PerformLocalRefreshOnGoneException &&
                    readQuorumResult.RetryWithForceRefresh &&
                    !entity.RequestContext.ForceRefreshAddressCache)
                {
                    entity.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();

                    entity.RequestContext.ForceRefreshAddressCache = true;
                    using ReadReplicaResult readQuorumResultSecondCall = await this.ReadMultipleReplicasInternalAsync(
                        entity,
                        includePrimary: includePrimary,
                        replicaCountToRead: replicaCountToRead,
                        requiresValidLsn: requiresValidLsn,
                        useSessionToken: useSessionToken,
                        readMode: readMode,
                        checkMinLSN: false,
                        forceReadAll: forceReadAll,
                        shouldStopReadBarrier: shouldStopReadBarrier);
                    return readQuorumResultSecondCall.StoreResultList.GetValueAndDereference();
                }

                return readQuorumResult.StoreResultList.GetValueAndDereference();

            }
            finally
            {
                SessionTokenHelper.SetOriginalSessionToken(entity, originalSessionToken);
            }
        }

        public async Task<ReferenceCountedDisposable<StoreResult>> ReadPrimaryAsync(
            DocumentServiceRequest entity,
            bool requiresValidLsn,
            bool useSessionToken)
        {
            entity.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();

            string originalSessionToken = entity.Headers[HttpConstants.HttpHeaders.SessionToken];
            try
            {
                using ReadReplicaResult readQuorumResult = await this.ReadPrimaryInternalAsync(
                        entity, 
                        requiresValidLsn, 
                        useSessionToken, 
                        isRetryAfterRefresh: false);
                if (entity.RequestContext.PerformLocalRefreshOnGoneException &&
                    readQuorumResult.RetryWithForceRefresh &&
                    !entity.RequestContext.ForceRefreshAddressCache)
                {
                    entity.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();
                    entity.RequestContext.ForceRefreshAddressCache = true;
                    using ReadReplicaResult readQuorumResultSecondCall = await this.ReadPrimaryInternalAsync(
                            entity, 
                            requiresValidLsn, 
                            useSessionToken,
                            isRetryAfterRefresh: true);
                    return StoreReader.GetStoreResultOrThrowGoneException(readQuorumResultSecondCall);
                }

                return StoreReader.GetStoreResultOrThrowGoneException(readQuorumResult);
            }
            finally
            {
                SessionTokenHelper.SetOriginalSessionToken(entity, originalSessionToken);
            }
        }

        private static ReferenceCountedDisposable<StoreResult> GetStoreResultOrThrowGoneException(ReadReplicaResult readReplicaResult)
        {
            StoreResultList storeResultList = readReplicaResult.StoreResultList;
            if (storeResultList.Count == 0)
            {
                throw new GoneException(RMResources.Gone, SubStatusCodes.Server_NoValidStoreResponse);
            }

            return storeResultList.GetFirstStoreResultAndDereference();
        }

        /// <summary>
        /// Makes requests to multiple replicas at once and returns responses
        /// </summary>
        /// <param name="entity"> DocumentServiceRequest</param>
        /// <param name="includePrimary">flag to indicate whether to indicate primary replica in the reads</param>
        /// <param name="replicaCountToRead"> number of replicas to read from </param>
        /// <param name="requiresValidLsn"> flag to indicate whether a valid lsn is required to consider a response as valid </param>
        /// <param name="useSessionToken"> flag to indicate whether to use session token </param>
        /// <param name="readMode"> Read mode </param>
        /// <param name="checkMinLSN"> set minimum required session lsn </param>
        /// <param name="forceReadAll"> will read from all available replicas to put together result from readsToRead number of replicas </param>
        /// <param name="shouldStopReadBarrier">Return early when the collected replies prove the read barrier.</param>
        /// <returns> ReadReplicaResult which indicates the LSN and whether Quorum was Met / Not Met etc </returns>
        private async Task<ReadReplicaResult> ReadMultipleReplicasInternalAsync(DocumentServiceRequest entity,
            bool includePrimary,
            int replicaCountToRead,
            bool requiresValidLsn,
            bool useSessionToken,
            ReadMode readMode,
            bool checkMinLSN = false,
            bool forceReadAll = false,
            Func<IList<ReferenceCountedDisposable<StoreResult>>, bool> shouldStopReadBarrier = null)
        {
            entity.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();

            using StoreResultList storeResultList = new(new List<ReferenceCountedDisposable<StoreResult>>(replicaCountToRead));
            ReferenceCountedDisposable<StoreResult> sessionNotFoundStoreResult = null; // For 404/1002 exceptionless scenario

            (IReadOnlyList<TransportAddressUri> resolveApiResults, IReadOnlyList<string> replicaHealthStatuses) = await this.addressSelector.ResolveAllTransportAddressUriAsync(
                     entity,
                     includePrimary,
                     entity.RequestContext.ForceRefreshAddressCache);

            ISessionToken requestSessionToken = null;
            if (useSessionToken)
            {
                SessionTokenHelper.SetPartitionLocalSessionToken(entity, this.sessionContainer);
                if (checkMinLSN)
                {
                    requestSessionToken = entity.RequestContext.SessionToken;
                }
            }
            else
            {
                entity.Headers.Remove(HttpConstants.HttpHeaders.SessionToken);
            }

            if (resolveApiResults.Count < replicaCountToRead)
            {
                if (!entity.RequestContext.ForceRefreshAddressCache)
                {
                    return new ReadReplicaResult(retryWithForceRefresh: true, responses: storeResultList.GetValueAndDereference());
                }

                return new ReadReplicaResult(retryWithForceRefresh: false, responses: storeResultList.GetValueAndDereference());
            }

            using IEnumerator<TransportAddressUri> uriEnumerator = this.addressEnumerator.GetTransportAddresses(
                resolveApiResults, entity.RequestContext.FailedEndpoints, this.isReplicaAddressValidationEnabled).GetEnumerator();
            bool useLocalLsnBasedHeaders = this.canUseLocalLSNBasedHeaders && readMode != ReadMode.Strong;
            bool isReadBarrier = shouldStopReadBarrier != null;
            bool useEarlyCompletion = isReadBarrier && BarrierRequestHelper.IsReadBarrierEarlyCompletionEnabled;
            int replicasToRead = replicaCountToRead;

            string clientVersion = entity.Headers[HttpConstants.HttpHeaders.Version];
            bool enforceSessionCheck = !string.IsNullOrEmpty(clientVersion) && VersionUtility.IsLaterThan(clientVersion, HttpConstants.VersionDates.v2016_05_30);

            this.UpdateContinuationTokenIfReadFeedOrQuery(entity);

            bool hasGoneException = false;
            bool hasCancellationException = false;
            Exception cancellationException = null;
            Exception exceptionToThrow = null;
            Exception deferredException = null;
            int deferredExceptionDispatchOrder = int.MaxValue;
            int nextDispatchOrder = 0;
            int firstThrottledDispatchOrder = int.MaxValue;
            int firstThrottledResponseIndex = 0;
            SubStatusCodes subStatusCodeForException = SubStatusCodes.Unknown;
            DocumentServiceRequestContext requestContext = entity.RequestContext;
            int backgroundRefreshStarted = requestContext.PerformedBackgroundAddressRefresh ? 1 : 0;
            void StartBackgroundAddressRefresh(DocumentServiceRequest request)
            {
                if (!requestContext.PerformedBackgroundAddressRefresh &&
                    (!useEarlyCompletion || Interlocked.CompareExchange(ref backgroundRefreshStarted, 1, 0) == 0))
                {
                    requestContext.PerformedBackgroundAddressRefresh = true;
                    this.addressSelector.StartBackgroundAddressRefresh(request);
                }
            }

            void ObserveRedundantRead(
                Task<(StoreResponse response, DateTime endTime)> readTask,
                TransportAddressUri uri,
                DateTime startTime,
                DocumentServiceRequest snapshot)
            {
                readTask.ContinueWith(completed =>
                {
                    using DocumentServiceRequest ownedSnapshot = snapshot;
                    using ReferenceCountedDisposable<StoreResult> result = GetReplicaResult(
                        completed, ownedSnapshot, uri, startTime, requiresValidLsn,
                        useLocalLsnBasedHeaders, replicaHealthStatuses, out _);
                    if (result != null && RequiresAddressRefresh(result.Target))
                    {
                        StartBackgroundAddressRefresh(ownedSnapshot);
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ContinueWith(
                    cleanup => DefaultTrace.TraceWarning("Read-barrier cleanup failed: {0}", cleanup.Exception),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            // Loop until we have the read quorum number of valid responses or if we have read all the replicas
            while (replicasToRead > 0 && uriEnumerator.MoveNext())
            {
                requestContext.TimeoutHelper.ThrowGoneIfElapsed(useEarlyCompletion
                    ? SubStatusCodes.Server_ReadBarrierFailed : SubStatusCodes.TimeoutGenerated410);
                Dictionary<Task<(StoreResponse response, DateTime endTime)>, (TransportAddressUri uri, DateTime startTime, DocumentServiceRequest snapshot, int dispatchOrder)> readStoreTasks = new();
                CancellationTokenSource stopWaiting = null;
                Task deadline = null;
                try
                {
                    do
                    {
                        DocumentServiceRequest snapshot = null;
                        if (useEarlyCompletion)
                        {
                            snapshot = entity.Clone();
                            snapshot.RequestContext.RegionName = requestContext.RegionName;
                        }

                        readStoreTasks.Add(this.ReadFromStoreAsync(uriEnumerator.Current, snapshot ?? entity),
                            (uriEnumerator.Current, DateTime.UtcNow, snapshot, nextDispatchOrder++));
                    } while ((forceReadAll || readStoreTasks.Count < replicasToRead) && uriEnumerator.MoveNext());

                    if (!useEarlyCompletion)
                    {
                        try
                        {
                            await Task.WhenAll(readStoreTasks.Keys);
                        }
                        catch (Exception exception)
                        {
                            // Individual failures are processed below in the original dispatch order.
                            exceptionToThrow = exception;
                            if (exception is DocumentClientException clientException)
                            {
                                subStatusCodeForException = clientException.GetSubStatus();
                            }

                            if (exception is DocumentClientException dce &&
                                (dce.StatusCode == HttpStatusCode.NotFound
                                    || dce.StatusCode == HttpStatusCode.Conflict
                                    || (int)dce.StatusCode == (int)StatusCodes.TooManyRequests))
                            {
                                DefaultTrace.TraceInformation("StoreReader.ReadMultipleReplicasInternalAsync exception thrown: StatusCode: {0}; SubStatusCode:{1}; Exception.Message: {2}",
                                    dce.StatusCode,
                                    dce.Headers?.Get(WFConstants.BackendHeaders.SubStatus),
                                    dce.Message);
                            }
                            else
                            {
                                DefaultTrace.TraceInformation("StoreReader.ReadMultipleReplicasInternalAsync exception thrown: Exception: {0}", exception.Message);
                            }
                        }
                    }

                    // Batch reads use dispatch order; barriers use completion order.
                    var dispatched = readStoreTasks.Keys.GetEnumerator();
                    while (useEarlyCompletion ? readStoreTasks.Count > 0 : dispatched.MoveNext())
                    {
                        Task<(StoreResponse response, DateTime endTime)> completed;
                        if (useEarlyCompletion)
                        {
                            var next = Task.WhenAny(readStoreTasks.Keys);
                            if (!next.IsCompleted)
                            {
                                stopWaiting ??= CancellationTokenSource.CreateLinkedTokenSource(requestContext.TimeoutHelper.CancellationToken);
                                deadline ??= requestContext.TimeoutHelper.WaitForExpirationAsync(stopWaiting.Token);
                                if (await Task.WhenAny(next, deadline) == deadline)
                                {
                                    requestContext.TimeoutHelper.CancellationToken.ThrowIfCancellationRequested();
                                    await deadline;
                                    throw new GoneException(RMResources.Gone, SubStatusCodes.Server_ReadBarrierFailed);
                                }
                            }

                            completed = await next;
                            requestContext.TimeoutHelper.ThrowGoneIfElapsed(SubStatusCodes.Server_ReadBarrierFailed);
                        }
                        else
                        {
                            completed = dispatched.Current;
                        }

                        var replica = readStoreTasks[completed];
                        if (useEarlyCompletion)
                        {
                            readStoreTasks.Remove(completed);
                        }

                        using DocumentServiceRequest snapshot = replica.snapshot;
                        ReferenceCountedDisposable<StoreResult> result;
                        try
                        {
                            result = GetReplicaResult(completed, entity, replica.uri, replica.startTime,
                                requiresValidLsn, useLocalLsnBasedHeaders, replicaHealthStatuses, out Exception exception);
                            if (useEarlyCompletion && exception != null)
                            {
                                exceptionToThrow = exception;
                                subStatusCodeForException = (exception as DocumentClientException)?.GetSubStatus() ?? SubStatusCodes.Unknown;
                            }

                            if (result == null)
                            {
                                hasCancellationException = true;
                                cancellationException ??= exception;
                                continue;
                            }
                        }
                        catch (Exception failure) when (useEarlyCompletion && (
                            failure is FormatException || failure is OverflowException ||
                            failure is ArgumentException || failure is DocumentClientException))
                        {
                            // If proof never arrives, preserve the batch reader's dispatch-order precedence.
                            if (replica.dispatchOrder < deferredExceptionDispatchOrder)
                            {
                                deferredException = failure;
                                deferredExceptionDispatchOrder = replica.dispatchOrder;
                            }

                            DefaultTrace.TraceWarning("Read-barrier response from {0} cannot contribute to quorum: {1}", replica.uri, failure);
                            continue;
                        }

                        using (result)
                        {
                            StoreResult storeResult = result.Target;
                            if (IsValidReplicaResult(entity, storeResult, requiresValidLsn))
                            {
                                if (requestSessionToken == null
                                    || (storeResult.SessionToken != null && requestSessionToken.IsValid(storeResult.SessionToken))
                                    || (!enforceSessionCheck && storeResult.StatusCode != StatusCodes.NotFound))
                                {
                                    if (useEarlyCompletion && storeResult.StatusCode == StatusCodes.TooManyRequests &&
                                        replica.dispatchOrder < firstThrottledDispatchOrder)
                                    {
                                        firstThrottledDispatchOrder = replica.dispatchOrder;
                                        firstThrottledResponseIndex = storeResultList.Count;
                                    }

                                    storeResultList.Add(result.TryAddReference());
                                }

                                if (storeResultList.Count == 0 && sessionNotFoundStoreResult == null
                                    && entity.IsValidRequestFor4041002() && storeResult.StatusCode == StatusCodes.NotFound
                                    && storeResult.SubStatusCode == SubStatusCodes.ReadSessionNotAvailable)
                                {
                                    sessionNotFoundStoreResult = result.TryAddReference();
                                }
                            }
                            else if (isReadBarrier && BarrierRequestHelper.IsGoneLeaseNotFound(storeResult))
                            {
                                storeResultList.Add(result.TryAddReference());
                            }

                            hasGoneException |= RequiresAddressRefresh(storeResult);
                            if (hasGoneException)
                            {
                                StartBackgroundAddressRefresh(entity);
                            }
                        }

                        if (useEarlyCompletion && shouldStopReadBarrier(storeResultList.GetValue()))
                        {
                            requestContext.TimeoutHelper.ThrowGoneIfElapsed(SubStatusCodes.Server_ReadBarrierFailed);
                            return new ReadReplicaResult(false, storeResultList.GetValueAndDereference());
                        }
                    }
                }
                finally
                {
                    stopWaiting?.Cancel();
                    stopWaiting?.Dispose();
                    // RNTBD has no non-timeout per-call cancellation; retain ownership until completion.
                    if (useEarlyCompletion)
                    {
                        foreach (var read in readStoreTasks)
                        {
                            var replica = read.Value;
                            ObserveRedundantRead(read.Key, replica.uri, replica.startTime, replica.snapshot);
                        }
                    }
                }

                // Global-only polling is sequential. Return lease loss to primary recovery
                // without issuing another secondary request or suppressing an earlier fatal error.
                if (isReadBarrier && !forceReadAll && hasGoneException && BarrierRequestHelper.IsGoneLeaseNotFound(storeResultList.GetValue()))
                {
                    break;
                }

                // A count of replies is not proof; a barrier may need to poll another replica.
                replicasToRead = Math.Max(useEarlyCompletion ? 1 : 0, replicaCountToRead - storeResultList.Count);
            }

            if (useEarlyCompletion)
            {
                requestContext.TimeoutHelper.ThrowGoneIfElapsed(SubStatusCodes.Server_ReadBarrierFailed);
                if (deferredException != null)
                {
                    ExceptionDispatchInfo.Capture(deferredException).Throw();
                }

                // An all-429 barrier yields the first dispatched response's retry-after.
                IList<ReferenceCountedDisposable<StoreResult>> responses = storeResultList.GetValue();
                if (firstThrottledResponseIndex > 0 && responses.All(response => response.Target.StatusCode == StatusCodes.TooManyRequests))
                {
                    (responses[0], responses[firstThrottledResponseIndex]) = (responses[firstThrottledResponseIndex], responses[0]);
                }
            }

            if (storeResultList.Count < replicaCountToRead &&
                (!isReadBarrier || !BarrierRequestHelper.IsGoneLeaseNotFound(storeResultList.GetValue())))
            {
                DefaultTrace.TraceInformation("Could not get quorum number of responses. " +
                    "ValidResponsesReceived: {0} ResponsesExpected: {1}, ResolvedAddressCount: {2}, ResponsesString: {3}",
                    storeResultList.Count, replicaCountToRead, resolveApiResults.Count, String.Join(";", storeResultList.GetValue()));
                if (hasGoneException)
                {
                    if (!requestContext.PerformLocalRefreshOnGoneException)
                    {
                        throw new GoneException(exceptionToThrow, subStatusCodeForException);
                    }

                    if (!requestContext.ForceRefreshAddressCache)
                    {
                        return new ReadReplicaResult(retryWithForceRefresh: true, responses: storeResultList.GetValueAndDereference());
                    }
                }
                else if (hasCancellationException)
                {
                    throw cancellationException ?? new OperationCanceledException();
                }
                else if (sessionNotFoundStoreResult != null)
                {
                    using (sessionNotFoundStoreResult)
                    {
                        storeResultList.Add(sessionNotFoundStoreResult.TryAddReference());
                    }
                }
            }

            return new ReadReplicaResult(false, storeResultList.GetValueAndDereference());
        }

        private static bool IsValidReplicaResult(DocumentServiceRequest request, StoreResult result, bool requiresValidLsn)
        {
            return result.IsValid && (!requiresValidLsn || result.LSN > 0 ||
                !request.IsValidStatusCodeForExceptionlessRetry((int)result.StatusCode, result.SubStatusCode));
        }

        private static bool RequiresAddressRefresh(StoreResult result)
        {
            return result.StatusCode == StatusCodes.Gone && result.SubStatusCode != SubStatusCodes.NameCacheIsStale;
        }

        // Only called for a completed read. Cancellation has no StoreResult to record.
        private static ReferenceCountedDisposable<StoreResult> GetReplicaResult(
            Task<(StoreResponse response, DateTime endTime)> completed,
            DocumentServiceRequest request,
            TransportAddressUri targetUri,
            DateTime startTime,
            bool requiresValidLsn,
            bool useLocalLsnBasedHeaders,
            IReadOnlyList<string> replicaHealthStatuses,
            out Exception storeException)
        {
            storeException = completed.Exception?.InnerException;
            if (storeException != null)
            {
                request.RequestContext.AddToFailedEndpoints(storeException, targetUri);
            }

            if (completed.IsCanceled || storeException is OperationCanceledException)
            {
                return null;
            }

            (StoreResponse response, DateTime endTime) = completed.Status == TaskStatus.RanToCompletion
                ? completed.Result : (null, DateTime.UtcNow);
            ReferenceCountedDisposable<StoreResult> result = null;
            try
            {
                result = StoreResult.CreateStoreResult(response, storeException, requiresValidLsn,
                    useLocalLsnBasedHeaders, replicaHealthStatuses, targetUri.Uri);
                RecordReplicaResponse(request, result.Target, targetUri, startTime, endTime, response != null, storeException);
                if (result.Target.Exception != null)
                {
                    StoreResult.VerifyCanContinueOnException(result.Target.Exception);
                }

                return result;
            }
            catch
            {
                if (result == null)
                {
                    response?.ResponseBody?.Dispose();
                }
                else
                {
                    result.Dispose();
                }

                throw;
            }
        }

        private static void RecordReplicaResponse(
            DocumentServiceRequest request,
            StoreResult storeResult,
            TransportAddressUri targetUri,
            DateTime startTime,
            DateTime endTime,
            bool hasResponse,
            Exception storeException)
        {
            request.RequestContext.RequestChargeTracker.AddCharge(storeResult.RequestCharge);

            if (storeResult.CurrentReplicaSetSize > request.RequestContext.MaxCurrentReplicaSetSizeFromResponse)
            {
                request.RequestContext.MaxCurrentReplicaSetSizeFromResponse = storeResult.CurrentReplicaSetSize;
            }

            if (hasResponse)
            {
                request.RequestContext.ClientRequestStatistics.AppendContactedReplica(targetUri);
            }

            if (storeException?.InnerException is TransportException)
            {
                request.RequestContext.ClientRequestStatistics.AppendFailedReplica(targetUri);
            }

            request.RequestContext.ClientRequestStatistics.RecordResponse(
                request, storeResult, startTime, endTime);
        }

        private async Task<ReadReplicaResult> ReadPrimaryInternalAsync(
            DocumentServiceRequest entity,
            bool requiresValidLsn,
            bool useSessionToken,
            bool isRetryAfterRefresh)
        {
            entity.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();

            TransportAddressUri primaryUri = await this.addressSelector.ResolvePrimaryTransportAddressUriAsync(
                          entity,
                          entity.RequestContext.ForceRefreshAddressCache);

            if (useSessionToken)
            {
                SessionTokenHelper.SetPartitionLocalSessionToken(entity, this.sessionContainer);
            }
            else
            {
                // Remove whatever session token can be there in headers.
                // We don't need it. If it is global - backend will not understand it.
                // But there's no point in producing partition local session token.
                entity.Headers.Remove(HttpConstants.HttpHeaders.SessionToken);
            }

            DateTime startTimeUtc = DateTime.UtcNow;
            StrongBox<DateTime?> endTimeUtc = new ();
            using ReferenceCountedDisposable<StoreResult> storeResult = await GetResult(entity, requiresValidLsn, primaryUri, endTimeUtc);
            entity.RequestContext.ClientRequestStatistics.RecordResponse(
                entity,
                storeResult.Target,
                startTimeUtc,
                endTimeUtc.Value ?? DateTime.UtcNow);

            entity.RequestContext.RequestChargeTracker.AddCharge(storeResult.Target.RequestCharge);

            if (storeResult.Target.Exception != null)
            {
                StoreResult.VerifyCanContinueOnException(storeResult.Target.Exception);
            }

            if (RequiresAddressRefresh(storeResult.Target))
            {
                if (isRetryAfterRefresh ||
                    !entity.RequestContext.PerformLocalRefreshOnGoneException ||
                    entity.RequestContext.ForceRefreshAddressCache)
                {
                    // We can throw the exception if we have already performed an address refresh or if PerformLocalRefreshOnGoneException is false
                    throw new GoneException(RMResources.Gone, storeResult.Target.SubStatusCode);
                }

                return new ReadReplicaResult(true, new List<ReferenceCountedDisposable<StoreResult>>());
            }

            return new ReadReplicaResult(false, new ReferenceCountedDisposable<StoreResult>[] { storeResult.TryAddReference() });
        }

        private async Task<ReferenceCountedDisposable<StoreResult>> GetResult(DocumentServiceRequest entity, bool requiresValidLsn, TransportAddressUri primaryUri, StrongBox<DateTime?> endTimeUtc)
        {
            ReferenceCountedDisposable<StoreResult> storeResult;
            List<string> primaryReplicaHealthStatus = new ()
            {
                primaryUri
                .GetCurrentHealthState()
                .GetHealthStatusDiagnosticString(),
            };

            try
            {
                this.UpdateContinuationTokenIfReadFeedOrQuery(entity);
                (StoreResponse storeResponse, DateTime storeResponseEndTimeUtc) = await this.ReadFromStoreAsync(
                    primaryUri,
                    entity);

                endTimeUtc.Value = DateTime.UtcNow;

                storeResult = StoreResult.CreateStoreResult(
                    storeResponse,
                    null,
                    requiresValidLsn,
                    this.canUseLocalLSNBasedHeaders,
                    replicaHealthStatuses: primaryReplicaHealthStatus,
                    primaryUri.Uri);
            }
            catch (Exception exception)
            {
                DefaultTrace.TraceInformation("Exception {0} is thrown while doing Read Primary", exception.Message);
                storeResult = StoreResult.CreateStoreResult(
                    null,
                    exception,
                    requiresValidLsn,
                    this.canUseLocalLSNBasedHeaders,
                    replicaHealthStatuses: primaryReplicaHealthStatus,
                    primaryUri.Uri);
            }

            return storeResult;
        }

        private async Task<(StoreResponse, DateTime endTime)> ReadFromStoreAsync(
            TransportAddressUri physicalAddress,
            DocumentServiceRequest request)
        {
            request.RequestContext.TimeoutHelper.ThrowGoneIfElapsed();
            this.LastReadAddress = physicalAddress.ToString();

            switch (request.OperationType)
            {
                case OperationType.Read:
                case OperationType.Head:
                case OperationType.HeadFeed:
                case OperationType.SqlQuery:
                case OperationType.ExecuteJavaScript:
#if !COSMOSCLIENT
                case OperationType.MetadataCheckAccess:
                case OperationType.ExternalPreBackup:
                case OperationType.CheckExternalBackupStatus:
                case OperationType.CheckExternalBackupRestoreStatus:
                case OperationType.GetStorageAuthToken:
#endif
                    {
                        StoreResponse result = await this.transportClient.InvokeResourceOperationAsync(
                            physicalAddress,
                            request);
                        return (result, DateTime.UtcNow);
                    }

                case OperationType.ReadFeed:
                case OperationType.Query:
                    {
                        QueryRequestPerformanceActivity activity = CustomTypeExtensions.StartActivity(request);
                        StoreResponse result = await StoreReader.CompleteActivity(this.transportClient.InvokeResourceOperationAsync(
                            physicalAddress,
                            request),
                            activity);
                        return (result, DateTime.UtcNow);
                    }
                default:
                    throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture, "Unexpected operation type {0}", request.OperationType));
            }
        }

        private void UpdateContinuationTokenIfReadFeedOrQuery(DocumentServiceRequest request)
        {
            if (request.OperationType != OperationType.ReadFeed &&
                request.OperationType != OperationType.Query)
            {
                return;
            }

            string continuation = request.Continuation;
            if (continuation != null)
            {
                int firstSemicolonPosition = continuation.IndexOf(';');
                // IndexOf returns -1 if ';' is not found
                if (firstSemicolonPosition < 0)
                {
                    return;
                }

                int semicolonCount = 1;
                for (int i = firstSemicolonPosition + 1; i < continuation.Length; i++)
                {
                    if (continuation[i] == ';')
                    {
                        semicolonCount++;
                        if (semicolonCount >= 3)
                        {
                            break;
                        }
                    }
                }

                if (semicolonCount < 3)
                {
                    throw new BadRequestException(string.Format(
                        CultureInfo.CurrentUICulture,
                        RMResources.InvalidHeaderValue,
                        continuation,
                        HttpConstants.HttpHeaders.Continuation));
                }

                request.Continuation = continuation.Substring(0, firstSemicolonPosition);
            }
        }

        private static async Task<StoreResponse> CompleteActivity(Task<StoreResponse> task, QueryRequestPerformanceActivity activity)
        {
            if (activity == null)
            {
                return await task;
            }
            else
            {
                StoreResponse response;
                try
                {
                    response = await task;
                }
                catch
                {
                    activity.ActivityComplete(false);
                    throw;
                }

                activity.ActivityComplete(true);
                return response;
            }
        }

        #region PrivateResultClasses
        private sealed class ReadReplicaResult : IDisposable
        {
            public ReadReplicaResult(bool retryWithForceRefresh, IList<ReferenceCountedDisposable<StoreResult>> responses)
            {
                this.RetryWithForceRefresh = retryWithForceRefresh;
                this.StoreResultList = new(responses);
            }

            public bool RetryWithForceRefresh { get; private set; }

            public StoreResultList StoreResultList { get; private set; }

            public void Dispose()
            {
                this.StoreResultList.Dispose();
            }
        }

        /// <summary>
        /// Disposable list of StoreResult object with ability to skip first object disposal or skip disposal for entire list.
        /// </summary>
        private class StoreResultList : IDisposable
        {
            private IList<ReferenceCountedDisposable<StoreResult>> value;

            public StoreResultList(IList<ReferenceCountedDisposable<StoreResult>> collection)
            {
                this.value = collection ?? throw new ArgumentNullException();
            }

            public void Add(ReferenceCountedDisposable<StoreResult> storeResult)
            {
                this.GetValueOrThrow().Add(storeResult);
            }

            public int Count => this.GetValueOrThrow().Count;

            public ReferenceCountedDisposable<StoreResult> GetFirstStoreResultAndDereference()
            {
                IList<ReferenceCountedDisposable<StoreResult>> value = this.GetValueOrThrow();
                if (value.Count > 0)
                {
                    ReferenceCountedDisposable<StoreResult> result = value[0];
                    this.value[0] = null;
                    return result;
                }

                return null;
            }

            public IList<ReferenceCountedDisposable<StoreResult>> GetValue() => this.GetValueOrThrow();

            public IList<ReferenceCountedDisposable<StoreResult>> GetValueAndDereference()
            {
                IList<ReferenceCountedDisposable<StoreResult>> response = this.GetValueOrThrow();
                this.value = null;
                return response;
            }

            public void Dispose()
            {
                if (this.value != null)
                {
                    for (int i = 0; i < this.value.Count; i++)
                    {
                        this.value[i]?.Dispose();
                    }
                }
            }

            private IList<ReferenceCountedDisposable<StoreResult>> GetValueOrThrow()
            {
                if (this.value == null || (this.value.Count > 0 && this.value[0] == null))
                {
                    throw new InvalidOperationException("Call on the StoreResultList with deferenced collection");
                }

                return this.value;
            }
        }
        #endregion
    }
}
