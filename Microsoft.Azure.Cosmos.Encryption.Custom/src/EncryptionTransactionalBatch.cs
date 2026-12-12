//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;

    internal sealed class EncryptionTransactionalBatch : TransactionalBatch
    {
        private readonly Func<TransactionalBatch> createBatch;
        private readonly Encryptor encryptor;
        private readonly CosmosSerializer cosmosSerializer;
        private readonly JsonProcessor defaultJsonProcessor;
        private readonly object pendingOperationsLock = new ();
        private List<PendingOperation> pendingOperations = new ();

        public EncryptionTransactionalBatch(
            Func<TransactionalBatch> createBatch,
            Encryptor encryptor,
            CosmosSerializer cosmosSerializer,
            JsonProcessor defaultJsonProcessor)
        {
            this.createBatch = createBatch ?? throw new ArgumentNullException(nameof(createBatch));
            this.encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
            this.cosmosSerializer = cosmosSerializer ?? throw new ArgumentNullException(nameof(cosmosSerializer));
            this.defaultJsonProcessor = defaultJsonProcessor;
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
            requestOptions = StripJsonProcessorSelector(requestOptions, out _);
            return this.AddOperation((batch, _, _) => new ValueTask<TransactionalBatch>(batch.DeleteItem(id, requestOptions)));
        }

        public override TransactionalBatch ReadItem(
            string id,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            requestOptions = StripJsonProcessorSelector(requestOptions, out _);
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

            requestOptions = StripJsonProcessorSelector(requestOptions, out JsonProcessor? writeProcessor);
            return this.AddOperation((batch, ownedPayloads, cancellationToken) =>
            {
                if (requestOptions is EncryptionTransactionalBatchItemRequestOptions { EncryptionOptions: not null } encryptionOptions)
                {
                    return this.AddEncryptedStreamAsync(
                        batch,
                        operation,
                        id,
                        this.cosmosSerializer.ToStream(item),
                        encryptionOptions,
                        writeProcessor ?? JsonProcessor.Newtonsoft,
                        ownedPayloads,
                        ownsInput: true,
                        cancellationToken);
                }

                return new ValueTask<TransactionalBatch>(operation switch
                {
                    WriteOperation.Create => batch.CreateItem(item, requestOptions),
                    WriteOperation.Replace => batch.ReplaceItem(id, item, requestOptions),
                    WriteOperation.Upsert => batch.UpsertItem(item, requestOptions),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                });
            });
        }

        private TransactionalBatch AddItemStream(
            WriteOperation operation,
            string id,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions)
        {
            ArgumentValidation.ThrowIfNull(streamPayload, nameof(streamPayload));
            requestOptions = StripJsonProcessorSelector(requestOptions, out JsonProcessor? writeProcessor);
            return this.AddOperation((batch, ownedPayloads, cancellationToken) =>
                requestOptions is EncryptionTransactionalBatchItemRequestOptions { EncryptionOptions: not null } encryptionOptions
                    ? this.AddEncryptedStreamAsync(
                        batch,
                        operation,
                        id,
                        streamPayload,
                        encryptionOptions,
                        writeProcessor ?? JsonProcessor.Newtonsoft,
                        ownedPayloads,
                        ownsInput: false,
                        cancellationToken)
                    : new ValueTask<TransactionalBatch>(AddStream(batch, operation, id, streamPayload, requestOptions)));
        }

        private async ValueTask<TransactionalBatch> AddEncryptedStreamAsync(
            TransactionalBatch batch,
            WriteOperation operation,
            string id,
            Stream streamPayload,
            EncryptionTransactionalBatchItemRequestOptions requestOptions,
            JsonProcessor writeProcessor,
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
                        streamPayload, this.encryptor, requestOptions.EncryptionOptions, writeProcessor, diagnosticsContext, cancellationToken);
                }
                catch
                {
                    if (ownsInput && streamPayload != null)
                    {
                        DisposePayloadAfterFailure(streamPayload);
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

        private static void DisposePayloadAfterFailure(Stream stream)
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
            requestOptions = StripJsonProcessorSelector(requestOptions, out JsonProcessor? executionProcessor);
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
                        batch = await operation(batch, ownedPayloads, cancellationToken);
                    }

                    response = withRequestOptions
                        ? await batch.ExecuteAsync(requestOptions, cancellationToken)
                        : await batch.ExecuteAsync(cancellationToken);
                }
                catch
                {
                    foreach (Stream payload in ownedPayloads)
                    {
                        DisposePayloadAfterFailure(payload);
                    }

                    throw;
                }

                return await this.DecryptTransactionalBatchResponseAsync(
                    response,
                    executionProcessor ?? this.defaultJsonProcessor,
                    diagnosticsContext,
                    cancellationToken,
                    DecryptResultAsync);
            }
        }

        internal async Task<TransactionalBatchResponse> DecryptTransactionalBatchResponseAsync(
            TransactionalBatchResponse response,
            JsonProcessor batchJsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken,
            Func<Stream, Encryptor, JsonProcessor, CosmosDiagnosticsContext, CancellationToken, Task<(Stream, DecryptionContext)>> decryptResult)
        {
            List<TransactionalBatchOperationResult> decryptedTransactionalBatchOperationResults = new ();
            EncryptionTransactionalBatchResponse decryptedResponse = new (
                decryptedTransactionalBatchOperationResults,
                response,
                this.cosmosSerializer);

            try
            {
                foreach (TransactionalBatchOperationResult result in response)
                {
                    Stream resourceStream = result.ResourceStream;
                    if (response.IsSuccessStatusCode && resourceStream != null)
                    {
                        (Stream decryptedStream, _) = await decryptResult(
                            resourceStream, this.encryptor, batchJsonProcessor, diagnosticsContext, cancellationToken);

                        decryptedTransactionalBatchOperationResults.Add(
                            ReferenceEquals(resourceStream, decryptedStream)
                                ? result
                                : new EncryptionTransactionalBatchOperationResult(result, decryptedStream));
                    }
                    else
                    {
                        decryptedTransactionalBatchOperationResults.Add(result);
                    }
                }

                return decryptedResponse;
            }
            catch
            {
                try
                {
                    decryptedResponse.Dispose();
                }
                catch
                {
                    // Preserve the original failure after best-effort cleanup.
                }

                throw;
            }
        }

        internal static Task<(Stream, DecryptionContext)> DecryptResultAsync(
            Stream stream,
            Encryptor encryptor,
            JsonProcessor jsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            if (jsonProcessor == JsonProcessor.Newtonsoft)
            {
                if (!stream.CanSeek)
                {
                    throw new NotSupportedException("Newtonsoft batch result decryption requires a seekable stream.");
                }

                return EncryptionProcessor.DecryptAsync(stream, encryptor, diagnosticsContext, requestOptions: null, cancellationToken);
            }

            return EncryptionProcessor.DecryptAsync(stream, encryptor, jsonProcessor, legacyFallback: true, diagnosticsContext, cancellationToken);
        }

        private static TRequestOptions StripJsonProcessorSelector<TRequestOptions>(
            TRequestOptions requestOptions,
            out JsonProcessor? processor)
            where TRequestOptions : RequestOptions
        {
            processor = null;
            if (requestOptions?.Properties == null)
            {
                return requestOptions;
            }

            string selectedKey = null;
            object selector = null;
            foreach (KeyValuePair<string, object> property in requestOptions.Properties)
            {
                if (string.Equals(property.Key, JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, StringComparison.OrdinalIgnoreCase) &&
                    (selectedKey == null || property.Key == JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey))
                {
                    selectedKey = property.Key;
                    selector = property.Value;
                }
            }

            if (selectedKey == null)
            {
                return requestOptions;
            }

            processor = JsonProcessorRequestOptionsExtensions.TryParseJsonProcessor(selector, out JsonProcessor parsed) ? parsed : null;
            TRequestOptions sanitizedOptions = (TRequestOptions)requestOptions.ShallowCopy();
            Dictionary<string, object> properties = new ();
            foreach (KeyValuePair<string, object> property in requestOptions.Properties)
            {
                if (!string.Equals(property.Key, JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, StringComparison.OrdinalIgnoreCase))
                {
                    properties[property.Key] = property.Value;
                }
            }

            sanitizedOptions.Properties = properties.Count == 0 ? null : properties;
            return sanitizedOptions;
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
