//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Security.Cryptography;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.Utils;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CrossVersionCompatibilityTests
    {
        private const string RunMatrixEnvironmentVariable = "COSMOS_RUN_COMPAT_MATRIX";
        private const string RunBatchEnvironmentVariable = "COSMOS_RUN_COMPAT_BATCH";
        private static readonly TimeSpan MatrixTimeout = TimeSpan.FromMinutes(12);
        private static readonly TimeSpan CleanupTimeout = TimeSpan.FromMinutes(2);

        [TestMethod]
        [TestCategory("Functional")]
        [Timeout(15 * 60 * 1000)]
        public async Task ReleasedPreview07AndCurrentSourceRemainCompatible()
        {
            if (!string.Equals(Environment.GetEnvironmentVariable(RunMatrixEnvironmentVariable), "1", StringComparison.Ordinal))
            {
                Assert.Inconclusive($"Set {RunMatrixEnvironmentVariable}=1 only for a verified, isolated local emulator.");
            }

            (string configuredEndpoint, string key) = TestCommon.GetAccountInfo();
            Uri endpoint = CompatibilityMatrixEndpoint.Validate(configuredEndpoint);
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidOperationException("The compatibility matrix requires the configured emulator account key.");
            }

            using CancellationTokenSource matrixTimeout = new(MatrixTimeout);
            IReadOnlyDictionary<string, string> workers = CompatibilityMatrixWorkerRunner.LoadWorkers();
            CompatibilityMatrixWorkerRunner.ValidateDependencyClosure(workers["released"], "package", "1.0.0-preview07");
            CompatibilityMatrixWorkerRunner.ValidateDependencyClosure(workers["current"], "project", expectedVersion: null);

            Task<IReadOnlyList<CompatibilityMatrixRecord>> RunAsync(string role, string accountKey, params string[] arguments)
            {
                return CompatibilityMatrixWorkerRunner.RunAsync(
                    workers[role], matrixTimeout.Token, accountKey, this.TestContext.WriteLine, arguments);
            }

            CompatibilityMatrixRecord releasedIdentity = GetIdentity(
                await RunAsync("released", null, "--action=identity"), "released");
            CompatibilityMatrixRecord currentIdentity = GetIdentity(
                await RunAsync("current", null, "--action=identity"), "current");
            CompatibilityMatrixIdentityValidator.Validate(
                releasedIdentity,
                currentIdentity,
                GetCurrentSourceAssemblySha256());

            string databaseId = "compat-matrix-" + Guid.NewGuid().ToString("N");
            string[] commonArguments =
            {
                "--endpoint=" + endpoint.AbsoluteUri,
                "--database=" + databaseId,
            };

            DirectoryInfo tokenDirectory = null;
            Exception primaryFailure = null;
            try
            {
                ValidateObservations(
                    await RunAsync(
                        "released",
                        key,
                        commonArguments.Prepend("--action=write").ToArray()),
                    GetWriteScenarios("released"));
                ValidateObservations(
                    await RunAsync(
                        "current",
                        key,
                        commonArguments.Prepend("--action=write").ToArray()),
                    GetWriteScenarios("current"));
                ValidateObservations(
                    await RunAsync(
                        "current",
                        key,
                        commonArguments
                            .Prepend("--writer=released")
                            .Prepend("--action=read")
                            .ToArray()),
                    GetReadScenarios("released", "current"));
                ValidateObservations(
                    await RunAsync(
                        "released",
                        key,
                        commonArguments
                            .Prepend("--writer=current")
                            .Prepend("--action=read")
                            .ToArray()),
                    GetReadScenarios("current", "released"));

                tokenDirectory = Directory.CreateTempSubdirectory("cosmos-compat-change-feed-");
                bool runBatch = string.Equals(Environment.GetEnvironmentVariable(RunBatchEnvironmentVariable), "1", StringComparison.Ordinal);
                if (!runBatch)
                {
                    this.TestContext.WriteLine($"Batch rollback not run. Set {RunBatchEnvironmentVariable}=1 on source with the batch routing change.");
                }

                string[] changeFeedArguments = commonArguments.Concat(new[]
                {
                    "--action=change-feed",
                    "--token-directory=" + tokenDirectory.FullName,
                    "--batch-rollback=" + (runBatch ? "true" : "false"),
                }).ToArray();
                foreach (string stage in new[] { "checkpoint", "resume" })
                {
                    foreach (string role in new[] { "released", "current" })
                    {
                        ValidateObservations(
                            await RunAsync(role, key, changeFeedArguments.Append("--stage=" + stage).ToArray()),
                            GetChangeFeedScenarios(stage, role, runBatch));
                    }
                }
            }
            catch (Exception exception)
            {
                primaryFailure = exception;
                throw;
            }
            finally
            {
                try
                {
                    try
                    {
                        tokenDirectory?.Delete(recursive: true);
                    }
                    finally
                    {
                        await DeleteDatabaseAsync(databaseId, endpoint, key);
                    }
                }
                catch (Exception cleanupException) when (primaryFailure != null)
                {
                    TestContext.WriteLine($"Compatibility cleanup also failed: {cleanupException}");
                }
            }
        }

        public TestContext TestContext { get; set; }

        private static IReadOnlyCollection<string> GetChangeFeedScenarios(string stage, string role, bool runBatch)
        {
            string writer = stage == "checkpoint" ? role : role == "released" ? "current" : "released";
            List<string> scenarios = new()
            {
                $"change-feed:{stage}:{writer}-Newtonsoft",
                $"change-feed:{stage}:{writer}-Stream",
            };
            if (stage == "resume")
            {
                scenarios.Add($"change-feed:push:{writer}->{role}:Newtonsoft");
                if (role == "current")
                {
                    scenarios.Add($"change-feed:push:{writer}->{role}:Stream");
                }
            }

            if (runBatch)
            {
                if (stage == "checkpoint" && role == "current")
                {
                    scenarios.Add("batch-rollback:write:Newtonsoft");
                    scenarios.Add("batch-rollback:write:Stream");
                }
                else if (stage == "resume" && role == "released")
                {
                    scenarios.Add("batch-rollback:read:Newtonsoft:point");
                    scenarios.Add("batch-rollback:read:Newtonsoft:feed");
                    scenarios.Add("batch-rollback:read:Stream:point");
                    scenarios.Add("batch-rollback:read:Stream:feed");
                }
            }

            return scenarios;
        }

        private static void ValidateObservations(
            IReadOnlyList<CompatibilityMatrixRecord> records,
            IReadOnlyCollection<string> expectedScenarios)
        {
            CompatibilityMatrixRecord[] observations = records
                .Where(record => string.Equals(record.Kind, "observation", StringComparison.Ordinal))
                .ToArray();
            CompatibilityMatrixResultOracle.Validate(expectedScenarios, observations);
        }

        private static CompatibilityMatrixRecord GetIdentity(IReadOnlyList<CompatibilityMatrixRecord> records, string role)
        {
            CompatibilityMatrixRecord[] identities = records
                .Where(record => string.Equals(record.Kind, "identity", StringComparison.Ordinal))
                .ToArray();
            if (identities.Length != 1)
            {
                throw new InvalidOperationException(
                    $"{role} compatibility worker emitted {identities.Length} identity records.");
            }

            return identities[0];
        }

        private static IReadOnlyCollection<string> GetWriteScenarios(string writer)
        {
            List<string> scenarios = new()
            {
                $"write:{writer}:MDE:Newtonsoft",
                $"write:{writer}:AEAD:Newtonsoft",
            };
            if (writer == "current")
            {
                scenarios.Insert(1, "write:current:MDE:Stream");
            }

            return scenarios;
        }

        private static IReadOnlyCollection<string> GetReadScenarios(string writer, string reader)
        {
            List<string> scenarios = new();
            IEnumerable<(string Family, string WriteProcessor, string ReadProcessor)> combinations =
                writer == "released"
                    ? new[]
                    {
                        ("MDE", "Newtonsoft", "Newtonsoft"),
                        ("MDE", "Newtonsoft", "Stream"),
                        ("AEAD", "Newtonsoft", "Newtonsoft"),
                    }
                    : new[]
                    {
                        ("MDE", "Newtonsoft", "Newtonsoft"),
                        ("MDE", "Stream", "Newtonsoft"),
                        ("AEAD", "Newtonsoft", "Newtonsoft"),
                    };
            foreach ((string family, string writeProcessor, string readProcessor) in combinations)
            {
                foreach (string path in new[] { "point", "query", "feed" })
                {
                    scenarios.Add(
                        $"read:{writer}->{reader}:{family}:{writeProcessor}->{GetRequestedProcessorLabel(readProcessor)}:{path}");
                }
            }

            return scenarios;
        }

        private static string GetRequestedProcessorLabel(string processor)
        {
            return processor == "Stream" ? "StreamRequested" : processor;
        }

        private static string GetCurrentSourceAssemblySha256()
        {
            string assemblyPath = typeof(EncryptionContainerExtensions).Assembly.Location;
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath)));
        }

        private async Task DeleteDatabaseAsync(string databaseId, Uri endpoint, string key)
        {
            using CosmosClient client = new(
                endpoint.AbsoluteUri,
                key,
                new CosmosClientOptions
                {
                    ConnectionMode = ConnectionMode.Gateway,
                    LimitToEndpoint = true,
                    HttpClientFactory = () => CompatibilityMatrixEndpoint.CreateClient(endpoint),
                });
            using CancellationTokenSource timeout = new(CleanupTimeout);
            try
            {
                using ResponseMessage response = await client
                    .GetDatabase(databaseId)
                    .DeleteStreamAsync(cancellationToken: timeout.Token);
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                {
                    throw new InvalidOperationException(
                        $"Compatibility database cleanup failed with {response.StatusCode}: {response.ErrorMessage}");
                }

                this.TestContext.WriteLine($"Compatibility database cleanup: {databaseId}; status={(int)response.StatusCode}.");
            }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                this.TestContext.WriteLine($"Compatibility database cleanup: {databaseId}; status=404.");
            }
        }
    }
}
#endif
