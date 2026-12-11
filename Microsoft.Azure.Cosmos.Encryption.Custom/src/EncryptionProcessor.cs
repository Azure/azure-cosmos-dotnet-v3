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
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Custom.Transformation;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// Allows encrypting items in a container using Cosmos Legacy Encryption Algorithm and MDE Encryption Algorithm.
    /// </summary>
    internal static class EncryptionProcessor
    {
        internal static readonly JsonSerializerSettings JsonSerializerSettings = new ()
        {
            DateParseHandling = DateParseHandling.None,
        };

        internal static readonly CosmosJsonDotNetSerializer BaseSerializer = new (JsonSerializerSettings);

        private static readonly MdeEncryptionProcessor MdeEncryptionProcessor = new ();

        public static Task<Stream> EncryptAsync(
            Stream input,
            Encryptor encryptor,
            EncryptionItemRequestOptions requestOptions,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            return EncryptAsync(
                input,
                encryptor,
                requestOptions.EncryptionOptions,
                requestOptions.GetJsonProcessor(),
                diagnosticsContext,
                cancellationToken);
        }

        public static Task<Stream> EncryptAsync(
            Stream input,
            Encryptor encryptor,
            EncryptionTransactionalBatchItemRequestOptions requestOptions,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            return EncryptAsync(
                input,
                encryptor,
                requestOptions.EncryptionOptions,
                requestOptions.GetJsonProcessor(),
                diagnosticsContext,
                cancellationToken);
        }

#if NET8_0_OR_GREATER
        public static async Task EncryptAsync(
            Stream input,
            Stream output,
            Encryptor encryptor,
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ValidateInputForEncrypt(
                input,
                encryptor,
                encryptionOptions,
                jsonProcessor);

            if (!encryptionOptions.PathsToEncrypt.Any())
            {
                await input.CopyToAsync(output, cancellationToken);

                return;
            }

            if (encryptionOptions.EncryptionAlgorithm != CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized)
            {
                throw new NotSupportedException($"Streaming mode is only allowed for {nameof(CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized)}");
            }

            if (jsonProcessor != JsonProcessor.Stream)
            {
                throw new NotSupportedException($"Streaming mode is only allowed for {nameof(JsonProcessor.Stream)}");
            }

            await MdeEncryptionProcessor.EncryptAsync(input, output, encryptor, encryptionOptions, jsonProcessor, diagnosticsContext, cancellationToken);
        }
#endif

        /// <remarks>
        /// If there isn't any data that needs to be decrypted, input stream will be returned without any modification.
        /// Else input stream will be disposed, and a new stream is returned.
        /// In case of an exception, input stream won't be disposed, but position will be end of stream.
        /// </remarks>
        public static async Task<(Stream, DecryptionContext)> DecryptAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                return (input, null);
            }

            Debug.Assert(input.CanSeek);
            Debug.Assert(encryptor != null);
            Debug.Assert(diagnosticsContext != null);

            JObject itemJObj = RetrieveItem(input);
            JObject encryptionPropertiesJObj = RetrieveEncryptionProperties(itemJObj);

            if (encryptionPropertiesJObj == null)
            {
                input.Position = 0;
                return (input, null);
            }

            DecryptionContext decryptionContext = await DecryptInternalAsync(encryptor, diagnosticsContext, itemJObj, encryptionPropertiesJObj, cancellationToken);
            await input.DisposeCompatAsync();

            return (BaseSerializer.ToStream(itemJObj), decryptionContext);
        }

        public static async Task<(Stream, DecryptionContext)> DecryptAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            RequestOptions requestOptions,
            CancellationToken cancellationToken)
        {
            JsonProcessor processor = JsonProcessor.Newtonsoft;
#if NET8_0_OR_GREATER
            processor = requestOptions.GetJsonProcessor();
#endif
            return await DecryptItemAsync(input, encryptor, diagnosticsContext, processor, cancellationToken);
        }

        internal static async Task<(Stream, DecryptionContext)> DecryptItemAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            JsonProcessor processor,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                return (input, null);
            }

#if NET8_0_OR_GREATER
            if (processor == JsonProcessor.Stream)
            {
                return await DecryptStreamItemAsync(input, encryptor, legacyFallback: true, diagnosticsContext, cancellationToken);
            }
#else
            processor = JsonProcessor.Newtonsoft;
#endif

            Debug.Assert(input.CanSeek);
            Debug.Assert(encryptor != null);
            Debug.Assert(diagnosticsContext != null);

            // Try to peek at the content to check if it's legacy encryption algorithm
            // Some streams (e.g., those that only support async reads or contain malformed JSON) may throw exceptions
            // during synchronous peeking. In such cases, delegate directly to MdeEncryptionProcessor.
            try
            {
                JObject itemJObj = RetrieveItem(input);
                JObject encryptionPropertiesJObj = RetrieveEncryptionProperties(itemJObj);

                if (encryptionPropertiesJObj != null)
                {
                    // Parse encryption properties to check the algorithm
                    EncryptionProperties encryptionProperties = encryptionPropertiesJObj.ToObject<EncryptionProperties>();

#pragma warning disable CS0618 // Type or member is obsolete
                    if (string.Equals(encryptionProperties.EncryptionAlgorithm, CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized, StringComparison.Ordinal))
#pragma warning restore CS0618 // Type or member is obsolete
                    {
                        // Use legacy decryption for AEAes256CbcHmacSha256Randomized
                        DecryptionContext decryptionContext = await DecryptInternalAsync(encryptor, diagnosticsContext, itemJObj, encryptionPropertiesJObj, cancellationToken);
                        await input.DisposeCompatAsync();
                        return (BaseSerializer.ToStream(itemJObj), decryptionContext);
                    }
                }

                // For MDE algorithm or no encryption properties, delegate to MdeEncryptionProcessor
                input.Position = 0;
            }
            catch
            {
                // Stream doesn't support synchronous reads, contains malformed JSON, or other parsing error.
                // Reset position and delegate to MdeEncryptionProcessor which uses async reads and will handle errors appropriately.
                input.Position = 0;
            }

            return await MdeEncryptionProcessor.DecryptAsync(input, encryptor, processor, diagnosticsContext, cancellationToken);
        }

        public static async Task<DecryptionContext> DecryptAsync(
            Stream input,
            Stream output,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            RequestOptions requestOptions,
            CancellationToken cancellationToken)
        {
            return await MdeEncryptionProcessor.DecryptAsync(input, output, encryptor, diagnosticsContext, requestOptions, cancellationToken);
        }

        public static async Task<(Stream stream, DecryptionContext decryptableContext)> DecryptAsync(
            Stream input,
            Encryptor encryptor,
            JsonProcessor jsonProcessor,
            bool legacyFallback,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
#if NET8_0_OR_GREATER
            if (jsonProcessor == JsonProcessor.Stream)
            {
                return await DecryptStreamItemAsync(input, encryptor, legacyFallback, diagnosticsContext, cancellationToken);
            }
#endif
            if (legacyFallback && jsonProcessor == JsonProcessor.Newtonsoft)
            {
                return await DecryptItemAsync(input, encryptor, diagnosticsContext, jsonProcessor, cancellationToken);
            }

            (Stream stream, DecryptionContext context) = await MdeEncryptionProcessor.DecryptAsync(
                input, encryptor, jsonProcessor, diagnosticsContext, cancellationToken);
            if (context == null)
            {
                input.Position = 0;
                return (input, null);
            }

            return (stream, context);
        }

#if NET8_0_OR_GREATER
        internal static async Task<PooledMemoryStream> CopyToSeekableStreamAsync(Stream input, CancellationToken cancellationToken)
        {
            PooledMemoryStream copy = new ();
            try
            {
                await input.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                copy.Position = 0;
                return copy;
            }
            catch
            {
                await copy.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task<(Stream, DecryptionContext)> DecryptStreamItemAsync(
            Stream input,
            Encryptor encryptor,
            bool legacyFallback,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                return (null, null);
            }

            if (input.CanSeek)
            {
                return await MdeEncryptionProcessor.DecryptStreamItemAsync(
                    input, encryptor, legacyFallback, diagnosticsContext, cancellationToken).ConfigureAwait(false);
            }

            PooledMemoryStream copy = await CopyToSeekableStreamAsync(input, cancellationToken).ConfigureAwait(false);
            Stream result = null;
            try
            {
                (result, DecryptionContext context) = await MdeEncryptionProcessor.DecryptStreamItemAsync(
                    copy, encryptor, legacyFallback, diagnosticsContext, cancellationToken).ConfigureAwait(false);
                await input.DisposeAsync().ConfigureAwait(false);
                return (result, context);
            }
            catch
            {
                await copy.DisposeAsync().ConfigureAwait(false);
                if (result != null && !ReferenceEquals(result, copy))
                {
                    await result.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
        }
#endif

        public static async Task<(JObject, DecryptionContext)> DecryptAsync(
            JObject document,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            Debug.Assert(document != null);

            Debug.Assert(encryptor != null);

            JObject encryptionPropertiesJObj = RetrieveEncryptionProperties(document);

            if (encryptionPropertiesJObj == null)
            {
                return (document, null);
            }

            DecryptionContext decryptionContext = await DecryptInternalAsync(encryptor, diagnosticsContext, document, encryptionPropertiesJObj, cancellationToken);

            return (document, decryptionContext);
        }

        /// <remarks>
        /// If there isn't any PathsToEncrypt, input stream will be returned without any modification.
        /// Else input stream will be disposed, and a new stream is returned.
        /// In case of an exception, input stream won't be disposed, but position will be end of stream.
        /// </remarks>
        internal static async Task<Stream> EncryptAsync(
            Stream input,
            Encryptor encryptor,
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ValidateInputForEncrypt(
                input,
                encryptor,
                encryptionOptions,
                jsonProcessor);

            if (!encryptionOptions.PathsToEncrypt.Any())
            {
                return input;
            }
#pragma warning disable CS0618 // Type or member is obsolete
            return encryptionOptions.EncryptionAlgorithm switch
            {
                CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized => await MdeEncryptionProcessor.EncryptAsync(input, encryptor, encryptionOptions, jsonProcessor, diagnosticsContext, cancellationToken),
                CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized => await AeAesEncryptionProcessor.EncryptAsync(input, encryptor, encryptionOptions, cancellationToken),
                _ => throw new NotSupportedException($"Encryption Algorithm : {encryptionOptions.EncryptionAlgorithm} is not supported."),
            };
#pragma warning restore CS0618 // Type or member is obsolete
        }

        private static async Task<DecryptionContext> DecryptInternalAsync(Encryptor encryptor, CosmosDiagnosticsContext diagnosticsContext, JObject itemJObj, JObject encryptionPropertiesJObj, CancellationToken cancellationToken)
        {
            EncryptionProperties encryptionProperties = encryptionPropertiesJObj.ToObject<EncryptionProperties>();
#pragma warning disable CS0618 // Type or member is obsolete
            DecryptionContext decryptionContext = encryptionProperties.EncryptionAlgorithm switch
            {
                CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized => await MdeEncryptionProcessor.DecryptObjectAsync(
                    itemJObj,
                    encryptor,
                    encryptionProperties,
                    diagnosticsContext,
                    cancellationToken),
                CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized => await AeAesEncryptionProcessor.DecryptContentAsync(
                    itemJObj,
                    encryptionProperties,
                    encryptor,
                    diagnosticsContext,
                    cancellationToken),
                _ => throw new NotSupportedException($"Encryption Algorithm : {encryptionProperties.EncryptionAlgorithm} is not supported."),
            };
#pragma warning restore CS0618 // Type or member is obsolete
            return decryptionContext;
        }

        internal static DecryptionContext CreateDecryptionContext(
            List<string> pathsDecrypted,
            string dataEncryptionKeyId)
        {
            DecryptionInfo decryptionInfo = new (
                pathsDecrypted,
                dataEncryptionKeyId);

            DecryptionContext decryptionContext = new (
                new List<DecryptionInfo>() { decryptionInfo });

            return decryptionContext;
        }

        private static void ValidateInputForEncrypt(
            Stream input,
            Encryptor encryptor,
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor)
        {
            ArgumentValidation.ThrowIfNull(input);
            ArgumentValidation.ThrowIfNull(encryptor);
            ArgumentValidation.ThrowIfNull(encryptionOptions);

            encryptionOptions.Validate(jsonProcessor);
        }

        private static JObject RetrieveItem(
            Stream input)
        {
            Debug.Assert(input != null);

            using StreamReader sr = new (input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
            using JsonTextReader jsonTextReader = new (sr);
            jsonTextReader.ArrayPool = JsonArrayPool.Instance;
            JsonSerializerSettings jsonSerializerSettings = new ()
            {
                DateParseHandling = DateParseHandling.None,
                MaxDepth = 64, // https://github.com/advisories/GHSA-5crp-9r3c-p9vr
            };

            return Newtonsoft.Json.JsonSerializer.Create(jsonSerializerSettings).Deserialize<JObject>(jsonTextReader);
        }

        private static JObject RetrieveEncryptionProperties(
            JObject item)
        {
            JProperty encryptionPropertiesJProp = item.Property(Constants.EncryptedInfo);
            JObject encryptionPropertiesJObj = null;
            if (encryptionPropertiesJProp?.Value != null && encryptionPropertiesJProp.Value.Type == JTokenType.Object)
            {
                encryptionPropertiesJObj = (JObject)encryptionPropertiesJProp.Value;
            }

            return encryptionPropertiesJObj;
        }

        internal static Task<List<DecryptableItem>> ConvertResponseToDecryptableItemsAsync(
            Stream content,
            Encryptor encryptor,
            CosmosSerializer cosmosSerializer,
            JsonProcessor jsonProcessor,
            CancellationToken cancellationToken)
        {
            ArgumentValidation.ThrowIfNull(content);
            ArgumentValidation.ThrowIfNull(encryptor);
            ArgumentValidation.ThrowIfNull(cosmosSerializer);

            return jsonProcessor switch
            {
#if NET8_0_OR_GREATER
                JsonProcessor.Stream => ConvertResponseToDecryptableItemsStreamAsync(content, encryptor, cosmosSerializer, cancellationToken),
#endif
                JsonProcessor.Newtonsoft => Task.FromResult(ConvertResponseToDecryptableItemsNewtonsoft(content, encryptor, cosmosSerializer)),
                _ => throw new NotImplementedException(),
            };
        }

        internal static async Task<Stream> DeserializeAndDecryptResponseAsync(
            Stream content,
            Encryptor encryptor,
            JsonProcessor jsonProcessor,
            CancellationToken cancellationToken)
        {
            return jsonProcessor switch
            {
#if NET8_0_OR_GREATER
                JsonProcessor.Stream => await MdeEncryptionProcessor.DecryptJsonArrayStreamAsync(
                    content, encryptor, CosmosDiagnosticsContext.Create(null), cancellationToken),
#endif
                _ => await DecryptJsonArrayNewtonsoftAsync(content, encryptor, cancellationToken),
            };
        }

        internal static async Task<ResponseMessage> DecryptFeedResponseAsync(
            ResponseMessage response,
            Encryptor encryptor,
            JsonProcessor jsonProcessor,
            CancellationToken cancellationToken)
        {
            if (!response.IsSuccessStatusCode || response.Content is not Stream input)
            {
                return response;
            }

            try
            {
                Stream content = await DeserializeAndDecryptResponseAsync(
                    input, encryptor, jsonProcessor, cancellationToken).ConfigureAwait(false);
#if NET8_0_OR_GREATER
                if (jsonProcessor == JsonProcessor.Stream && !ReferenceEquals(input, content))
                {
                    try
                    {
                        // QueryResponse exposes a lazy body through its Content override.
                        // Its base Dispose only closes the base response's stored body.
                        await input.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        await content.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
#endif
                return new DecryptedResponseMessage(response, content);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

#if NET8_0_OR_GREATER
        internal static bool IsLegacyAeadAlgorithm(string algorithm)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            return string.Equals(algorithm, CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized, StringComparison.Ordinal);
#pragma warning restore CS0618 // Type or member is obsolete
        }

        internal static async Task<(Stream, DecryptionContext)> DecryptLegacyAeadAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            using IDisposable scope = diagnosticsContext.CreateScope("EncryptionProcessor.Decrypt.LegacyAead");
            return await DecryptAsync(input, encryptor, diagnosticsContext, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<List<DecryptableItem>> ConvertResponseToDecryptableItemsStreamAsync(
            Stream content,
            Encryptor encryptor,
            CosmosSerializer cosmosSerializer,
            CancellationToken cancellationToken)
        {
            List<DecryptableItem> decryptableItems = new ();

            try
            {
                await foreach (Stream itemStream in JsonArrayStreamSplitter.SplitIntoSubstreamsAsync(content, cancellationToken).ConfigureAwait(false))
                {
                    StreamDecryptableItem item = new (
                        itemStream,
                        encryptor,
                        cosmosSerializer);

                    decryptableItems.Add(item);
                }

                return decryptableItems;
            }
            catch
            {
                // If the splitter throws after yielding one or more documents, every StreamDecryptableItem
                // already in the list owns a pooled buffer the caller will never see (so cannot dispose).
                // Drain the partial list before re-throwing so those buffers are returned and cleared.
                foreach (DecryptableItem partialItem in decryptableItems)
                {
                    if (partialItem is IAsyncDisposable asyncDisposable)
                    {
                        try
                        {
                            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Swallow per-item disposal failures so the remaining orphans are still
                            // drained and the original cause is rethrown.
                        }
                    }
                }

                throw;
            }
        }
#endif

        private static List<DecryptableItem> ConvertResponseToDecryptableItemsNewtonsoft(
            Stream content,
            Encryptor encryptor,
            CosmosSerializer cosmosSerializer)
        {
            JObject contentJObj = BaseSerializer.FromStream<JObject>(content);

            if (contentJObj.SelectToken(Constants.DocumentsResourcePropertyName) is not JArray documents)
            {
                throw new InvalidOperationException("Feed Response body contract was violated. Feed Response did not have an array of Documents.");
            }

            List<DecryptableItem> decryptableItems = new (documents.Count);

            foreach (JToken value in documents)
            {
                DecryptableItemCore item = new (
                    value,
                    encryptor,
                    cosmosSerializer);

                decryptableItems.Add(item);
            }

            return decryptableItems;
        }

        private static async Task<Stream> DecryptJsonArrayNewtonsoftAsync(Stream content, Encryptor encryptor, CancellationToken cancellationToken)
        {
            using IDisposable selectionScope = CosmosDiagnosticsContext.Create(null).CreateScope(
                CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + nameof(JsonProcessor.Newtonsoft));
            JObject contentJObj = BaseSerializer.FromStream<JObject>(content);

            if (contentJObj.SelectToken(Constants.DocumentsResourcePropertyName) is not JArray documents)
            {
                throw new InvalidOperationException("Feed Response body contract was violated. Feed response did not have an array of Documents");
            }

            foreach (JToken value in documents)
            {
                if (value is not JObject document)
                {
                    continue;
                }

                CosmosDiagnosticsContext diagnosticsContext = CosmosDiagnosticsContext.Create(null);
                await DecryptAsync(
                    document,
                    encryptor,
                    diagnosticsContext,
                    cancellationToken);
            }

            // the contents of contentJObj get decrypted in place for MDE algorithm model, and for legacy model _ei property is removed
            // and corresponding decrypted properties are added back in the documents.
            return BaseSerializer.ToStream(contentJObj);
        }
    }
}