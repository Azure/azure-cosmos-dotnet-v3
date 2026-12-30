// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Represents a distributed transaction that will be performed across partitions and/or collections. 
    /// </summary>
#if PREVIEW
    public
#else
    internal
#endif
    abstract class DistributedTransaction
    {
        /// <summary>
        /// Gets the idempotency token of the latest commit attempt that reached the dispatch boundary.
        /// </summary>
        /// <remarks>
        /// <see cref="Guid.Empty"/> until the first attempt is dispatched. Because the token is published
        /// before the dispatch is awaited, it remains observable even when <see cref="ExecuteTransactionAsync(CancellationToken)"/>
        /// throws <see cref="OperationCanceledException"/> — including cancellation during an in-flight dispatch.
        /// </remarks>
        internal virtual Guid IdempotencyToken => Guid.Empty;

        /// <summary>
        /// Commits the distributed transaction.
        /// </summary>
        /// <remarks>
        /// Add all operations before calling this method; later additions are not submitted.
        /// An empty transaction is rejected without consuming the instance. Otherwise, the instance is
        /// single-use, even if execution fails or is cancelled. Create a new transaction for further operations.
        /// Concurrent use of the transaction builder is not supported.
        /// <para>
        /// Cancellation stops client-side processing; it does not roll back writes that may have already
        /// reached the service. Cancellation or a network failure can leave the transaction's outcome unknown.
        /// Reconcile that outcome before resubmitting: a new transaction uses a new idempotency token and
        /// can apply the same writes twice.
        /// </para>
        /// </remarks>
        /// <param name="cancellationToken">A <see cref="CancellationToken"/> to observe during client-side processing. Cancellation does not guarantee that a write transaction has not committed.</param>
        /// <returns>A <see cref="Task{TResult}"/> containing a <see cref="DistributedTransactionResponse"/> that represents the result of the transaction.</returns>
        /// <exception cref="InvalidOperationException">Thrown if the transaction has no operations or the same transaction instance is submitted again after execution has started.</exception>
        /// <exception cref="OperationCanceledException">Thrown when cancellation is observed before or during execution. A write transaction may still have committed.</exception>
        public abstract Task<DistributedTransactionResponse> ExecuteTransactionAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Executes the distributed transaction with the specified request options.
        /// </summary>
        /// <param name="requestOptions">
        /// Options that apply to the entire transaction. If <see langword="null"/>, the default options are used.
        /// </param>
        /// <param name="cancellationToken">A token to observe during client-side processing. Cancellation does not roll back writes that may have committed.</param>
        /// <returns>The result of the distributed transaction.</returns>
        /// <remarks>
        /// The single-use and cancellation semantics of <see cref="ExecuteTransactionAsync(CancellationToken)"/>
        /// also apply to this overload.
        /// When passing only a cancellation token, use a typed token or a named argument rather than
        /// an untyped <see langword="default"/> literal to distinguish the overloads.
        /// </remarks>
        /// <exception cref="ArgumentException">A transaction-level ETag was supplied. Set ETags on <see cref="DistributedTransactionItemRequestOptions"/> instead. The transaction can be submitted again with corrected options.</exception>
        /// <exception cref="InvalidOperationException">Thrown if the transaction has no operations or the same transaction instance is submitted again after execution has started.</exception>
        /// <exception cref="OperationCanceledException">Thrown when cancellation is observed before or during execution. A write transaction may still have committed.</exception>
        public abstract Task<DistributedTransactionResponse> ExecuteTransactionAsync(
            DistributedTransactionRequestOptions requestOptions,
            CancellationToken cancellationToken = default);

        internal static void ValidateRequestOptions(DistributedTransactionRequestOptions requestOptions)
        {
            if (requestOptions?.IfMatchEtag != null || requestOptions?.IfNoneMatchEtag != null)
            {
                throw new ArgumentException(
                    $"IfMatchEtag and IfNoneMatchEtag are not supported at the transaction level. Set them on {nameof(DistributedTransactionItemRequestOptions)} for each operation instead.",
                    nameof(requestOptions));
            }
        }
    }
}
