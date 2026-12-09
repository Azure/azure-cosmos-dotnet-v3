//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "To be fixed, tracked in issue #1575")]
    internal sealed class EncryptionTransactionalBatch : TransactionalBatch
    {
        private readonly Encryptor encryptor;
        private readonly CosmosSerializer cosmosSerializer;
        private readonly JsonProcessor defaultJsonProcessor;
        private readonly Func<TransactionalBatch> transactionalBatchFactory;
        private readonly object operationStateLock = new ();
        private List<JsonProcessor?> operationJsonProcessorOverrides = new ();
        private TransactionalBatch transactionalBatch;

        public EncryptionTransactionalBatch(
            Func<TransactionalBatch> transactionalBatchFactory,
            Encryptor encryptor,
            CosmosSerializer cosmosSerializer,
            JsonProcessor defaultJsonProcessor)
        {
            this.transactionalBatchFactory = transactionalBatchFactory ?? throw new ArgumentNullException(nameof(transactionalBatchFactory));
            this.encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
            this.cosmosSerializer = cosmosSerializer ?? throw new ArgumentNullException(nameof(cosmosSerializer));
            this.defaultJsonProcessor = defaultJsonProcessor;
            this.transactionalBatch = this.CreateTransactionalBatch();
        }

        public override TransactionalBatch CreateItem<T>(
            T item,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(item, nameof(item));
            if (requestOptions is not EncryptionTransactionalBatchItemRequestOptions encryptionItemRequestOptions ||
                encryptionItemRequestOptions.EncryptionOptions == null)
            {
                requestOptions = SelectAndSanitize(
                    requestOptions,
                    this.defaultJsonProcessor,
                    storeSelectedProcessor: false,
                    out _,
                    out JsonProcessor? jsonProcessorOverride);
                lock (this.operationStateLock)
                {
                    this.transactionalBatch = this.transactionalBatch.CreateItem(
                        item,
                        requestOptions);
                    this.operationJsonProcessorOverrides.Add(jsonProcessorOverride);
                }

                return this;
            }

            Stream itemStream = this.cosmosSerializer.ToStream<T>(item);
            return this.CreateItemStream(
                itemStream,
                requestOptions);
        }

        public override TransactionalBatch CreateItemStream(
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            return this.EnqueueStreamWrite(StreamWriteOperation.Create, streamPayload, requestOptions);
        }

        public override TransactionalBatch DeleteItem(
            string id,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            requestOptions = SelectAndSanitize(
                requestOptions,
                this.defaultJsonProcessor,
                storeSelectedProcessor: false,
                out _,
                out JsonProcessor? jsonProcessorOverride);
            lock (this.operationStateLock)
            {
                this.transactionalBatch = this.transactionalBatch.DeleteItem(
                    id,
                    requestOptions);
                this.operationJsonProcessorOverrides.Add(jsonProcessorOverride);
            }

            return this;
        }

        public override TransactionalBatch ReadItem(
            string id,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            requestOptions = SelectAndSanitize(
                requestOptions,
                this.defaultJsonProcessor,
                storeSelectedProcessor: false,
                out _,
                out JsonProcessor? jsonProcessorOverride);
            lock (this.operationStateLock)
            {
                this.transactionalBatch = this.transactionalBatch.ReadItem(
                    id,
                    requestOptions);
                this.operationJsonProcessorOverrides.Add(jsonProcessorOverride);
            }

            return this;
        }

        public override TransactionalBatch ReplaceItem<T>(
            string id,
            T item,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            ArgumentValidation.ThrowIfNull(item, nameof(item));
            if (requestOptions is not EncryptionTransactionalBatchItemRequestOptions encryptionItemRequestOptions ||
                encryptionItemRequestOptions.EncryptionOptions == null)
            {
                requestOptions = SelectAndSanitize(
                    requestOptions,
                    this.defaultJsonProcessor,
                    storeSelectedProcessor: false,
                    out _,
                    out JsonProcessor? jsonProcessorOverride);
                lock (this.operationStateLock)
                {
                    this.transactionalBatch = this.transactionalBatch.ReplaceItem(
                        id,
                        item,
                        requestOptions);
                    this.operationJsonProcessorOverrides.Add(jsonProcessorOverride);
                }

                return this;
            }

            Stream itemStream = this.cosmosSerializer.ToStream<T>(item);
            return this.ReplaceItemStream(
                id,
                itemStream,
                requestOptions);
        }

        public override TransactionalBatch ReplaceItemStream(
            string id,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(id, nameof(id));
            return this.EnqueueStreamWrite(StreamWriteOperation.Replace, streamPayload, requestOptions, id);
        }

        public override TransactionalBatch UpsertItem<T>(
            T item,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            ArgumentValidation.ThrowIfNull(item, nameof(item));
            if (requestOptions is not EncryptionTransactionalBatchItemRequestOptions encryptionItemRequestOptions ||
                encryptionItemRequestOptions.EncryptionOptions == null)
            {
                requestOptions = SelectAndSanitize(
                    requestOptions,
                    this.defaultJsonProcessor,
                    storeSelectedProcessor: false,
                    out _,
                    out JsonProcessor? jsonProcessorOverride);
                lock (this.operationStateLock)
                {
                    this.transactionalBatch = this.transactionalBatch.UpsertItem(
                        item,
                        requestOptions);
                    this.operationJsonProcessorOverrides.Add(jsonProcessorOverride);
                }

                return this;
            }

            Stream itemStream = this.cosmosSerializer.ToStream<T>(item);
            return this.UpsertItemStream(
                itemStream,
                requestOptions);
        }

        public override TransactionalBatch UpsertItemStream(
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions = null)
        {
            return this.EnqueueStreamWrite(StreamWriteOperation.Upsert, streamPayload, requestOptions);
        }

        private enum StreamWriteOperation
        {
            Create,
            Replace,
            Upsert,
        }

        private TransactionalBatch EnqueueStreamWrite(
            StreamWriteOperation operation,
            Stream streamPayload,
            TransactionalBatchItemRequestOptions requestOptions,
            string id = null)
        {
            ArgumentValidation.ThrowIfNull(streamPayload, nameof(streamPayload));
            EncryptionOptions encryptionOptions = (requestOptions as EncryptionTransactionalBatchItemRequestOptions)?.EncryptionOptions;
            requestOptions = SelectAndSanitize(
                requestOptions,
                encryptionOptions != null ? JsonProcessor.Newtonsoft : this.defaultJsonProcessor,
                storeSelectedProcessor: encryptionOptions != null,
                out JsonProcessor jsonProcessor,
                out JsonProcessor? jsonProcessorOverride);

            Stream queuedStream = streamPayload;
            try
            {
                if (encryptionOptions != null)
                {
                    CosmosDiagnosticsContext diagnosticsContext = CosmosDiagnosticsContext.Create(requestOptions);
                    using (diagnosticsContext.CreateScope("EncryptItemStream"))
                    {
                        queuedStream = EncryptionProcessor.EncryptAsync(
                            streamPayload,
                            this.encryptor,
                            CreateProcessorPinnedRequestOptions(encryptionOptions, jsonProcessor),
                            diagnosticsContext,
                            cancellationToken: default).Result;
                    }
                }

                lock (this.operationStateLock)
                {
                    // Reserve the metadata before transferring ownership of the stream to the inner batch.
                    List<JsonProcessor?> overrides = this.operationJsonProcessorOverrides;
                    overrides.Add(jsonProcessorOverride);
                    try
                    {
                        this.transactionalBatch = operation switch
                        {
                            StreamWriteOperation.Create => this.transactionalBatch.CreateItemStream(queuedStream, requestOptions),
                            StreamWriteOperation.Replace => this.transactionalBatch.ReplaceItemStream(id, queuedStream, requestOptions),
                            StreamWriteOperation.Upsert => this.transactionalBatch.UpsertItemStream(queuedStream, requestOptions),
                            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                        };
                    }
                    catch
                    {
                        overrides.RemoveAt(overrides.Count - 1);
                        throw;
                    }
                }
            }
            catch
            {
                if (!ReferenceEquals(queuedStream, streamPayload))
                {
                    try
                    {
                        queuedStream.Dispose();
                    }
                    catch (Exception exception)
                    {
                        System.Diagnostics.Trace.TraceWarning("Rejected batch stream cleanup failed: {0}", exception.GetType().Name);
                    }
                }

                throw;
            }

            return this;
        }

        public override async Task<TransactionalBatchResponse> ExecuteAsync(
            CancellationToken cancellationToken = default)
        {
            CosmosDiagnosticsContext diagnosticsContext = CosmosDiagnosticsContext.Create(options: null);
            using (diagnosticsContext.CreateScope("TransactionalBatch.ExecuteAsync"))
            {
                TransactionalBatch currentBatch = this.DetachCurrentBatch(
                    out List<JsonProcessor?> operationJsonProcessorOverrides);
                TransactionalBatchResponse response = await currentBatch.ExecuteAsync(cancellationToken);
                return await this.DecryptTransactionalBatchResponseAsync(
                    response,
                    this.defaultJsonProcessor,
                    operationJsonProcessorOverrides,
                    diagnosticsContext,
                    cancellationToken,
                    DecryptResultAsync);
            }
        }

        public override async Task<TransactionalBatchResponse> ExecuteAsync(
            TransactionalBatchRequestOptions requestOptions,
            CancellationToken cancellationToken = default)
        {
            requestOptions = SelectAndSanitize(
                requestOptions,
                this.defaultJsonProcessor,
                storeSelectedProcessor: false,
                out JsonProcessor jsonProcessor,
                out _);
            CosmosDiagnosticsContext diagnosticsContext = CosmosDiagnosticsContext.Create(options: null);
            using (diagnosticsContext.CreateScope("TransactionalBatch.ExecuteAsync.WithRequestOptions"))
            {
                TransactionalBatch currentBatch = this.DetachCurrentBatch(
                    out List<JsonProcessor?> operationJsonProcessorOverrides);
                TransactionalBatchResponse response = await currentBatch.ExecuteAsync(requestOptions, cancellationToken);
                return await this.DecryptTransactionalBatchResponseAsync(
                    response,
                    jsonProcessor,
                    operationJsonProcessorOverrides,
                    diagnosticsContext,
                    cancellationToken,
                    DecryptResultAsync);
            }
        }

        private TransactionalBatch CreateTransactionalBatch()
        {
            return this.transactionalBatchFactory()
                ?? throw new InvalidOperationException("Transactional batch factory returned null.");
        }

        private TransactionalBatch DetachCurrentBatch(out List<JsonProcessor?> operationJsonProcessorOverrides)
        {
            lock (this.operationStateLock)
            {
                // The SDK can defer capturing its operations until after ExecuteAsync returns.
                // Prepare both replacements before changing state so factory failures retain queued operations.
                TransactionalBatch nextBatch = this.CreateTransactionalBatch();
                List<JsonProcessor?> nextOverrides = new ();
                TransactionalBatch currentBatch = this.transactionalBatch;
                operationJsonProcessorOverrides = this.operationJsonProcessorOverrides;
                this.transactionalBatch = nextBatch;
                this.operationJsonProcessorOverrides = nextOverrides;
                return currentBatch;
            }
        }

        internal async Task<TransactionalBatchResponse> DecryptTransactionalBatchResponseAsync(
            TransactionalBatchResponse response,
            JsonProcessor batchJsonProcessor,
            IReadOnlyList<JsonProcessor?> operationJsonProcessorOverrides,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken,
            Func<Stream, Encryptor, JsonProcessor, CosmosDiagnosticsContext, CancellationToken, Task<(Stream, DecryptionContext)>> decryptResult)
        {
            List<TransactionalBatchOperationResult> decryptedTransactionalBatchOperationResults = new ();
            EncryptionTransactionalBatchResponse decryptedResponse = new (
                decryptedTransactionalBatchOperationResults,
                response,
                this.cosmosSerializer);
            int operationIndex = 0;

            try
            {
                int operationCount = operationJsonProcessorOverrides.Count;
                if (response.Count != operationCount)
                {
                    throw CreateResultCountMismatchException(operationCount, response.Count);
                }

                foreach (TransactionalBatchOperationResult result in response)
                {
                    if (operationIndex >= operationCount)
                    {
                        throw CreateResultCountMismatchException(operationCount, operationIndex + 1);
                    }

                    Stream resourceStream = result.ResourceStream;
                    if (response.IsSuccessStatusCode && resourceStream != null)
                    {
                        JsonProcessor jsonProcessor = operationJsonProcessorOverrides[operationIndex] ?? batchJsonProcessor;
                        (Stream decryptedStream, _) = await decryptResult(
                            resourceStream, this.encryptor, jsonProcessor, diagnosticsContext, cancellationToken);

                        decryptedTransactionalBatchOperationResults.Add(
                            ReferenceEquals(resourceStream, decryptedStream)
                                ? result
                                : new EncryptionTransactionalBatchOperationResult(result, decryptedStream));
                    }
                    else
                    {
                        decryptedTransactionalBatchOperationResults.Add(result);
                    }

                    operationIndex++;
                }

                if (operationIndex != operationCount)
                {
                    throw CreateResultCountMismatchException(operationCount, operationIndex);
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
                    // Preserve the original decryption or response-shape failure after best-effort cleanup.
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

        private static InvalidOperationException CreateResultCountMismatchException(
            int operationCount,
            int resultCount)
        {
            return new InvalidOperationException(
                $"Transactional batch response contained {resultCount} operation results for {operationCount} operations.");
        }

        private static TRequestOptions SelectAndSanitize<TRequestOptions>(
            TRequestOptions requestOptions,
            JsonProcessor defaultJsonProcessor,
            bool storeSelectedProcessor,
            out JsonProcessor jsonProcessor,
            out JsonProcessor? jsonProcessorOverride)
            where TRequestOptions : RequestOptions
        {
            bool hasSelector = TryGetBatchJsonProcessorProperty(requestOptions, out object selector);
            bool hasOverride = JsonProcessorRequestOptionsExtensions.TryParseJsonProcessor(selector, out jsonProcessor);
            if (!hasOverride)
            {
                jsonProcessor = defaultJsonProcessor;
            }

            jsonProcessorOverride = hasOverride || storeSelectedProcessor ? jsonProcessor : null;
            if (!hasSelector)
            {
                return requestOptions;
            }

            TRequestOptions sanitizedOptions = (TRequestOptions)requestOptions.ShallowCopy();
            Dictionary<string, object> properties = new ();
            foreach (KeyValuePair<string, object> property in requestOptions.Properties)
            {
                if (!IsBatchJsonProcessorProperty(property.Key))
                {
                    properties[property.Key] = property.Value;
                }
            }

            sanitizedOptions.Properties = properties.Count == 0 ? null : properties;
            return sanitizedOptions;
        }

        private static bool TryGetBatchJsonProcessorProperty(RequestOptions requestOptions, out object value)
        {
            value = null;
            bool found = false;
            if (requestOptions?.Properties != null)
            {
                foreach (KeyValuePair<string, object> property in requestOptions.Properties)
                {
                    if (property.Key == JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey)
                    {
                        value = property.Value;
                        return true;
                    }

                    if (!found && IsBatchJsonProcessorProperty(property.Key))
                    {
                        value = property.Value;
                        found = true;
                    }
                }
            }

            return found;
        }

        private static bool IsBatchJsonProcessorProperty(string key)
        {
            return string.Equals(key, JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, StringComparison.OrdinalIgnoreCase);
        }

        private static EncryptionTransactionalBatchItemRequestOptions CreateProcessorPinnedRequestOptions(
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor)
        {
            return new EncryptionTransactionalBatchItemRequestOptions
            {
                EncryptionOptions = encryptionOptions,
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, jsonProcessor },
                },
            };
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
