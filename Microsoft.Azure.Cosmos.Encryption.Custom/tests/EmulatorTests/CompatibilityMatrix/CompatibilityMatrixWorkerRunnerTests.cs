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
    using System.IO.Pipes;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CompatibilityMatrixWorkerRunnerTests
    {
        private static readonly string TestChildPath =
            Path.Combine(AppContext.BaseDirectory, "CompatMatrix.RunnerTestChild.dll");

        [TestMethod]
        public async Task RunAsync_ReturnsObservationsAndFinalCompletion()
        {
            List<string> output = new();
            IReadOnlyList<CompatibilityMatrixRecord> records = await CompatibilityMatrixWorkerRunner.RunAsync(
                TestChildPath, CancellationToken.None, null, output.Add, "success");

            CollectionAssert.AreEqual(new[] { "observation", "completion" }, records.Select(record => record.Kind).ToArray());
            Assert.AreEqual("synthetic", records[0].ScenarioId);
            Assert.AreEqual("pass", records[1].Status);
            Assert.AreEqual(1, output.Count);
            StringAssert.Contains(output[0], "\"scenarioId\":\"synthetic\"");
        }

        [DataTestMethod]
        [DataRow("stderr", "wrote to stderr: synthetic diagnostic")]
        [DataRow("nonzero", "exit code 7")]
        [DataRow("missing-completion", "invalid completion record")]
        [DataRow("misplaced-completion", "invalid completion record")]
        [DataRow("duplicate-completion", "invalid completion record")]
        public async Task RunAsync_RejectsInvalidChildOutput(string action, string message)
        {
            List<string> output = new();
            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => CompatibilityMatrixWorkerRunner.RunAsync(
                    TestChildPath, CancellationToken.None, null, output.Add, action));

            StringAssert.Contains(exception.Message, message);
            Assert.AreEqual(0, output.Count);
        }

        [TestMethod]
        public async Task RunAsync_CancellationTerminatesRunningChild()
        {
            string pipeName = "CosmosCompatRunner-" + Guid.NewGuid().ToString("N");
            using NamedPipeServerStream ready = new(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using CancellationTokenSource startup = new(TimeSpan.FromSeconds(30));
            using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            Task<IReadOnlyList<CompatibilityMatrixRecord>> run = CompatibilityMatrixWorkerRunner.RunAsync(
                TestChildPath, cancel.Token, null, _ => { }, "block", pipeName);

            await ready.WaitForConnectionAsync(startup.Token);
            using StreamReader reader = new(ready);
            string processId = await reader.ReadLineAsync(startup.Token);
            Assert.IsTrue(int.TryParse(processId, out int pid), $"Invalid child process ID: {processId}");
            using Process child = Process.GetProcessById(pid);

            try
            {
                cancel.Cancel();
                TimeoutException exception = await Assert.ThrowsExceptionAsync<TimeoutException>(
                    () => run.WaitAsync(TimeSpan.FromSeconds(15)));
                StringAssert.Contains(exception.Message, "matrix or worker deadline expired");
                Assert.IsTrue(child.HasExited, "The runner returned before its child exited.");
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
    }
}
#endif
