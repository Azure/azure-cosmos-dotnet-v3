// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.Transformation
{
    using System;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json.Linq;

    internal class MdeEncryptionProcessor
    {
        internal MdeJObjectEncryptionProcessor JObjectEncryptionProcessor { get; set; } = new MdeJObjectEncryptionProcessor();

#if NET8_0_OR_GREATER
        internal StreamProcessor StreamProcessor { get; set; } = new StreamProcessor();
#endif

        private readonly Lazy<IMdeJsonProcessorAdapter> newtonsoftAdapter;
#if NET8_0_OR_GREATER
        private readonly Lazy<SystemTextJsonStreamAdapter> streamAdapter;
#endif

        public MdeEncryptionProcessor()
        {
            this.newtonsoftAdapter = new Lazy<IMdeJsonProcessorAdapter>(() => new NewtonsoftAdapter(this.JObjectEncryptionProcessor));
#if NET8_0_OR_GREATER
            this.streamAdapter = new Lazy<SystemTextJsonStreamAdapter>(() => new SystemTextJsonStreamAdapter(this.StreamProcessor));
#endif
        }

        public async Task<Stream> EncryptAsync(
            Stream input,
            Encryptor encryptor,
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken token)
        {
            ArgumentValidation.ThrowIfNull(diagnosticsContext);

            using IDisposable selectionScope = diagnosticsContext.CreateScope(CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + jsonProcessor);

            IMdeJsonProcessorAdapter adapter = this.GetAdapter(jsonProcessor);
            return await adapter.EncryptAsync(input, encryptor, encryptionOptions, token);
        }

        internal async Task<DecryptionContext> DecryptObjectAsync(
            JObject document,
            Encryptor encryptor,
            EncryptionProperties encryptionProperties,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            return await this.JObjectEncryptionProcessor.DecryptObjectAsync(document, encryptor, encryptionProperties, diagnosticsContext, cancellationToken);
        }

        public async Task<(Stream, DecryptionContext)> DecryptAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            RequestOptions requestOptions,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                return (input, null);
            }

            ArgumentValidation.ThrowIfNull(diagnosticsContext);

            JsonProcessor jsonProcessor = this.GetRequestedJsonProcessor(requestOptions);

            return await this.DecryptAsync(input, encryptor, jsonProcessor, diagnosticsContext, cancellationToken);
        }

        public async Task<(Stream, DecryptionContext)> DecryptAsync(
            Stream input,
            Encryptor encryptor,
            JsonProcessor jsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            using IDisposable selectionScope = diagnosticsContext.CreateScope(CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + jsonProcessor);

            IMdeJsonProcessorAdapter adapter = this.GetAdapter(jsonProcessor);

            return await adapter.DecryptAsync(input, encryptor, diagnosticsContext, cancellationToken);
        }

        public async Task<DecryptionContext> DecryptAsync(
            Stream input,
            Stream output,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            RequestOptions requestOptions,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                return null;
            }

            ArgumentValidation.ThrowIfNull(diagnosticsContext);

            JsonProcessor jsonProcessor = this.GetRequestedJsonProcessor(requestOptions);
#if NET8_0_OR_GREATER
            using IDisposable selectionScope = diagnosticsContext.CreateScope(CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + jsonProcessor);
#endif

            IMdeJsonProcessorAdapter adapter = this.GetAdapter(jsonProcessor);
            return await adapter.DecryptAsync(input, output, encryptor, diagnosticsContext, cancellationToken);
        }

        public async Task EncryptAsync(
            Stream input,
            Stream output,
            Encryptor encryptor,
            EncryptionOptions encryptionOptions,
            JsonProcessor jsonProcessor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ArgumentValidation.ThrowIfNull(diagnosticsContext);

#if NET8_0_OR_GREATER
            if (jsonProcessor == JsonProcessor.Stream)
            {
                using IDisposable selectionScope = diagnosticsContext.CreateScope(CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Stream);
                IMdeJsonProcessorAdapter adapter = this.GetAdapter(JsonProcessor.Stream);
                await adapter.EncryptAsync(input, output, encryptor, encryptionOptions, jsonProcessor, cancellationToken);
                return;
            }
#endif

            // Fall back to Newtonsoft for netstandard2.0 or when Stream processor not requested
            IMdeJsonProcessorAdapter newtonsoftAdapter = this.GetAdapter(JsonProcessor.Newtonsoft);
            Stream encryptedStream = await newtonsoftAdapter.EncryptAsync(input, encryptor, encryptionOptions, cancellationToken);
            await encryptedStream.CopyToAsync(output);
            await encryptedStream.DisposeCompatAsync();
        }

#if NET8_0_OR_GREATER
        internal async Task<(Stream, DecryptionContext)> DecryptStreamItemAsync(
            Stream input,
            Encryptor encryptor,
            bool legacyFallback,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            EncryptionProperties properties = await EncryptionPropertiesStreamReader.ReadAsync(
                input, PooledJsonSerializer.SerializerOptions, cancellationToken).ConfigureAwait(false);
            if (legacyFallback && EncryptionProcessor.IsLegacyAeadAlgorithm(properties?.EncryptionAlgorithm))
            {
                return await EncryptionProcessor.DecryptLegacyAeadAsync(
                    input, encryptor, diagnosticsContext, cancellationToken).ConfigureAwait(false);
            }

            using IDisposable selectionScope = diagnosticsContext.CreateScope(
                CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + nameof(JsonProcessor.Stream));
            return await this.streamAdapter.Value.DecryptWithMetadataAsync(
                input, encryptor, properties, diagnosticsContext, cancellationToken).ConfigureAwait(false);
        }

        public async Task<Stream> DecryptJsonArrayStreamAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            using IDisposable selectionScope = diagnosticsContext.CreateScope(
                CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + nameof(JsonProcessor.Stream));
            return await this.StreamProcessor.DecryptJsonArrayStreamAsync(input, encryptor, diagnosticsContext, cancellationToken);
        }
#endif

        private JsonProcessor GetRequestedJsonProcessor(RequestOptions requestOptions)
        {
#if NET8_0_OR_GREATER
            if (requestOptions != null && requestOptions.TryReadJsonProcessorOverride(out JsonProcessor overrideProcessor))
            {
                return overrideProcessor;
            }
#endif

            return JsonProcessor.Newtonsoft;
        }

        private IMdeJsonProcessorAdapter GetAdapter(JsonProcessor jsonProcessor)
        {
            return jsonProcessor switch
            {
                JsonProcessor.Newtonsoft => this.newtonsoftAdapter.Value,
#if NET8_0_OR_GREATER
                JsonProcessor.Stream => this.streamAdapter.Value,
#endif
                _ => throw new NotSupportedException($"JsonProcessor '{jsonProcessor}' is not supported on this platform. " +
                                                     $"Supported processors: {string.Join(", ", Enum.GetNames(typeof(JsonProcessor)))}")
            };
        }
    }
}
