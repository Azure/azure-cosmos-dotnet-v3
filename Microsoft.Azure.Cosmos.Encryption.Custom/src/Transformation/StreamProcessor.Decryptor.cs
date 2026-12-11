// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.Transformation
{
    using System;
    using System.Buffers;
    using System.Buffers.Text;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Data.Encryption.Cryptography.Serializers;

    internal partial class StreamProcessor
    {
        private static readonly SqlBitSerializer SqlBoolSerializer = new ();
        private static readonly SqlFloatSerializer SqlDoubleSerializer = new ();
        private static readonly SqlBigIntSerializer SqlLongSerializer = new ();

        private static readonly JsonReaderOptions JsonReaderOptions = new () { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        private static readonly JsonSerializerOptions JsonSerializerOptions = new () { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };

        internal static int InitialBufferSize { get; set; } = 16384;

        internal MdeEncryptor Encryptor { get; set; } = new MdeEncryptor();

        internal async Task<Stream> DecryptJsonArrayStreamAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(input);
            if (!input.CanRead)
            {
                throw new NotSupportedException("The feed response stream must be readable.");
            }

            if (input.CanSeek && input.CanWrite)
            {
                await this.DecryptJsonArrayStreamInPlaceAsync(input, encryptor, diagnosticsContext, cancellationToken).ConfigureAwait(false);
                return input;
            }

            return await this.DecryptJsonArrayToNewStreamAsync(input, encryptor, diagnosticsContext, cancellationToken).ConfigureAwait(false);
        }

        private async Task<Stream> DecryptJsonArrayToNewStreamAsync(
            Stream input,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            long? originalPosition = input.CanSeek ? input.Position : null;
            PooledMemoryStream output = new (InitialBufferSize);
            try
            {
                try
                {
                    if (originalPosition.HasValue)
                    {
                        input.Position = 0;
                    }

                    await this.ProcessJsonArrayStreamAsync(input, encryptor, diagnosticsContext, output, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (originalPosition.HasValue)
                    {
                        input.Position = originalPosition.Value;
                    }
                }

                output.Position = 0;
                return output;
            }
            catch
            {
                await output.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal async Task DecryptJsonArrayStreamInPlaceAsync(
            Stream stream,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(encryptor);
            ArgumentNullException.ThrowIfNull(diagnosticsContext);

            if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek)
            {
                throw new NotSupportedException("Stream must support read, write, and seek operations for in-place decryption.");
            }

            using PooledMemoryStream tempOutputStream = new (InitialBufferSize);

            stream.Position = 0;

            await this.ProcessJsonArrayStreamAsync(
                stream,
                encryptor,
                diagnosticsContext,
                tempOutputStream,
                cancellationToken).ConfigureAwait(false);

            OverwriteStreamInPlace(stream, tempOutputStream);
        }

        private async Task ProcessJsonArrayStreamAsync(
            Stream stream,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            Stream outputStream,
            CancellationToken cancellationToken)
        {
            using RentArrayBufferWriter objectBuffer = new (InitialBufferSize);
            using RentArrayBufferWriter decryptedObjectBuffer = new (InitialBufferSize);
            JsonReaderState readerState = new (JsonReaderOptions);
            JsonArrayTraversalState traversalState = JsonArrayTraversalState.CreateInitial();

            int leftOver = 0;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);

            JsonSegmentWriter writeSegment = (segment, insideDocument) =>
                WriteSegment(segment, insideDocument, objectBuffer, outputStream);

            try
            {
                while (true)
                {
                    int bytesRead = await stream.ReadAsync(buffer.AsMemory(leftOver, buffer.Length - leftOver), cancellationToken).ConfigureAwait(false);
                    int dataLength = leftOver + bytesRead;
                    bool isFinalBlock = bytesRead == 0;
                    int consumed = 0;
                    ProcessResult result;
                    do
                    {
                        result = JsonFeedStreamHelper.ProcessChunk(
                            buffer.AsSpan(consumed, dataLength - consumed),
                            isFinalBlock,
                            ref readerState,
                            ref traversalState,
                            writeSegment);
                        consumed += result.BytesConsumed;

                        if (result.ObjectCompleted)
                        {
                            await this.ProcessCapturedObjectAsync(
                                objectBuffer,
                                decryptedObjectBuffer,
                                outputStream,
                                encryptor,
                                diagnosticsContext,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                    while (result.ObjectCompleted);

                    if (isFinalBlock)
                    {
                        break;
                    }

                    leftOver = dataLength - consumed;
                    buffer = JsonFeedStreamHelper.HandleLeftOver(
                        buffer,
                        dataLength,
                        leftOver,
                        consumed,
                        JsonFeedStreamHelper.MaximumBufferSize);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private static void WriteSegment(
            ReadOnlySpan<byte> segment,
            bool insideDocument,
            RentArrayBufferWriter objectBuffer,
            Stream tempOutputStream)
        {
            if (!insideDocument)
            {
                tempOutputStream.Write(segment);
                return;
            }

            Span<byte> destination = objectBuffer.GetSpan(segment.Length);
            segment.CopyTo(destination);
            objectBuffer.Advance(segment.Length);
        }

        private static void OverwriteStreamInPlace(Stream destination, PooledMemoryStream decrypted)
        {
            // SetLength(0) destroys the original ciphertext, so the refill must be uninterruptible: a
            // cancellation or partial write between the truncate and the rewrite would corrupt the response
            // body irrecoverably. The decrypted payload is already materialized in the pooled buffer, so we
            // copy it back synchronously (a memcpy that cannot be cancelled mid-way). Cancellation is still
            // observed during the decrypt loop that precedes this call.
            destination.Position = 0;
            destination.SetLength(0);

            if (decrypted.TryGetBuffer(out ArraySegment<byte> buffer) && buffer.Count > 0)
            {
                destination.Write(buffer.Array, buffer.Offset, buffer.Count);
            }

            destination.Position = 0;
        }

        private async Task ProcessCapturedObjectAsync(
            RentArrayBufferWriter objectBuffer,
            RentArrayBufferWriter decryptedObjectBuffer,
            Stream outputStream,
            Encryptor encryptor,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            (byte[] objectBytes, int length) = objectBuffer.WrittenBuffer;

            EncryptionProperties encryptionProperties = this.TryExtractEncryptionProperties(objectBytes, length);
            if (encryptionProperties == null)
            {
                WriteBufferedObject(objectBytes, length, objectBuffer, outputStream);
                return;
            }

            if (EncryptionProcessor.IsLegacyAeadAlgorithm(encryptionProperties.EncryptionAlgorithm))
            {
                using MemoryStream input = new (objectBytes, 0, length, writable: false);
                StreamDecryptionResult legacy = await EncryptionProcessor.DecryptLegacyAeadAsync(
                    input, encryptor, diagnosticsContext, cancellationToken).ConfigureAwait(false);
                using (legacy.Content)
                {
                    await legacy.Content.CopyToAsync(outputStream, cancellationToken).ConfigureAwait(false);
                }

                objectBuffer.Clear();
                return;
            }

            await this.DecryptEncryptedObjectAsync(
                objectBytes,
                length,
                objectBuffer,
                decryptedObjectBuffer,
                outputStream,
                encryptor,
                encryptionProperties,
                diagnosticsContext,
                cancellationToken).ConfigureAwait(false);
        }

        private async Task DecryptEncryptedObjectAsync(
            byte[] objectBytes,
            int length,
            RentArrayBufferWriter objectBuffer,
            RentArrayBufferWriter decryptedObjectBuffer,
            Stream outputStream,
            Encryptor encryptor,
            EncryptionProperties encryptionProperties,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            using MemoryStream objectInput = new (objectBytes, 0, length, writable: false);
            decryptedObjectBuffer.Clear();

            // The per-object DecryptionContext is intentionally discarded: the feed/array path surfaces
            // only the decrypted stream to callers (like the Newtonsoft path), so a page-level summary has
            // no consumer. Failures still propagate as exceptions, and the per-item context is still
            // surfaced on the point-read / lazy DecryptableItem path. A future per-page summary should be
            // returned to the caller (who already holds the plaintext), never emitted to telemetry, to
            // avoid leaking the encryption schema and key ids.
            _ = await this.DecryptStreamAsync(
                objectInput,
                decryptedObjectBuffer,
                encryptor,
                encryptionProperties,
                diagnosticsContext,
                cancellationToken).ConfigureAwait(false);

            WriteDecryptedPayload(decryptedObjectBuffer, outputStream);
            decryptedObjectBuffer.Clear();
            objectBuffer.Clear();
        }

        private static void WriteBufferedObject(byte[] objectBytes, int length, RentArrayBufferWriter objectBuffer, Stream outputStream)
        {
            outputStream.Write(objectBytes, 0, length);
            objectBuffer.Clear();
        }

        private static void WriteDecryptedPayload(RentArrayBufferWriter decryptedObjectBuffer, Stream outputStream)
        {
            ReadOnlySpan<byte> decryptedSpan = decryptedObjectBuffer.WrittenSpan;
            if (!decryptedSpan.IsEmpty)
            {
                outputStream.Write(decryptedSpan);
            }
        }

        private EncryptionProperties TryExtractEncryptionProperties(byte[] buffer, int length)
        {
            try
            {
                ReadOnlySpan<byte> document = new (buffer, 0, length);
                Utf8JsonReader reader = new (document, JsonReaderOptions);
                int metadataStart = -1;
                int metadataLength = 0;

                while (reader.Read())
                {
                    if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                    {
                        continue;
                    }

                    if (!reader.ValueTextEquals(this.encryptionPropertiesNameBytes))
                    {
                        if (!reader.TrySkip())
                        {
                            return null;
                        }

                        continue;
                    }

                    if (!reader.Read())
                    {
                        return null;
                    }

                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        int objectStart = checked((int)reader.TokenStartIndex);
                        if (!reader.TrySkip())
                        {
                            return null;
                        }

                        metadataStart = objectStart;
                        metadataLength = checked((int)reader.BytesConsumed - objectStart);
                    }
                    else
                    {
                        if (!reader.TrySkip())
                        {
                            return null;
                        }

                        metadataStart = -1;
                        metadataLength = 0;
                    }
                }

                return metadataStart < 0
                    ? null
                    : JsonSerializer.Deserialize<EncryptionProperties>(
                        document.Slice(metadataStart, metadataLength),
                        JsonSerializerOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        internal async Task<StreamDecryptionResult> DecryptStreamAsync(
            Stream input,
            Encryptor encryptor,
            EncryptionProperties properties,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            if (properties == null)
            {
                return new StreamDecryptionResult(input, null);
            }

            RentArrayBufferWriter writer = new (PooledStreamConfiguration.Current.StreamInitialCapacity);
            try
            {
                DecryptionContext context = await this.DecryptStreamAsync(
                    input, writer, encryptor, properties, diagnosticsContext, cancellationToken).ConfigureAwait(false);
                await input.DisposeAsync().ConfigureAwait(false);
                return new StreamDecryptionResult(new ReadOnlyBufferWriterStream(writer), context);
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        internal async Task<DecryptionContext> DecryptStreamAsync(
            Stream inputStream,
            Stream outputStream,
            Encryptor encryptor,
            EncryptionProperties properties,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(outputStream);
            if (!outputStream.CanSeek)
            {
                throw new ArgumentException("Output stream must be seekable.", nameof(outputStream));
            }

            using RentArrayBufferWriter bufferWriter = new (PooledStreamConfiguration.Current.StreamInitialCapacity);
            DecryptionContext context = await this.DecryptStreamAsync(inputStream, bufferWriter, encryptor, properties, diagnosticsContext, cancellationToken);
            await bufferWriter.CopyToAsync(outputStream, cancellationToken).ConfigureAwait(false);
            outputStream.Position = 0;
            return context;
        }

        internal async Task<DecryptionContext> DecryptStreamAsync(
            Stream inputStream,
            IBufferWriter<byte> outputBufferWriter,
            Encryptor encryptor,
            EncryptionProperties properties,
            CosmosDiagnosticsContext diagnosticsContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(inputStream);
            ArgumentNullException.ThrowIfNull(outputBufferWriter);
            ArgumentNullException.ThrowIfNull(encryptor);
            ArgumentNullException.ThrowIfNull(properties);
            _ = diagnosticsContext;

            if (properties.EncryptionFormatVersion != EncryptionFormatVersion.Mde)
            {
                throw new NotSupportedException($"Unknown encryption format version: {properties.EncryptionFormatVersion}. Please upgrade your SDK to the latest version.");
            }

            if (properties.EncryptionAlgorithm != CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized)
            {
                throw new NotSupportedException($"JsonProcessor.Stream does not support encryption algorithm '{properties.EncryptionAlgorithm}'.");
            }

            int encryptedPathCount = properties.EncryptedPaths is ICollection<string> ec ? ec.Count : properties.EncryptedPaths.Count();
            using ArrayPoolManager arrayPoolManager = new (initialRentCapacity: (encryptedPathCount * 2) + 4);

            MdeCryptoOperationAdapter cryptoOperationAdapter = await MdeCryptoOperationAdapter.CreateAsync(
                encryptor,
                properties.DataEncryptionKeyId,
                properties.EncryptionAlgorithm,
                this.Encryptor,
                cancellationToken).ConfigureAwait(false);
            if (cryptoOperationAdapter.UsesPublicEncryptor)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            List<string> pathsDecrypted = new (encryptedPathCount);
            using Utf8JsonWriter writer = new (outputBufferWriter);

            byte[] buffer = arrayPoolManager.Rent(PooledStreamConfiguration.Current.StreamProcessorBufferSize);

            JsonReaderState state = new (JsonReaderOptions);

            (byte[] nameBytes, string fullPath)[] encryptedPathsTable = BuildEncryptedPathsTable(properties.EncryptedPaths);

            int leftOver = 0;

            bool isFinalBlock = false;
            bool isIgnoredBlock = false;

            string decryptPropertyName = null;
            Task<MdeCryptoResult> pendingCryptoOperation = null;
            TypeMarker pendingTypeMarker = default;
            string pendingDecryptPropertyName = null;

            while (!isFinalBlock)
            {
                int dataLength = await inputStream.ReadAsync(buffer.AsMemory(leftOver, buffer.Length - leftOver), cancellationToken);
                int dataSize = dataLength + leftOver;
                isFinalBlock = dataLength == 0;

                while (true)
                {
                    pendingCryptoOperation = null;
                    long bytesConsumed = this.TransformDecryptBuffer(
                        buffer.AsSpan(0, dataSize),
                        cryptoOperationAdapter,
                        pathsDecrypted,
                        writer,
                        ref state,
                        encryptedPathsTable,
                        arrayPoolManager,
                        isFinalBlock,
                        ref isIgnoredBlock,
                        ref decryptPropertyName,
                        ref pendingCryptoOperation,
                        ref pendingTypeMarker,
                        ref pendingDecryptPropertyName);
                    int remaining = dataSize - (int)bytesConsumed;

                    if (pendingCryptoOperation != null)
                    {
                        MdeCryptoResult result = await pendingCryptoOperation.ConfigureAwait(false);
                        WriteDecryptedValue(writer, pendingTypeMarker, result.Buffer, result.Length);
                        pathsDecrypted.Add(pendingDecryptPropertyName);
                        pendingDecryptPropertyName = null;

                        if (remaining == 0)
                        {
                            leftOver = 0;
                            break;
                        }

                        buffer.AsSpan((int)bytesConsumed, remaining).CopyTo(buffer);
                        dataSize = remaining;
                        continue;
                    }

                    leftOver = remaining;
                    buffer = HandleReadBuffer(
                        buffer,
                        dataSize,
                        leftOver,
                        isFinalBlock,
                        arrayPoolManager,
                        JsonFeedStreamHelper.MaximumBufferSize);
                    break;
                }
            }

            writer.Flush();

            return EncryptionProcessor.CreateDecryptionContext(pathsDecrypted, properties.DataEncryptionKeyId);
        }

        internal static byte[] HandleReadBuffer(
            byte[] buffer,
            int dataSize,
            int leftOver,
            bool isFinalBlock,
            ArrayPoolManager arrayPoolManager,
            int maxBufferSize)
        {
            if (leftOver == buffer.Length && !isFinalBlock)
            {
                int newSize = checked(buffer.Length * 2);
                if (newSize > maxBufferSize)
                {
                    throw new InvalidOperationException($"JSON document or token does not fit within the maximum buffer size of {maxBufferSize} bytes");
                }

                byte[] newBuffer = arrayPoolManager.Rent(newSize);
                buffer.AsSpan(0, dataSize).CopyTo(newBuffer);
                return newBuffer;
            }

            if (leftOver != 0)
            {
                buffer.AsSpan(dataSize - leftOver, leftOver).CopyTo(buffer);
            }

            return buffer;
        }

        private long TransformDecryptBuffer(
            ReadOnlySpan<byte> buffer,
            MdeCryptoOperationAdapter cryptoOperationAdapter,
            List<string> pathsDecrypted,
            Utf8JsonWriter writer,
            ref JsonReaderState state,
            (byte[] nameBytes, string fullPath)[] encryptedPathsTable,
            ArrayPoolManager arrayPoolManager,
            bool isFinalBlock,
            ref bool isIgnoredBlock,
            ref string decryptPropertyName,
            ref Task<MdeCryptoResult> pendingCryptoOperation,
            ref TypeMarker pendingTypeMarker,
            ref string pendingDecryptPropertyName)
        {
            Utf8JsonReader reader = new (buffer, isFinalBlock, state);

            while (reader.Read())
            {
                JsonTokenType tokenType = reader.TokenType;

                if (isIgnoredBlock)
                {
                    if (reader.CurrentDepth == 1 && IsIgnoredValueComplete(tokenType))
                    {
                        isIgnoredBlock = false;
                    }

                    continue;
                }

                switch (tokenType)
                {
                    case JsonTokenType.String:
                        if (decryptPropertyName == null)
                        {
                            WriteStringValueVerbatim(writer, ref reader, arrayPoolManager);
                        }
                        else
                        {
                            if (!this.TryTransformDecryptProperty(
                                ref reader,
                                cryptoOperationAdapter,
                                writer,
                                arrayPoolManager,
                                out pendingCryptoOperation,
                                out pendingTypeMarker))
                            {
                                pendingDecryptPropertyName = decryptPropertyName;
                                decryptPropertyName = null;
                                state = reader.CurrentState;
                                return reader.BytesConsumed;
                            }

                            pathsDecrypted.Add(decryptPropertyName);
                        }

                        decryptPropertyName = null;
                        break;
                    case JsonTokenType.Number:
                        decryptPropertyName = null;
                        writer.WriteRawValue(reader.ValueSpan);
                        break;
                    case JsonTokenType.None: // Unreachable: pre-first-Read state
                        decryptPropertyName = null;
                        break;
                    case JsonTokenType.StartObject:
                        decryptPropertyName = null;
                        writer.WriteStartObject();
                        break;
                    case JsonTokenType.EndObject:
                        decryptPropertyName = null;
                        writer.WriteEndObject();
                        break;
                    case JsonTokenType.StartArray:
                        decryptPropertyName = null;
                        writer.WriteStartArray();
                        break;
                    case JsonTokenType.EndArray:
                        decryptPropertyName = null;
                        writer.WriteEndArray();
                        break;
                    case JsonTokenType.PropertyName:
                        if (reader.CurrentDepth == 1)
                        {
                            string matchedPath = null;
                            for (int i = 0; i < encryptedPathsTable.Length; i++)
                            {
                                if (reader.ValueTextEquals(encryptedPathsTable[i].nameBytes))
                                {
                                    matchedPath = encryptedPathsTable[i].fullPath;
                                    break;
                                }
                            }

                            if (matchedPath != null)
                            {
                                decryptPropertyName = matchedPath;
                            }
                            else if (reader.ValueTextEquals(this.encryptionPropertiesNameBytes))
                            {
                                if (!reader.TrySkip())
                                {
                                    isIgnoredBlock = true;
                                }

                                break;
                            }
                        }

                        WritePropertyNameVerbatim(writer, ref reader, arrayPoolManager);
                        break;
                    case JsonTokenType.Comment: // Skipped via reader options
                        break;
                    case JsonTokenType.True:
                        decryptPropertyName = null;
                        writer.WriteBooleanValue(true);
                        break;
                    case JsonTokenType.False:
                        decryptPropertyName = null;
                        writer.WriteBooleanValue(false);
                        break;
                    case JsonTokenType.Null:
                        decryptPropertyName = null;
                        writer.WriteNullValue();
                        break;
                }
            }

            state = reader.CurrentState;

            return reader.BytesConsumed;
        }

        private static bool IsIgnoredValueComplete(JsonTokenType tokenType)
        {
            return tokenType == JsonTokenType.String ||
                tokenType == JsonTokenType.Number ||
                tokenType == JsonTokenType.EndObject ||
                tokenType == JsonTokenType.EndArray ||
                tokenType == JsonTokenType.True ||
                tokenType == JsonTokenType.False ||
                tokenType == JsonTokenType.Null;
        }

        private bool TryTransformDecryptProperty(
            ref Utf8JsonReader reader,
            MdeCryptoOperationAdapter cryptoOperationAdapter,
            Utf8JsonWriter writer,
            ArrayPoolManager arrayPoolManager,
            out Task<MdeCryptoResult> pendingCryptoOperation,
            out TypeMarker typeMarker)
        {
            byte[] cipherTextWithTypeMarker = arrayPoolManager.Rent(reader.ValueSpan.Length);

            // necessary for proper un-escaping
            int initialLength = reader.CopyString(cipherTextWithTypeMarker);

            OperationStatus status = Base64.DecodeFromUtf8InPlace(cipherTextWithTypeMarker.AsSpan(0, initialLength), out int cipherTextLength);
            if (status != OperationStatus.Done)
            {
                throw new InvalidOperationException($"Base64 decoding failed: {status}");
            }

            typeMarker = (TypeMarker)cipherTextWithTypeMarker[0];
            if (!cryptoOperationAdapter.TryDecrypt(
                cipherTextWithTypeMarker,
                cipherTextLength,
                arrayPoolManager,
                out MdeCryptoResult result,
                out pendingCryptoOperation))
            {
                return false;
            }

            WriteDecryptedValue(writer, typeMarker, result.Buffer, result.Length);
            return true;
        }

        private static void WriteDecryptedValue(
            Utf8JsonWriter writer,
            TypeMarker typeMarker,
            byte[] bytes,
            int length)
        {
            ReadOnlySpan<byte> bytesToWrite = bytes.AsSpan(0, length);
            switch (typeMarker)
            {
                case TypeMarker.String:
                    writer.WriteStringValue(bytesToWrite);
                    break;
                case TypeMarker.Long:
                    writer.WriteNumberValue(SqlLongSerializer.Deserialize(bytesToWrite));
                    break;
                case TypeMarker.Double:
                    WriteDoubleValueNewtonsoftStyle(writer, SqlDoubleSerializer.Deserialize(bytesToWrite));
                    break;
                case TypeMarker.Boolean:
                    writer.WriteBooleanValue(SqlBoolSerializer.Deserialize(bytesToWrite));
                    break;
                case TypeMarker.Null: // Produced only if ciphertext was forged or future versions choose to encrypt nulls; current encryptor skips nulls.
                    writer.WriteNullValue();
                    break;
                default:
                    writer.WriteRawValue(bytesToWrite, true);
                    break;
            }
        }

        /// <summary>
        /// Writes a pass-through string while preserving its semantic JSON value.
        /// <see cref="Utf8JsonReader.ValueSpan"/> holds the RAW (still-escaped) token text, which
        /// <see cref="Utf8JsonWriter.WriteStringValue(System.ReadOnlySpan{byte})"/> would escape a
        /// second time. When the value is neither escaped nor split across buffer segments it is
        /// copied through directly; otherwise <see cref="Utf8JsonReader.CopyString(System.Span{byte})"/>
        /// decodes the escapes so the writer re-escapes exactly once. The resulting escape spelling
        /// can differ from the source or Newtonsoft output while decoding to the same value. The
        /// sequence branch is defensive if this helper is later used with a sequence-backed reader.
        /// </summary>
        private static void WriteStringValueVerbatim(Utf8JsonWriter writer, ref Utf8JsonReader reader, ArrayPoolManager arrayPoolManager)
        {
            if (!reader.ValueIsEscaped && !reader.HasValueSequence)
            {
                writer.WriteStringValue(reader.ValueSpan);
                return;
            }

            int maxLength = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
            byte[] buffer = arrayPoolManager.RentScratch(maxLength);
            int length = reader.CopyString(buffer);
            writer.WriteStringValue(buffer.AsSpan(0, length));
        }

        /// <summary>
        /// Writes a pass-through property name while preserving its semantic JSON value.
        /// See <see cref="WriteStringValueVerbatim"/> for the escaping/multi-segment rationale.
        /// </summary>
        private static void WritePropertyNameVerbatim(Utf8JsonWriter writer, ref Utf8JsonReader reader, ArrayPoolManager arrayPoolManager)
        {
            if (!reader.ValueIsEscaped && !reader.HasValueSequence)
            {
                writer.WritePropertyName(reader.ValueSpan);
                return;
            }

            int maxLength = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
            byte[] buffer = arrayPoolManager.RentScratch(maxLength);
            int length = reader.CopyString(buffer);
            writer.WritePropertyName(buffer.AsSpan(0, length));
        }

        /// <summary>
        /// Writes a decrypted <see cref="TypeMarker.Double"/> value matching the textual form the
        /// Newtonsoft decrypt path produces, so both processors emit equivalent output and a
        /// re-encrypt classifies the value identically. Non-finite doubles are emitted as quoted
        /// string literals (Newtonsoft's default <c>FloatFormatHandling.String</c>) and integral
        /// doubles keep an explicit ".0" suffix instead of collapsing to an integer.
        /// </summary>
        private static void WriteDoubleValueNewtonsoftStyle(Utf8JsonWriter writer, double value)
        {
            if (double.IsNaN(value))
            {
                writer.WriteStringValue("NaN");
                return;
            }

            if (double.IsPositiveInfinity(value))
            {
                writer.WriteStringValue("Infinity");
                return;
            }

            if (double.IsNegativeInfinity(value))
            {
                writer.WriteStringValue("-Infinity");
                return;
            }

            string text = value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (text.IndexOf('.') < 0 && text.IndexOf('E') < 0 && text.IndexOf('e') < 0)
            {
                text += ".0";
            }

            writer.WriteRawValue(text, skipInputValidation: true);
        }
    }
}
#endif