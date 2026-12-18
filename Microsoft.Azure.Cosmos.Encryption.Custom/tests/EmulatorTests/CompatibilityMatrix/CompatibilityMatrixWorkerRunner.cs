//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json.Linq;

    internal static class CompatibilityMatrixWorkerRunner
    {
        private static readonly TimeSpan WorkerTimeout = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan ProcessTerminationTimeout = TimeSpan.FromSeconds(10);

        internal static IReadOnlyDictionary<string, string> LoadWorkers()
        {
            string manifestPath = Path.Combine(AppContext.BaseDirectory, "CompatMatrix.Workers.txt");
            if (!File.Exists(manifestPath))
            {
                throw new InvalidOperationException($"Compatibility worker manifest was not found: {manifestPath}");
            }

            IReadOnlyDictionary<string, string> workers =
                CompatibilityMatrixWorkerManifest.Parse(File.ReadAllLines(manifestPath));
            foreach (KeyValuePair<string, string> worker in workers)
            {
                if (!File.Exists(worker.Value) ||
                    !File.Exists(Path.ChangeExtension(worker.Value, ".runtimeconfig.json")) ||
                    !File.Exists(Path.ChangeExtension(worker.Value, ".deps.json")))
                {
                    throw new InvalidOperationException(
                        $"{worker.Key} compatibility worker or its dependency files were not found: {worker.Value}");
                }
            }

            return workers;
        }

        internal static void ValidateDependencyClosure(string workerPath, string expectedType, string expectedVersion)
        {
            string depsPath = Path.ChangeExtension(workerPath, ".deps.json");
            JObject dependencies = JObject.Parse(File.ReadAllText(depsPath));
            JObject libraries = dependencies["libraries"] as JObject
                ?? throw new InvalidOperationException($"Worker dependency graph has no libraries section: {depsPath}");
            const string PackagePrefix = "Microsoft.Azure.Cosmos.Encryption.Custom/";
            JProperty library = libraries.Properties().SingleOrDefault(
                property => property.Name.StartsWith(PackagePrefix, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Worker dependency graph does not contain Encryption.Custom: {depsPath}");
            string actualType = library.Value.Value<string>("type");
            if (!string.Equals(actualType, expectedType, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Worker dependency graph loaded Encryption.Custom as {actualType}, expected {expectedType}: {depsPath}");
            }

            if (expectedVersion != null &&
                !string.Equals(library.Name, PackagePrefix + expectedVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Worker dependency graph loaded {library.Name}, expected {PackagePrefix}{expectedVersion}.");
            }
        }

        internal static async Task<IReadOnlyList<CompatibilityMatrixRecord>> RunAsync(
            string workerPath,
            CancellationToken matrixCancellationToken,
            string accountKey,
            Action<string> writeOutput,
            params string[] arguments)
        {
            matrixCancellationToken.ThrowIfCancellationRequested();
            ProcessStartInfo startInfo = CompatibilityMatrixWorkerProcess.CreateStartInfo(workerPath, accountKey, arguments);
            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start compatibility worker: {workerPath}");
            Task<string> standardOutputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> standardErrorTask = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource timeout =
                CancellationTokenSource.CreateLinkedTokenSource(matrixCancellationToken);
            timeout.CancelAfter(WorkerTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                await TerminateProcessAsync(process);
                _ = await standardOutputTask;
                _ = await standardErrorTask;

                throw new TimeoutException(
                    $"Compatibility matrix or worker deadline expired: {Path.GetFileName(workerPath)}");
            }

            string standardOutput = await standardOutputTask;
            string standardError = await standardErrorTask;
            CompatibilityMatrixRecord[] records = standardOutput
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(CompatibilityMatrixProtocol.ParseRecord)
                .ToArray();

            if (!string.IsNullOrWhiteSpace(standardError))
            {
                throw new InvalidOperationException(
                    $"Compatibility worker wrote to stderr: {standardError.Trim()}");
            }

            CompatibilityMatrixRecord[] completions = records
                .Where(record => string.Equals(record.Kind, "completion", StringComparison.Ordinal))
                .ToArray();
            if (completions.Length != 1 || !ReferenceEquals(completions[0], records.LastOrDefault()))
            {
                throw new InvalidOperationException(
                    $"Compatibility worker emitted an invalid completion record.{Environment.NewLine}{standardOutput}");
            }

            if (process.ExitCode != 0 ||
                !string.Equals(completions[0].Status, "pass", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Compatibility worker failed with exit code {process.ExitCode}.{Environment.NewLine}{standardOutput}");
            }

            writeOutput(standardOutput);
            return records;
        }

        private static async Task TerminateProcessAsync(Process process)
        {
            if (process.HasExited)
            {
                return;
            }

            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                return;
            }

            using CancellationTokenSource terminationTimeout = new(ProcessTerminationTimeout);
            try
            {
                await process.WaitForExitAsync(terminationTimeout.Token);
            }
            catch (OperationCanceledException exception)
            {
                throw new TimeoutException(
                    $"Compatibility worker did not terminate within {ProcessTerminationTimeout}.",
                    exception);
            }
        }
    }
}
#endif
