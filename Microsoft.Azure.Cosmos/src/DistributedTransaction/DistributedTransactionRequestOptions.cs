// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using Microsoft.Azure.Documents;

    /// <summary>
    /// <see cref="RequestOptions"/> that apply to an entire
    /// <see cref="DistributedWriteTransaction"/> or <see cref="DistributedReadTransaction"/>.
    /// </summary>
    /// <remarks>
    /// Use <see cref="DistributedTransactionItemRequestOptions"/> for individual operations,
    /// including their ETags and session tokens.
    /// <para>
    /// <see cref="RequestOptions.ExcludeRegions"/> and <see cref="RequestOptions.AvailabilityStrategy"/>
    /// do not apply to distributed transactions.
    /// </para>
    /// </remarks>
#if PREVIEW
    public
#else
    internal
#endif
    class DistributedTransactionRequestOptions : RequestOptions
    {
        internal override void PopulateRequestOptions(RequestMessage request)
        {
            string idempotencyToken = request.Headers[HttpConstants.HttpHeaders.IdempotencyToken];
            base.PopulateRequestOptions(request);

            if (request.ResourceType == ResourceType.DistributedTransactionBatch && idempotencyToken != null)
            {
                // Custom headers must not invalidate replay and token-rotation decisions.
                request.Headers[HttpConstants.HttpHeaders.IdempotencyToken] = idempotencyToken;
            }

            if (request.ResourceType == ResourceType.DistributedTransactionBatch && request.OperationType == OperationType.Read)
            {
                request.Headers[DistributedTransactionConstants.IfExists] =
                    this is DistributedReadTransactionRequestOptions readOptions && readOptions.IfExists
                        ? "true"
                        : "false";
            }
        }
    }
}
