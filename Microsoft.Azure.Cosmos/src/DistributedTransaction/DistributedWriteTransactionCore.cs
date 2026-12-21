// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Telemetry.OpenTelemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;

    internal class DistributedWriteTransactionCore : DistributedWriteTransaction
    {
        internal const string CommitAlreadyCalledMessage =
            "ExecuteTransactionAsync has already been called on this transaction instance. " +
            "A DistributedWriteTransaction is single-use because each commit generates a new " +
            "idempotency token; a second call would bypass server-side duplicate detection and " +
            "risk a double-commit. To retry, construct a new DistributedWriteTransaction with " +
            "the same operations. If the previous commit's outcome is unknown (e.g., cancellation " +
            "or network failure), verify the resulting state before retrying to avoid duplicate writes.";

        private readonly CosmosClientContext clientContext;
        private readonly List<DistributedTransactionOperation> operations;
        private readonly object idempotencyTokenLock = new object();
        private Guid latestIdempotencyToken;
        private int isCommitInvoked;

        internal DistributedWriteTransactionCore(CosmosClientContext clientContext)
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

        public override DistributedWriteTransaction CreateItem<T>(
            Container container,
            PartitionKey partitionKey,
            string id,
            T resource,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            DistributedWriteTransactionCore.ValidateResource(resource);

            this.operations.Add(
                new DistributedTransactionOperation<T>(
                    operationType: OperationType.Create,
                    operationIndex: this.operations.Count,
                    databaseId,
                    containerId,
                    partitionKey,
                    id,
                    resource,
                    requestOptions));
            return this;
        }

        public override DistributedWriteTransaction CreateItemStream(
            Container container,
            PartitionKey partitionKey,
            string id,
            Stream streamPayload,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            if (streamPayload == null)
            {
                throw new ArgumentNullException(nameof(streamPayload));
            }

            this.operations.Add(
                new DistributedTransactionOperation(
                    operationType: OperationType.Create,
                    operationIndex: this.operations.Count,
                    database: databaseId,
                    container: containerId,
                    partitionKey: partitionKey,
                    id: id,
                    requestOptions: requestOptions)
                {
                    ResourceStream = streamPayload
                });
            return this;
        }

        public override DistributedWriteTransaction ReplaceItem<T>(
            Container container,
            PartitionKey partitionKey,
            string id,
            T resource,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            DistributedWriteTransactionCore.ValidateResource(resource);

            this.operations.Add(
                new DistributedTransactionOperation<T>(
                    operationType: OperationType.Replace,
                    operationIndex: this.operations.Count,
                    databaseId,
                    containerId,
                    partitionKey,
                    id,
                    resource,
                    requestOptions));
            return this;
        }

        public override DistributedWriteTransaction ReplaceItemStream(
            Container container,
            PartitionKey partitionKey,
            string id,
            Stream streamPayload,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            if (streamPayload == null)
            {
                throw new ArgumentNullException(nameof(streamPayload));
            }

            this.operations.Add(
                new DistributedTransactionOperation(
                    operationType: OperationType.Replace,
                    operationIndex: this.operations.Count,
                    database: databaseId,
                    container: containerId,
                    partitionKey: partitionKey,
                    id: id,
                    requestOptions: requestOptions)
                {
                    ResourceStream = streamPayload
                });
            return this;
        }

        public override DistributedWriteTransaction DeleteItem(
            Container container,
            PartitionKey partitionKey,
            string id,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);

            this.operations.Add(
                new DistributedTransactionOperation(
                    operationType: OperationType.Delete,
                    operationIndex: this.operations.Count,
                    databaseId,
                    containerId,
                    partitionKey,
                    id: id,
                    requestOptions));
            return this;
        }

        public override DistributedWriteTransaction PatchItem(
            Container container,
            PartitionKey partitionKey,
            string id,
            IReadOnlyList<PatchOperation> patchOperations,
            DistributedTransactionPatchItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);

            if (patchOperations == null || !patchOperations.Any())
            {
                throw new ArgumentNullException(nameof(patchOperations));
            }

            PatchSpec patchSpec = new PatchSpec(
                patchOperations,
                new PatchItemRequestOptions());

            this.operations.Add(
                new DistributedTransactionOperation<PatchSpec>(
                    operationType: OperationType.Patch,
                    operationIndex: this.operations.Count,
                    databaseId,
                    containerId,
                    partitionKey,
                    id,
                    resource: patchSpec,
                    requestOptions));
            return this;
        }

        public override DistributedWriteTransaction PatchItemStream(
            Container container,
            PartitionKey partitionKey,
            string id,
            Stream streamPayload,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            if (streamPayload == null)
            {
                throw new ArgumentNullException(nameof(streamPayload));
            }

            this.operations.Add(
                new DistributedTransactionOperation(
                    operationType: OperationType.Patch,
                    operationIndex: this.operations.Count,
                    database: databaseId,
                    container: containerId,
                    partitionKey: partitionKey,
                    id: id,
                    requestOptions: requestOptions)
                {
                    ResourceStream = streamPayload
                });
            return this;
        }

        public override DistributedWriteTransaction UpsertItem<T>(
            Container container,
            PartitionKey partitionKey,
            string id,
            T resource,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            DistributedWriteTransactionCore.ValidateResource(resource);

            this.operations.Add(
                new DistributedTransactionOperation<T>(
                    operationType: OperationType.Upsert,
                    operationIndex: this.operations.Count,
                    databaseId,
                    containerId,
                    partitionKey,
                    id,
                    resource,
                    requestOptions));
            return this;
        }

        public override DistributedWriteTransaction UpsertItemStream(
            Container container,
            PartitionKey partitionKey,
            string id,
            Stream streamPayload,
            DistributedTransactionItemRequestOptions requestOptions = null)
        {
            (string databaseId, string containerId) = DistributedTransactionConstants.ValidateAndUnpackContainer(container, this.clientContext.Client);
            DistributedWriteTransactionCore.ValidateItemId(id);
            if (streamPayload == null)
            {
                throw new ArgumentNullException(nameof(streamPayload));
            }

            this.operations.Add(
                new DistributedTransactionOperation(
                    operationType: OperationType.Upsert,
                    operationIndex: this.operations.Count,
                    database: databaseId,
                    container: containerId,
                    partitionKey: partitionKey,
                    id: id,
                    requestOptions: requestOptions)
                {
                    ResourceStream = streamPayload
                });
            return this;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The server uses idempotency tokens for duplicate detection during the SDK's internal retries.
        /// Cancellation does not abort or roll back a transaction that may already have reached the service.
        /// When the outcome is unknown after cancellation or a network failure, reconcile the outcome
        /// using application-specific safeguards before deciding whether to submit another transaction.
        /// Executing a new transaction uses a new idempotency token and can apply the same writes twice.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Thrown if the transaction has no operations or execution has already started on this instance.</exception>
        /// <exception cref="OperationCanceledException">Thrown when cancellation is observed before or during execution. The write transaction may still have committed.</exception>
        public override Task<DistributedTransactionResponse> ExecuteTransactionAsync(CancellationToken cancellationToken = default)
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
                throw new InvalidOperationException("Cannot commit a distributed write transaction with zero operations. Add at least one write operation before committing.");
            }

            DistributedTransaction.ValidateRequestOptions(requestOptions);

            if (Interlocked.CompareExchange(ref this.isCommitInvoked, DistributedTransactionConstants.CommitStarted, DistributedTransactionConstants.CommitNotStarted) != DistributedTransactionConstants.CommitNotStarted)
            {
                throw new InvalidOperationException(CommitAlreadyCalledMessage);
            }

            // Snapshot here because the operation helper may defer execution.
            DistributedTransactionOperation[] operations = this.operations.ToArray();
            DistributedTransactionRequestOptions capturedOptions = (DistributedTransactionRequestOptions)requestOptions?.ShallowCopy();

            return this.clientContext.OperationHelperAsync(
                operationName: $"{nameof(DistributedWriteTransaction)}.{nameof(ExecuteTransactionAsync)}",
                containerName: null,
                databaseName: null,
                operationType: OperationType.CommitDistributedTransaction,
                requestOptions: capturedOptions,
                task: (trace) =>
                {
                    DistributedTransactionCommitter committer = new DistributedTransactionCommitter(
                        operations: operations,
                        clientContext: this.clientContext,
                        operationType: OperationType.CommitDistributedTransaction,
                        onDispatch: this.PublishIdempotencyToken,
                        requestOptions: capturedOptions);

                    return committer.ExecuteTransactionAsync(trace, cancellationToken);
                },
                openTelemetry: new (OpenTelemetryConstants.Operations.ExecuteDistributedWriteTransaction,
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

        private static void ValidateResource<T>(T resource)
        {
            if (resource == null)
            {
                throw new ArgumentNullException(nameof(resource));
            }
        }
    }
}
