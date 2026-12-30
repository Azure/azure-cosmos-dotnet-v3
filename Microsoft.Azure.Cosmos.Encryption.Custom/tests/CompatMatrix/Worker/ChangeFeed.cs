//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace CompatMatrix
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Newtonsoft.Json;

    public static partial class Program
    {
        private const string ChangeFeedContainerId = "change-feed-items";
        private const string LeaseContainerId = "change-feed-leases";
        private const string ReleasedRole = "released";
        private const string CurrentRole = "current";
        private const int MaxChangeFeedPages = 32;

        private static readonly string[] CurrentProcessors = { NewtonsoftProcessor, StreamProcessor };

        private static async Task<int> RunChangeFeedAsync(IReadOnlyDictionary<string, string> arguments)
        {
            WorkerSettings settings = WorkerSettings.Create(arguments);
            string stage = GetRequired(arguments, "stage");
            string tokenDirectory = GetRequired(arguments, "token-directory");
            bool runBatch = arguments.GetValueOrDefault("batch-rollback") == "true";
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(165));
            CancellationToken cancellationToken = deadline.Token;
            using CosmosClient client = CreateClient(settings);
            Database database = client.GetDatabase(settings.Database);
            CosmosDataEncryptionKeyProvider provider = await CreateProviderAsync(database, KeyContainerId);
            CosmosEncryptor encryptor = new(provider);

            if (stage == "checkpoint")
            {
                Container items = (await database.CreateContainerIfNotExistsAsync(
                    ChangeFeedContainerId, "/PK", 400, cancellationToken: cancellationToken)).Container;
                Container encrypted = items.WithEncryptor(encryptor);
                foreach (string currentProcessor in CurrentProcessors)
                {
                    await CheckpointChangeFeedAsync(items, encrypted, tokenDirectory, currentProcessor, cancellationToken);
                }

#if COMPAT_CURRENT
                if (runBatch)
                {
                    await WriteBatchRollbackAsync(database.GetContainer(ItemContainerId), encryptor, cancellationToken);
                }
#endif
            }
            else if (stage == "resume")
            {
                string writer = WorkerRole == CurrentRole ? ReleasedRole : CurrentRole;
                Container items = database.GetContainer(ChangeFeedContainerId);
                Container encrypted = items.WithEncryptor(encryptor);
                foreach (string currentProcessor in CurrentProcessors)
                {
                    await ResumeChangeFeedAsync(encrypted, tokenDirectory, writer, currentProcessor, cancellationToken);
                }

                Container leases = (await database.CreateContainerIfNotExistsAsync(
                    LeaseContainerId, "/id", 400, cancellationToken: cancellationToken)).Container;
                foreach (string readProcessor in WorkerRole == CurrentRole ? CurrentProcessors : new[] { NewtonsoftProcessor })
                {
                    await VerifyPushChangeFeedAsync(items, encryptor, leases, writer, readProcessor, cancellationToken);
                }

#if COMPAT_RELEASED
                if (runBatch)
                {
                    await ReadBatchRollbackAsync(database.GetContainer(ItemContainerId), encryptor, cancellationToken);
                }
#endif
            }
            else
            {
                throw new InvalidOperationException($"Unknown change-feed stage: {stage}");
            }

            return 0;
        }

        private static async Task CheckpointChangeFeedAsync(
            Container plain,
            Container encrypted,
            string tokenDirectory,
            string currentProcessor,
            CancellationToken cancellationToken)
        {
            string partition = ChangeFeedPartition(WorkerRole, currentProcessor);
            string processor = WorkerRole == CurrentRole ? currentProcessor : NewtonsoftProcessor;
            string first = partition + "-first";
            await WriteChangeAsync(plain, encrypted, partition, first, processor, cancellationToken);

            string continuation = null;
            List<string> scopes = await CaptureScopesAsync(async () =>
            {
                continuation = await ReadChangeFeedStreamAsync(
                    encrypted,
                    ChangeFeedStartFrom.Beginning(FeedRange.FromPartitionKey(new PartitionKey(partition))),
                    partition,
                    first,
                    processor,
                    cancellationToken);
            });
            string actual = EnsureDecryptProcessorScopes(scopes, MdeFamily, processor, allowNewtonsoftFallback: false);
            if (string.IsNullOrWhiteSpace(continuation))
            {
                throw new CompatibilityOracleException($"No change-feed continuation for {partition}.");
            }

            await File.WriteAllTextAsync(Path.Combine(tokenDirectory, partition), continuation, cancellationToken);
            await WriteChangeAsync(plain, encrypted, partition, partition + "-next", processor, cancellationToken);
            EmitObservation($"change-feed:checkpoint:{partition}", "pass", "saved continuation after first item", processor, actual, scopes);
        }

        private static async Task WriteChangeAsync(
            Container plain,
            Container encrypted,
            string partition,
            string id,
            string processor,
            CancellationToken cancellationToken)
        {
            List<string> scopes = await CaptureScopesAsync(async () =>
            {
                await encrypted.CreateItemAsync(
                    BuildDocument(id, partition),
                    new PartitionKey(partition),
                    CreateEncryptionOptions(WorkerRole, MdeFamily, processor),
                    cancellationToken);
            });
            EnsureProcessorScopes(scopes, MdeFamily, EncryptOperation, processor);
            EnsureRawEncrypted(await ReadRawAsync(plain, id, partition, cancellationToken), MdeFamily);
        }

        private static async Task ResumeChangeFeedAsync(
            Container encrypted,
            string tokenDirectory,
            string writer,
            string currentProcessor,
            CancellationToken cancellationToken)
        {
            string partition = ChangeFeedPartition(writer, currentProcessor);
            string processor = WorkerRole == CurrentRole ? currentProcessor : NewtonsoftProcessor;
            string expected = partition + "-next";
            string continuation = await File.ReadAllTextAsync(Path.Combine(tokenDirectory, partition), cancellationToken);
            ChangeFeedStartFrom start = ChangeFeedStartFrom.ContinuationToken(continuation);
            List<string> typedScopes = await CaptureScopesAsync(async () =>
            {
                using FeedIterator<Doc> iterator = encrypted.GetChangeFeedIterator<Doc>(
                    start, ChangeFeedMode.Incremental, WithProcessor(new ChangeFeedRequestOptions(), processor));
                bool sawExpected = false;
                for (int pageIndex = 0; pageIndex < MaxChangeFeedPages; pageIndex++)
                {
                    FeedResponse<Doc> page = await ReadPageAsync(iterator.ReadNextAsync, partition, cancellationToken);
                    if (page.StatusCode == HttpStatusCode.NotModified)
                    {
                        EnsureSawExpected(sawExpected, expected);
                        return;
                    }

                    foreach (Doc document in page)
                    {
                        EnsureSingleChange(ref sawExpected, expected, document.id);
                        EnsureDocumentMatches(document, expected, partition);
                    }
                }

                throw new CompatibilityOracleException($"Typed change feed for {partition} did not catch up.");
            });
            string typedActual = EnsureDecryptProcessorScopes(typedScopes, MdeFamily, processor, allowNewtonsoftFallback: false);

            List<string> streamScopes = await CaptureScopesAsync(async () =>
            {
                await ReadChangeFeedStreamAsync(
                    encrypted, ChangeFeedStartFrom.ContinuationToken(continuation), partition, expected, processor, cancellationToken);
            });
            string streamActual = EnsureDecryptProcessorScopes(streamScopes, MdeFamily, processor, allowNewtonsoftFallback: false);
            EmitObservation(
                $"change-feed:resume:{partition}",
                "pass",
                "resumed after first item without replay",
                processor,
                $"typed={typedActual},stream={streamActual}",
                typedScopes.Concat(streamScopes).ToList());
        }

        private static async Task<string> ReadChangeFeedStreamAsync(
            Container encrypted,
            ChangeFeedStartFrom start,
            string partition,
            string expected,
            string processor,
            CancellationToken cancellationToken)
        {
            using FeedIterator iterator = encrypted.GetChangeFeedStreamIterator(
                start, ChangeFeedMode.Incremental, WithProcessor(new ChangeFeedRequestOptions(), processor));
            bool sawExpected = false;
            for (int pageIndex = 0; pageIndex < MaxChangeFeedPages; pageIndex++)
            {
                using ResponseMessage page = await ReadPageAsync(iterator.ReadNextAsync, partition, cancellationToken);
                if (page.StatusCode == HttpStatusCode.NotModified)
                {
                    EnsureSawExpected(sawExpected, expected);
                    return page.Headers.ContinuationToken;
                }

                if (!page.IsSuccessStatusCode)
                {
                    throw new CompatibilityOracleException($"Change-feed read for {partition} returned {(int)page.StatusCode}.");
                }

                using JsonDocument payload = await JsonDocument.ParseAsync(page.Content, cancellationToken: cancellationToken);
                foreach (JsonElement document in GetFeedDocuments(payload))
                {
                    EnsureSingleChange(ref sawExpected, expected, document.GetProperty("id").GetString());
                    EnsureChangeFeedDocument(document, expected, partition);
                }
            }

            throw new CompatibilityOracleException($"Stream change feed for {partition} did not catch up.");
        }

        private static async Task<T> ReadPageAsync<T>(
            Func<CancellationToken, Task<T>> read,
            string partition,
            CancellationToken cancellationToken)
        {
            try
            {
                return await read(cancellationToken);
            }
            catch (CosmosException exception)
            {
                // Service errors can include the opaque continuation sent in the request.
                throw new CompatibilityOracleException($"Change-feed read for {partition} returned {(int)exception.StatusCode}.");
            }
        }

        private static void EnsureSingleChange(ref bool sawExpected, string expected, string actual)
        {
            if (sawExpected || !string.Equals(expected, actual, StringComparison.Ordinal))
            {
                throw new CompatibilityOracleException($"Change feed expected only {expected}; received unexpected or repeated {actual}.");
            }

            sawExpected = true;
        }

        private static void EnsureSawExpected(bool sawExpected, string expected)
        {
            if (!sawExpected)
            {
                throw new CompatibilityOracleException($"Change feed caught up without delivering {expected}.");
            }
        }

        private static string ChangeFeedPartition(string writer, string currentProcessor) => $"{writer}-{currentProcessor}";

        private static JsonElement.ArrayEnumerator GetFeedDocuments(JsonDocument payload)
        {
            if (!payload.RootElement.TryGetProperty("Documents", out JsonElement documents) ||
                documents.ValueKind != JsonValueKind.Array)
            {
                throw new CompatibilityOracleException("Decrypted feed response did not contain a Documents array.");
            }

            return documents.EnumerateArray();
        }

        private static void EnsureChangeFeedDocument(JsonElement document, string id, string partition)
        {
            EnsureDecryptedJsonFidelity(document, id, partition);
            EnsureDocumentMatches(JsonConvert.DeserializeObject<Doc>(document.GetRawText()), id, partition);
        }

        private static async Task VerifyPushChangeFeedAsync(
            Container plain,
            CosmosEncryptor encryptor,
            Container leases,
            string writer,
            string processor,
            CancellationToken cancellationToken)
        {
            Container encrypted = plain.WithEncryptor(encryptor);
#if COMPAT_CURRENT
            if (processor == StreamProcessor)
            {
                encrypted.UseStreamingJsonProcessingByDefault();
            }
#endif
            Dictionary<string, string> expected = CurrentProcessors
                .Select(p => ChangeFeedPartition(writer, p))
                .SelectMany(partition => new[] { (Id: partition + "-first", Partition: partition), (Id: partition + "-next", Partition: partition) })
                .ToDictionary(item => item.Id, item => item.Partition, StringComparer.Ordinal);
            HashSet<string> received = new(StringComparer.Ordinal);
            TaskCompletionSource<bool> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string scenarioId = $"change-feed:push:{writer}->{WorkerRole}:{processor}";
            ChangeFeedProcessor push = encrypted.GetChangeFeedProcessorBuilder(
                processorName: $"compat-{WorkerRole}-{processor}",
                onChangesDelegate: async (ChangeFeedProcessorContext context, Stream changes, CancellationToken callbackToken) =>
                {
                    try
                    {
                        using (changes)
                        using (JsonDocument payload = await JsonDocument.ParseAsync(changes, cancellationToken: callbackToken))
                        {
                            foreach (JsonElement document in GetFeedDocuments(payload))
                            {
                                string id = document.GetProperty("id").GetString();
                                if (expected.TryGetValue(id, out string partition))
                                {
                                    EnsureChangeFeedDocument(document, id, partition);
                                    lock (received)
                                    {
                                        received.Add(id);
                                    }
                                }
                            }
                        }

                        lock (received)
                        {
                            if (received.Count == expected.Count)
                            {
                                completed.TrySetResult(true);
                            }
                        }
                    }
                    catch (Exception exception)
                    {
                        completed.TrySetException(exception);
                        throw;
                    }
                })
                .WithInstanceName("compat")
                .WithLeaseContainer(leases)
                .WithStartTime(DateTime.UnixEpoch)
                .WithPollInterval(TimeSpan.FromSeconds(1))
                .WithErrorNotification((lease, exception) =>
                {
                    completed.TrySetException(exception);
                    return Task.CompletedTask;
                })
                .Build();

            List<string> scopes = await CaptureScopesAsync(async () =>
            {
                await push.StartAsync();
                try
                {
                    await completed.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
                }
                catch (TimeoutException)
                {
                    lock (received)
                    {
                        throw new CompatibilityOracleException(
                            $"{scenarioId} did not deliver: {string.Join(", ", expected.Keys.Except(received))}.");
                    }
                }
                finally
                {
                    await push.StopAsync();
                }
            });
            string actual = EnsureDecryptProcessorScopes(scopes, MdeFamily, processor, allowNewtonsoftFallback: false);
            EmitObservation(scenarioId, "pass", "processor delivered expected decrypted peer items", processor, actual, scopes);
        }

        private static string BatchDocumentId(string processor) => $"current-batch-{processor}";

#if COMPAT_CURRENT
        private static async Task WriteBatchRollbackAsync(Container plain, CosmosEncryptor encryptor, CancellationToken cancellationToken)
        {
            Container encrypted = plain.WithEncryptor(encryptor);
            TransactionalBatch batch = encrypted.CreateTransactionalBatch(new PartitionKey(PartitionKeyValue));
            foreach (string processor in CurrentProcessors)
            {
                batch.CreateItem(
                    BuildDocument(BatchDocumentId(processor)),
                    new EncryptionTransactionalBatchItemRequestOptions
                    {
                        EncryptionOptions = CreateEncryptionOptions(CurrentRole, MdeFamily, processor).EncryptionOptions,
                        Properties = new Dictionary<string, object> { [StreamPropertyName] = processor },
                    });
            }

            List<string> scopes = await CaptureScopesAsync(async () =>
            {
                using TransactionalBatchResponse response = await batch.ExecuteAsync(cancellationToken);
                if (!response.IsSuccessStatusCode ||
                    response.Count != CurrentProcessors.Length ||
                    response.Any(result => !result.IsSuccessStatusCode))
                {
                    throw new CompatibilityOracleException($"Batch fixture creation failed: {response.StatusCode}.");
                }
            });
            // The async batch executes queued writes in order. Match the precise write sequence, not just the presence of both modes.
            const string prefix = "EncryptionProcessor.Encrypt.Mde.";
            string[] actual = scopes.Where(scope => scope.StartsWith(prefix, StringComparison.Ordinal))
                .Select(scope => scope[prefix.Length..]).ToArray();
            if (!actual.SequenceEqual(CurrentProcessors, StringComparer.Ordinal))
            {
                throw new CompatibilityOracleException($"Unexpected ordered batch write processors: {string.Join(", ", actual)}.");
            }

            foreach (string processor in CurrentProcessors)
            {
                EnsureRawEncrypted(await ReadRawAsync(plain, BatchDocumentId(processor), cancellationToken: cancellationToken), MdeFamily);
                EmitObservation($"batch-rollback:write:{processor}", "pass", "batch created encrypted item", processor, processor, scopes);
            }
        }
#else
        private static async Task ReadBatchRollbackAsync(Container plain, CosmosEncryptor encryptor, CancellationToken cancellationToken)
        {
            Container encrypted = plain.WithEncryptor(encryptor);
            foreach (string processor in CurrentProcessors)
            {
                string id = BatchDocumentId(processor);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (string path in new[] { "point", "feed" })
                {
                    EnsureDocumentMatches(await ReadDocumentAsync(encrypted, id, path, NewtonsoftProcessor, cancellationToken), id);
                    await EnsureDecryptedJsonFidelityAsync(encrypted, id, path, NewtonsoftProcessor, cancellationToken);
                    EmitObservation($"batch-rollback:read:{processor}:{path}", "pass",
                        "preview07 decrypted current batch item", NewtonsoftProcessor, NewtonsoftProcessor, null);
                }
            }
        }
#endif
    }
}
