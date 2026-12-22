//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.Transformation;

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

#if NET8_0_OR_GREATER
internal sealed class SystemTextJsonStreamAdapter : IMdeJsonProcessorAdapter
{
    private readonly StreamProcessor streamProcessor;

    public SystemTextJsonStreamAdapter(StreamProcessor streamProcessor)
    {
        this.streamProcessor = streamProcessor;
    }

    public async Task<Stream> EncryptAsync(Stream input, Encryptor encryptor, EncryptionOptions options, CancellationToken cancellationToken)
    {
        PooledMemoryStream ms = new ();
        try
        {
            await this.streamProcessor.EncryptStreamAsync(input, ms, encryptor, options, cancellationToken);
            return ms;  // Ownership transfers successfully
        }
        catch
        {
            // CRITICAL: Dispose PooledMemoryStream on exception to prevent memory leak
            await ms.DisposeAsync();
            throw;  // Rethrow to preserve original exception
        }
    }

    public Task EncryptAsync(Stream input, Stream output, Encryptor encryptor, EncryptionOptions options, JsonProcessor jsonProcessor, CancellationToken cancellationToken)
    {
        if (jsonProcessor != JsonProcessor.Stream)
        {
            throw new NotSupportedException("This overload is only supported for Stream JsonProcessor");
        }

        return this.streamProcessor.EncryptStreamAsync(input, output, encryptor, options, cancellationToken);
    }

    public async Task<(Stream, DecryptionContext)> DecryptAsync(Stream input, Encryptor encryptor, CosmosDiagnosticsContext diagnosticsContext, CancellationToken cancellationToken, EncryptionIntegrityPolicy integrityPolicy = null)
    {
        integrityPolicy = EncryptionIntegrityPolicy.OrDefault(integrityPolicy);
        EncryptionProperties properties = await ReadMdeEncryptionPropertiesStreamingAsync(input, integrityPolicy, cancellationToken);
        if (properties == null)
        {
            await ValidateUnencryptedDocumentAsync(input, integrityPolicy, cancellationToken);
            return (input, null);
        }

        RentArrayBufferWriter bufferWriter = new (PooledStreamConfiguration.Current.StreamInitialCapacity);
        try
        {
            DecryptionContext context = await this.streamProcessor.DecryptStreamAsync(input, bufferWriter, encryptor, properties, diagnosticsContext, cancellationToken, integrityPolicy);

            // This adapter owns input-stream disposal on the success path (matching the Newtonsoft
            // adapter and the documented processor contract). EncryptionProcessor.DecryptAsync also
            // disposes input on success; Stream.Dispose is idempotent, so the double-dispose is
            // benign. Do not rely on either layer alone to release the input.
            await input.DisposeAsync();
            return (new ReadOnlyBufferWriterStream(bufferWriter), context);
        }
        catch
        {
            bufferWriter.Dispose();
            throw;
        }
    }

    public async Task<DecryptionContext> DecryptAsync(Stream input, Stream output, Encryptor encryptor, CosmosDiagnosticsContext diagnosticsContext, CancellationToken cancellationToken, EncryptionIntegrityPolicy integrityPolicy = null)
    {
        integrityPolicy = EncryptionIntegrityPolicy.OrDefault(integrityPolicy);
        EncryptionProperties properties = await ReadMdeEncryptionPropertiesStreamingAsync(input, integrityPolicy, cancellationToken);
        if (properties == null)
        {
            await ValidateUnencryptedDocumentAsync(input, integrityPolicy, cancellationToken);
            if (input.CanSeek)
            {
                input.Position = 0;
            }

            return null;
        }

        DecryptionContext context = await this.streamProcessor.DecryptStreamAsync(input, output, encryptor, properties, diagnosticsContext, cancellationToken, integrityPolicy);
        await input.DisposeAsync();
        return context;
    }

    /// <summary>
    /// Reads encryption properties via <see cref="EncryptionPropertiesStreamReader"/>.
    /// Returns null when no <c>_ei</c> property is present. Throws
    /// <see cref="NotSupportedException"/> if the document uses a non-MDE algorithm.
    /// </summary>
    private static async Task<EncryptionProperties> ReadMdeEncryptionPropertiesStreamingAsync(Stream input, EncryptionIntegrityPolicy integrityPolicy, CancellationToken cancellationToken)
    {
        EncryptionProperties encryptionProperties = await EncryptionPropertiesStreamReader.ReadAsync(input, PooledJsonSerializer.SerializerOptions, cancellationToken).ConfigureAwait(false);

        if (encryptionProperties == null)
        {
            return null;
        }

#pragma warning disable CS0618
        if (encryptionProperties.EncryptionAlgorithm != CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized)
        {
            integrityPolicy.ValidateAlgorithm(encryptionProperties.EncryptionAlgorithm);
            throw new NotSupportedException($"JsonProcessor.Stream is not supported for encryption algorithm '{encryptionProperties.EncryptionAlgorithm}'. Only '{CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized}' is supported with the Stream processor.");
        }
#pragma warning restore CS0618

        return encryptionProperties;
    }

    private static async Task ValidateUnencryptedDocumentAsync(Stream input, EncryptionIntegrityPolicy integrityPolicy, CancellationToken cancellationToken)
    {
        if (!integrityPolicy.HasRequiredEncryptedPaths)
        {
            return;
        }

        long position = input.Position;
        input.Position = 0;
        using PooledMemoryStream copy = new ();
        await input.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        input.Position = position;
        integrityPolicy.ValidateUnencryptedDocument(copy.GetBuffer().AsSpan(0, (int)copy.Length));
    }
}
#endif