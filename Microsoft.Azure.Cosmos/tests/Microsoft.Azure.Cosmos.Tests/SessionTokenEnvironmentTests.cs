//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class SessionTokenEnvironmentTests
    {
        [TestMethod]
        [Timeout(120000)]
        public async Task FalseProgressMergeDisabled_EnvironmentReadAtTypeInitialization()
        {
            const string variable = "AZURE_COSMOS_SESSION_TOKEN_FALSE_PROGRESS_MERGE_DISABLED";
            const string childMarker = "COSMOS_UNIT_GAP_SESSION_CHILD";
            if (Environment.GetEnvironmentVariable(childMarker) == "1")
            {
                Assert.IsTrue(VectorSessionToken.TryCreate("1#100#1=20", out ISessionToken older));
                Assert.IsTrue(VectorSessionToken.TryCreate("2#90#1=20", out ISessionToken newer));
                string expected = Environment.GetEnvironmentVariable(variable) == "true" ? "2#100#1=20" : "2#90#1=20";
                Assert.AreEqual(expected, older.Merge(newer).ConvertToString());
                Assert.AreEqual(expected, newer.Merge(older).ConvertToString());
                return;
            }

            foreach (string value in new[] { "true", "false", null })
            {
                await RunInFreshProcessAsync(
                    "Microsoft.Azure.Cosmos.Tests.SessionTokenEnvironmentTests.FalseProgressMergeDisabled_EnvironmentReadAtTypeInitialization",
                    new Dictionary<string, string> { { variable, value } });
            }
        }

        internal static async Task RunInFreshProcessAsync(string testName, Dictionary<string, string> environment)
        {
            string dotnet = Path.GetFullPath(Path.Combine(
                RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet"));
            ProcessStartInfo start = new ProcessStartInfo(dotnet)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add("vstest");
            start.ArgumentList.Add(typeof(SessionTokenEnvironmentTests).Assembly.Location);
            start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" + testName);
            start.Environment["COSMOS_UNIT_GAP_SESSION_CHILD"] = "1";
            foreach (KeyValuePair<string, string> entry in environment)
            {
                if (entry.Value == null)
                {
                    start.Environment.Remove(entry.Key);
                }
                else
                {
                    start.Environment[entry.Key] = entry.Value;
                }
            }

            using Process child = Process.Start(start);
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> error = child.StandardError.ReadToEndAsync();
            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                child.Kill(entireProcessTree: true);
                throw;
            }

            Assert.AreEqual(0, child.ExitCode, $"{testName}\n{await output}\n{await error}");
            StringAssert.Contains(await output, "Passed:");
        }
    }
}
