//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;

    internal sealed class EncryptionTransactionalBatch : TransactionalBatch
    {
        private readonly Func<TransactionalBatch> createBatch;
        private readonly Encryptor encryptor;
        private readonly CosmosSerializer cosmosSerializer;
        private readonly object pendingOperationsLock = new ();
        private List<PendingOperation> pendingOperations = new ();

        public EncryptionTransactionalBatch(
            Func<TransactionalBatch> createBatch,
            Encryptor encryptor,
            CosmosSerializer cosmosSerializer)
        {
            this.createBatch = createBatch ?? throw new ArgumentNullException(nameof(createBatch));
            this.encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
            this.cosmosSerializer = cosmosSerializer ?? throw new ArgumentNullException(nameof(cosmosSerializer));
        }

        private enum WriteOperation
        {
            Create,
            Replace,
            Upsert,
        }

        private delegate ValueTask<TransactionalBatch> PendingOperation(
            TransactionalBatch batch,
            List<Stream> ownedPayloads,
            CancellationToken cancellationToken);

        public override TransactionalBatch CreateItem<T>(
            T item,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            return this.AddItem(WriteOperation.Create, id: null, item, requestOptions);
        }

        public override TransactionalBatch CreateItemStream(
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            return this.AddItemStream(WriteOperation.Create, id: null, streamPayload, requestOptions);
        }

        public override TransactionalBatch DeleteItem(
            string id,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            return this.AddOperation((batch, _, _) => new ValueTask<TransactionalBatch>(batch.DeleteItem(id, requestOptions)));
        }

        public override TransactionalBatch ReadItem(
            string id,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            return this.AddOperation((batch, _, _) => new ValueTask<TransactionalBatch>(batch.ReadItem(id, requestOptions)));
        }

        public override TransactionalBatch ReplaceItem<T>(
            string id,
            T item,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            return this.AddItem(WriteOperation.Replace, id, item, requestOptions);
        }

        public override TransactionalBatch ReplaceItemStream(
            string id,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            return this.AddItemStream(WriteOperation.Replace, id, streamPayload, requestOptions);
        }

        public override TransactionalBatch UpsertItem<T>(
            T item,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            return this.AddItem(WriteOperation.Upsert, id: null, item, requestOptions);
        }

        public override TransactionalBatch UpsertItemStream(
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            return this.AddItemStream(WriteOperation.Upsert, id: null, streamPayload, requestOptions);
        }

        public override Task<TransactionalBatchResponse> ExecuteAsync(
            CancellationToken cancellationToken = default)
        {
            return this.ExecuteCoreAsync(requestOptions: null, withRequestOptions: false, cancellationToken);
        }

        public override Task<TransactionalBatchResponse> ExecuteAsync(
            TransactionalBatchRequestOptions requestOptions,
            CancellationToken cancellationToken = default)
        {
            return this.ExecuteCoreAsync(requestOptions, withRequestOptions: true, cancellationToken);
        }

        private TransactionalBatch AddOperation(PendingOperation operation)
        {
            lock (this.pendingOperationsLock)
            {
                this.pendingOperations.Add(operation);
            }

            return this;
        }

        private TransactionalBatch AddItem<T>(
            WriteOperation operation,
            string id,
            T item,
            TransactionalBatchItemRequestOptions requestOptions)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            EncryptionOptions encryptionOptions = SnapshotEncryptionOptions(requestOptions);
            if (encryptionOptions != null)
            {
                JsonProcessor jsonProcessor = requestOptions.GetJsonProcessor();
                return this.AddOperation((batch, ownedPayloads, cancellationToken) => this.AddEncryptedStreamAsync(
                    batch, operation, id, this.cosmosSerializer.ToStream(item), requestOptions, encryptionOptions, jsonProcessor, ownedPayloads, ownsInput: true, cancellationToken));
            }

            return this.AddOperation((batch, _, _) => new ValueTask<TransactionalBatch>(operation switch
            {
                WriteOperation.Create => batch.CreateItem(item, requestOptions),
                WriteOperation.Replace => batch.ReplaceItem(id, item, requestOptions),
                WriteOperation.Upsert => batch.UpsertItem(item, requestOptions),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            }));
        }

        private TransactionalBatch AddItemStream(
            WriteOperation operation,
            string id,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions)
        {
            ArgumentValidation.ThrowIfNull(streamPayload, nameof(streamPayload));
            EncryptionOptions encryptionOptions = SnapshotEncryptionOptions(requestOptions);
            if (encryptionOptions != null)
            {
                JsonProcessor jsonProcessor = requestOptions.GetJsonProcessor();
                return this.AddOperation((batch, ownedPayloads, cancellationToken) => this.AddEncryptedStreamAsync(
                    batch, operation, id, streamPayload, requestOptions, encryptionOptions, jsonProcessor, ownedPayloads, ownsInput: false, cancellationToken));
            }

            return this.AddOperation((batch, _, _) => new ValueTask<TransactionalBatch>(AddStream(batch, operation, id, streamPayload, requestOptions)));
        }

        private static EncryptionOptions SnapshotEncryptionOptions(TransactionalBatchItemRequestOptions requestOptions)
        {
            if (requestOptions is not EncryptionTransactionalBatchItemRequestOptions { EncryptionOptions: { } options })
            {
                return null;
            }

            return new EncryptionOptions
            {
                DataEncryptionKeyId = options.DataEncryptionKeyId,
                EncryptionAlgorithm = options.EncryptionAlgorithm,
                PathsToEncrypt = options.PathsToEncrypt?.ToArray(),
            };
        }

        private async ValueTask<TransactionalBatch> AddEncryptedStreamAsync(
            TransactionalBatch batch,
            WriteOperation operation,
            string id,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions,
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor,
            List<Stream> ownedPayloads,
            bool ownsInput,
            CancellationToken cancellationToken)
        {
            CosmosDiagnosticsContext diagnosticsContext = CosmosDiagnosticsContext.Create(requestOptions);
            Stream encrypted;
            using (diagnosticsContext.CreateScope("EncryptItemStream"))
            {
                try
                {
                    encrypted = await EncryptionProcessor.EncryptAsync(
                        streamPayload, this.encryptor, encryptionOptions, jsonProcessor, diagnosticsContext, cancellationToken);
                }
                catch
                {
                    if (ownsInput && streamPayload != null)
                    {
                        DisposePayload(streamPayload);
                    }

                    throw;
                }

                // No selected paths can return the original stream; do not take ownership of caller input here.
                if (ownsInput || !ReferenceEquals(encrypted, streamPayload))
                {
                    ownedPayloads.Add(encrypted);
                }
            }

            return AddStream(batch, operation, id, encrypted, requestOptions);
        }

        private static TransactionalBatch AddStream(
            TransactionalBatch batch,
            WriteOperation operation,
            string id,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions)
        {
            return operation switch
            {
                WriteOperation.Create => batch.CreateItemStream(streamPayload, requestOptions),
                WriteOperation.Replace => batch.ReplaceItemStream(id, streamPayload, requestOptions),
                WriteOperation.Upsert => batch.UpsertItemStream(streamPayload, requestOptions),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };
        }

        private static void DisposePayload(Stream stream)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception exception)
            {
                // A cleanup failure must not hide the original encryption or batch-building exception.
                Trace.TraceWarning("Failed to dispose a transactional batch payload: {0}", exception.GetType().FullName);
            }
        }

        private async Task<TransactionalBatchResponse> ExecuteCoreAsync(
            TransactionalBatchRequestOptions requestOptions,
            bool withRequestOptions,
            CancellationToken cancellationToken)
        {
            List<PendingOperation> operations;
            lock (this.pendingOperationsLock)
            {
                operations = this.pendingOperations;
                this.pendingOperations = new List<PendingOperation>();
            }

            CosmosDiagnosticsContext diagnosticsContext = CosmosDiagnosticsContext.Create(options: null);
            using (diagnosticsContext.CreateScope(withRequestOptions
                ? "TransactionalBatch.ExecuteAsync.WithRequestOptions"
                : "TransactionalBatch.ExecuteAsync"))
            {
                TransactionalBatch batch = this.createBatch();
                List<Stream> ownedPayloads = new ();
                TransactionalBatchResponse response;
                try
                {
                    foreach (PendingOperation operation in operations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        batch = await operation(batch, ownedPayloads, cancellationToken);
                    }

                    response = withRequestOptions
                        ? await batch.ExecuteAsync(requestOptions, cancellationToken)
                        : await batch.ExecuteAsync(cancellationToken);
                }
                finally
                {
                    // The SDK has finished reading request payloads; do not retain pooled buffers in the response.
                    foreach (Stream payload in ownedPayloads)
                    {
                        DisposePayload(payload);
                    }
                }

                return await this.DecryptTransactionalBatchResponseAsync(
                    response,
                    diagnosticsContext,
                    cancellationToken);
            }
        }

        private async Task<TransactionalBatchResponse> DecryptTransactionalBatchResponseAsync(
            TransactionalBatchResponse response,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            List<TransactionalBatchOperationResult> decryptedTransactionalBatchOperationResults = new ();

            foreach (TransactionalBatchOperationResult result in response)
            {
                if (response.IsSuccessStatusCode && result.ResourceStream != null)
                {
                    (Stream decryptedStream, _) = await EncryptionProcessor.DecryptAsync(
                        result.ResourceStream,
                        this.encryptor,
                        diagnosticsContext,
                        requestOptions: null,
                        cancellationToken);

                    decryptedTransactionalBatchOperationResults.Add(new EncryptionTransactionalBatchOperationResult(result, decryptedStream));
                }
                else
                {
                    decryptedTransactionalBatchOperationResults.Add(result);
                }
            }

            return new EncryptionTransactionalBatchResponse(
                decryptedTransactionalBatchOperationResults,
                response,
                this.cosmosSerializer);
        }

        public override TransactionalBatch PatchItem(
            string id,
            IReadOnlyList<PatchOperation> patchOperations,
            TransactionalBatchPatchItemRequestOptions requestOptions = null)
        {
            throw new NotImplementedException();
        }
    }
}
