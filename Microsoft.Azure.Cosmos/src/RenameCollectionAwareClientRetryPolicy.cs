//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Diagnostics;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Core.Trace;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;

    /// <summary>
    /// This retry policy is designed to work with in a pair with ClientRetryPolicy.
    /// The inner retryPolicy must be a ClientRetryPolicy or a rety policy delegating to it.
    /// </summary>
    internal sealed class RenameCollectionAwareClientRetryPolicy : IDocumentClientRetryPolicy
    {
        private readonly IDocumentClientRetryPolicy retryPolicy;
        private readonly ISessionContainer sessionContainer;
        private readonly ClientCollectionCache collectionCache;
        private DocumentServiceRequest request;
        private bool hasTriggered = false;

        public RenameCollectionAwareClientRetryPolicy(ISessionContainer sessionContainer, ClientCollectionCache collectionCache, IDocumentClientRetryPolicy retryPolicy)
        {
            this.retryPolicy = retryPolicy;
            this.sessionContainer = sessionContainer;
            this.collectionCache = collectionCache;
            this.request = null;
        }

        public void OnBeforeSendRequest(DocumentServiceRequest request)
        {
            this.request = request;
            this.retryPolicy.OnBeforeSendRequest(request);
        }

        public async Task<ShouldRetryResult> ShouldRetryAsync(Exception exception, CancellationToken cancellationToken)
        {
            ShouldRetryResult shouldRetry = await this.retryPolicy.ShouldRetryAsync(exception, cancellationToken);

            DocumentClientException clientException = exception as DocumentClientException;

            return await this.ShouldRetryInternalAsync(
                clientException?.StatusCode,
                clientException?.GetSubStatus(),
                shouldRetry,
                cancellationToken);
        }

        public async Task<ShouldRetryResult> ShouldRetryAsync(
            ResponseMessage cosmosResponseMessage,
            CancellationToken cancellationToken)
        {
            ShouldRetryResult shouldRetryResult = await this.retryPolicy.ShouldRetryAsync(cosmosResponseMessage, cancellationToken);
            return await this.ShouldRetryInternalAsync(
                cosmosResponseMessage?.StatusCode,
                cosmosResponseMessage?.Headers.SubStatusCode,
                shouldRetryResult,
                cancellationToken);
        }

        private async Task<ShouldRetryResult> ShouldRetryInternalAsync(
            HttpStatusCode? statusCode,
            SubStatusCodes? subStatusCode,
            ShouldRetryResult shouldRetryResult,
            CancellationToken cancellationToken)
        {
            if (this.request == null)
            {
                // someone didn't call OnBeforeSendRequest - nothing we can do
                DefaultTrace.TraceWarning("Cannot apply RenameCollectionAwareClientRetryPolicy as OnBeforeSendRequest has not been called and there is no DocumentServiceRequest context.");
                return shouldRetryResult;
            }

            Debug.Assert(shouldRetryResult != null);
            if (shouldRetryResult.ShouldRetry || this.hasTriggered || !this.request.IsNameBased ||
                !this.ShouldCheckContainerIdentity(statusCode, subStatusCode))
            {
                return shouldRetryResult;
            }

            this.hasTriggered = true;
            string oldCollectionRid = this.request.RequestContext.ResolvedCollectionRid;
            this.request.ForceNameCacheRefresh = true;
            this.request.RequestContext.ResolvedCollectionRid = null;

            try
            {
                ContainerProperties collectionInfo = await this.collectionCache.ResolveCollectionAsync(this.request, cancellationToken, NoOpTrace.Singleton);
                if (collectionInfo == null)
                {
                    DefaultTrace.TraceCritical("Resolving collection name {0} during retry returned null", this.request.ResourceAddress);
                }
                else if (!string.IsNullOrEmpty(oldCollectionRid) && !string.IsNullOrEmpty(collectionInfo.ResourceId) &&
                    oldCollectionRid != collectionInfo.ResourceId)
                {
                    DefaultTrace.TraceWarning("Collection RID changed from {0} to {1}; clearing session tokens for the old RID before retry.", oldCollectionRid, collectionInfo.ResourceId);
                    this.sessionContainer.ClearTokenByResourceId(oldCollectionRid);
                    return ShouldRetryResult.RetryAfter(TimeSpan.Zero);
                }
            }
            catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                DefaultTrace.TraceCritical("Cannot verify collection identity for {0} during retry: {1}", this.request.ResourceAddress, e.Message);
            }

            return shouldRetryResult;
        }

        private bool ShouldCheckContainerIdentity(HttpStatusCode? statusCode, SubStatusCodes? subStatusCode)
        {
            if (statusCode == HttpStatusCode.NotFound && subStatusCode == SubStatusCodes.ReadSessionNotAvailable)
            {
                return true;
            }

            bool staleName = statusCode == HttpStatusCode.Gone && subStatusCode == SubStatusCodes.NameCacheIsStale;
            if (!staleName && !this.IsProxyRejectedStoredProcedure(statusCode, subStatusCode))
            {
                return false;
            }

            // RID-qualified feeds and distributed transactions own their routing retries.
            return this.request.RequestContext.ResolvedCollectionRid != null && this.request.PartitionKeyRangeIdentity?.CollectionRid == null &&
                !DistributedTransactionConstants.IsDistributedTransactionRequest(this.request.OperationType, this.request.ResourceType);
        }

        private bool IsProxyRejectedStoredProcedure(HttpStatusCode? statusCode, SubStatusCodes? subStatusCode)
        {
            return statusCode == HttpStatusCode.Unauthorized && subStatusCode == SubStatusCodes.ThinProxy_Generated401 &&
                this.request.ResourceType == ResourceType.StoredProcedure && this.request.OperationType == OperationType.ExecuteJavaScript;
        }
    }
}
