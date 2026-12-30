// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Telemetry.OpenTelemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;

    internal class DistributedReadTransactionCore : DistributedReadTransaction
    {
        internal const string CommitAlreadyCalledMessage =
            "ExecuteTransactionAsync has already been called on this transaction instance. " +
            "A DistributedReadTransaction is single-use; to retry, construct a new " +
            "DistributedReadTransaction with the same items.";

        private readonly CosmosClientContext clientContext;
        private readonly List<DistributedTransactionOperation> operations;
        private readonly object idempotencyTokenLock = new object();
        private Guid latestIdempotencyToken;
        private int isCommitInvoked;

        internal DistributedReadTransactionCore(CosmosClientContext clientContext)
        {
            this.clientContext = clientContext ?? throw new ArgumentNullException(nameof(clientContext));
            this.operations = new List<DistributedTransactionOperation>();
        }

        /// <inheritdoc/>
        internal override Guid IdempotencyToken
        {
            get
            {
                lock (this.idempotencyTokenLock)
                {
                    return this.latestIdempotencyToken;
                }
            }
        }

        public override DistributedReadTransaction ReadItem(
            Container container,
            PartitionKey partitionKey,
            string id,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedReadTransactionCore.ValidateItemId(id);

            this.operations.Add(
                new DistributedTransactionOperation(
                    operationType: OperationType.Read,
                    operationIndex: this.operations.Count,
                    database: databaseId,
                    container: containerId,
                    partitionKey: partitionKey,
                    id: id,
                    requestOptions: requestOptions));

            return this;
        }

        /// <inheritdoc/>
        /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> is cancelled before or during the commit.</exception>
        public override Task<DistributedTransactionResponse> ExecuteTransactionAsync(
            CancellationToken cancellationToken = default)
        {
            return this.ExecuteTransactionAsync(requestOptions: null, cancellationToken: cancellationToken);
        }

        /// <inheritdoc/>
        public override Task<DistributedTransactionResponse> ExecuteTransactionAsync(
            DistributedTransactionRequestOptions requestOptions,
            CancellationToken cancellationToken = default)
        {
            if (this.operations.Count == 0)
            {
                throw new InvalidOperationException("Cannot commit a distributed read transaction with zero operations. Add at least one ReadItem call before committing.");
            }

            DistributedTransaction.ValidateRequestOptions(requestOptions);

            if (Interlocked.CompareExchange(ref this.isCommitInvoked, DistributedTransactionConstants.CommitStarted, DistributedTransactionConstants.CommitNotStarted) != DistributedTransactionConstants.CommitNotStarted)
            {
                throw new InvalidOperationException(CommitAlreadyCalledMessage);
            }

            // Snapshot here because the operation helper may defer execution.
            DistributedTransactionOperation[] operations = this.operations.ToArray();
            DistributedTransactionRequestOptions capturedOptions = (DistributedTransactionRequestOptions)requestOptions?.ShallowCopy()
                ?? new DistributedReadTransactionRequestOptions();

            return this.clientContext.OperationHelperAsync(
                operationName: $"{nameof(DistributedReadTransaction)}.{nameof(ExecuteTransactionAsync)}",
                containerName: null,
                databaseName: null,
                operationType: OperationType.Read,
                requestOptions: capturedOptions,
                task: (trace) =>
                {
                    DistributedTransactionCommitter committer = new DistributedTransactionCommitter(
                        operations: operations,
                        clientContext: this.clientContext,
                        operationType: OperationType.Read,
                        onDispatch: this.PublishIdempotencyToken,
                        requestOptions: capturedOptions);

                    return committer.ExecuteTransactionAsync(trace, cancellationToken);
                },
                openTelemetry: new (OpenTelemetryConstants.Operations.ExecuteDistributedReadTransaction,
                                    (response) => new OpenTelemetryResponse(response)),
                traceComponent: TraceComponent.Batch);
        }

        private void PublishIdempotencyToken(Guid token)
        {
            lock (this.idempotencyTokenLock)
            {
                this.latestIdempotencyToken = token;
            }
        }

        private static void ValidateItemId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentNullException(nameof(id));
            }
        }
    }
}
