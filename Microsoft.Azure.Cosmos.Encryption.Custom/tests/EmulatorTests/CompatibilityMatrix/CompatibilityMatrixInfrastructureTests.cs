//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Security;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CompatibilityMatrixInfrastructureTests
    {
        private const string ExpectedStreamPayload = @"{
            ""id"":""probe"",
            ""PK"":""compat-matrix"",
            ""Sensitive"":""secret"",
            ""EncEscaped"":""q=\"" b=\\ nl=\n"",
            ""EncAstral"":""\uD83D\uDE00"",
            ""esc\""name\\x"":""named-secret"",
            ""EncObj"":{""a"":null,""b"":1},
            ""EncArr"":[1,null,2],
            ""EncLong"":9007199254740993,
            ""EncIntegralDouble"":5.0,
            ""EncNormalDouble"":1234.5
        }";

        [TestMethod]
        public void ValidateStreamPayload_AcceptsEquivalentJsonWithServiceMetadata()
        {
            string actualJson = ExpectedStreamPayload
                .Insert(1, @"""_etag"":""emulator"",")
                .Replace(@"q=\"" b=\\ nl=\n", @"q=\u0022 b=\u005c nl=\u000a", StringComparison.Ordinal)
                .Replace(@"{""a"":null,""b"":1}", @"{""b"":1,""a"":null}", StringComparison.Ordinal);
            using JsonDocument expected = JsonDocument.Parse(ExpectedStreamPayload);
            using JsonDocument actual = JsonDocument.Parse(actualJson);

            CompatibilityMatrixStreamReadOracle.Validate(actual.RootElement, expected.RootElement);
        }

        [DataTestMethod]
        [DataRow("Sensitive", "\"Sensitive\":\"secret\",", "")]
        [DataRow("EncEscaped", @"q=\"" b=\\ nl=\n", "corrupted")]
        [DataRow("EncAstral", @"\uD83D\uDE00", "corrupted")]
        [DataRow("esc\"name\\x", @"esc\""name\\x", "escName")]
        [DataRow("EncObj", @"{""a"":null,""b"":1}", @"{""b"":1}")]
        [DataRow("EncArr", "[1,null,2]", "[2,null,1]")]
        [DataRow("EncLong", "9007199254740993", "9007199254740992")]
        [DataRow("EncIntegralDouble", "5.0", "5")]
        public void ValidateStreamPayload_RejectsMissingOrChangedFixtureContent(
            string propertyName,
            string original,
            string replacement)
        {
            using JsonDocument expected = JsonDocument.Parse(ExpectedStreamPayload);
            using JsonDocument actual = JsonDocument.Parse(ExpectedStreamPayload.Replace(original, replacement, StringComparison.Ordinal));

            InvalidOperationException exception = Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixStreamReadOracle.Validate(actual.RootElement, expected.RootElement));

            StringAssert.Contains(exception.Message, propertyName);
        }

        [TestMethod]
        public void BuiltWorkerManifest_PinsReleasedPackageAndCurrentProject()
        {
            IReadOnlyDictionary<string, string> workers = CompatibilityMatrixWorkerRunner.LoadWorkers();

            CompatibilityMatrixWorkerRunner.ValidateDependencyClosure(workers["released"], "package", "1.0.0-preview07");
            CompatibilityMatrixWorkerRunner.ValidateDependencyClosure(workers["current"], "project", expectedVersion: null);
        }

        [TestMethod]
        public async Task ValidateReadPages_ResumesFromReturnedTokensIncludingAnEmptyPage()
        {
            List<string> requests = new();
            await CompatibilityMatrixReadOracle.ValidatePagesAsync(
                continuation =>
                {
                    requests.Add(continuation);
                    return Task.FromResult<(IReadOnlyList<string>, string)>(continuation switch
                    {
                        null => (Array.Empty<string>(), "empty"),
                        "empty" => (new[] { "mde", "aead" }, "mixed"),
                        "mixed" => (new[] { "other" }, null),
                        _ => throw new AssertFailedException("A continuation not returned by a page was used."),
                    });
                },
                new[] { "mde", "aead", "other" },
                requiredOnOnePage: new[] { "mde", "aead" },
                requireContinuation: true);

            CollectionAssert.AreEqual(new[] { null, "empty", "mixed" }, requests);
        }

        [DataTestMethod]
        [DataRow("mde", "Unexpected or duplicate")]
        [DataRow("unrelated", "Unexpected or duplicate")]
        [DataRow("", "omitted")]
        [DataRow("aead", "No decrypted page contained")]
        public async Task ValidateReadPages_RejectsIncompleteRepeatedOrSplitResults(string secondPageId, string message)
        {
            InvalidOperationException error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => CompatibilityMatrixReadOracle.ValidatePagesAsync(
                    continuation => Task.FromResult<(IReadOnlyList<string>, string)>(
                        continuation == null
                            ? (new[] { "mde" }, "next")
                            : (secondPageId == "" ? Array.Empty<string>() : new[] { secondPageId }, null)),
                    new[] { "mde", "aead" },
                    requiredOnOnePage: new[] { "mde", "aead" }));
            StringAssert.Contains(error.Message, message);
        }

        [DataTestMethod]
        [DataRow(null, "did not exercise continuation")]
        [DataRow("repeated", "token repeated")]
        public async Task ValidateReadPages_RejectsMissingOrRepeatedContinuation(string token, string message)
        {
            InvalidOperationException error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => CompatibilityMatrixReadOracle.ValidatePagesAsync(
                    continuation => Task.FromResult<(IReadOnlyList<string>, string)>(
                        (continuation == null ? new[] { "mde" } : Array.Empty<string>(), token)),
                    new[] { "mde" },
                    requireContinuation: true));
            StringAssert.Contains(error.Message, message);
        }

        [DataTestMethod]
        [DataRow("Stream", true, false, "feed", "Stream")]
        [DataRow("Stream", false, true, "query", "Newtonsoft")]
        [DataRow("Stream", true, true, "query", "Newtonsoft")]
        [DataRow("Stream", false, false, "query", null)]
        [DataRow("Stream", false, true, "point", null)]
        [DataRow("Stream", false, true, "feed", null)]
        [DataRow("Stream", true, true, "feed", null)]
        [DataRow("Newtonsoft", false, true, "feed", "Newtonsoft")]
        [DataRow("Newtonsoft", true, true, "query", null)]
        public void ValidateReadProcessor_FallbackRequiresFilteredQueryAndNewtonsoftEvidence(
            string requestedProcessor,
            bool observedStream,
            bool observedNewtonsoft,
            string readPath,
            string expectedProcessor)
        {
            List<string> scopes = new() { "EncryptionProcessor.Encrypt.Mde.Newtonsoft" };
            if (observedStream)
            {
                scopes.Add("EncryptionProcessor.Decrypt.Mde.Stream");
            }

            if (observedNewtonsoft)
            {
                scopes.Add("EncryptionProcessor.Decrypt.Mde.Newtonsoft");
            }

            if (expectedProcessor == null)
            {
                Assert.ThrowsException<InvalidOperationException>(
                    () => CompatibilityMatrixReadOracle.ValidateMdeDecryptProcessor(scopes, requestedProcessor, readPath));
            }
            else
            {
                Assert.AreEqual(
                    expectedProcessor,
                    CompatibilityMatrixReadOracle.ValidateMdeDecryptProcessor(scopes, requestedProcessor, readPath));
            }
        }

        [DataTestMethod]
        [DataRow("https://127.0.0.1:8081", "127.0.0.1")]
        [DataRow("https://localhost:8081", "127.0.0.1")]
        [DataRow("https://[::1]:8081", "::1")]
        public void ValidateEndpoint_UsesLiteralLoopback(string endpoint, string host)
        {
            Uri validated = CompatibilityMatrixEndpoint.Validate(endpoint);

            Assert.AreEqual(host, validated.IdnHost);
            Assert.AreEqual(8081, validated.Port);
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow("http://127.0.0.1:8081/")]
        [DataRow("https://192.0.2.1:8081/")]
        [DataRow("https://[2001:db8::1]:8081/")]
        [DataRow("https://example.invalid:8081/")]
        [DataRow("https://127.0.0.1:8081/path")]
        [DataRow("https://127.0.0.1:8081/?query=value")]
        [DataRow("https://127.0.0.1:8081/#fragment")]
        [DataRow("https://user@127.0.0.1:8081/")]
        public void ValidateEndpoint_RejectsAnythingOtherThanLoopbackHttpsOrigin(string endpoint)
        {
            Assert.ThrowsException<ArgumentException>(() => CompatibilityMatrixEndpoint.Validate(endpoint));
        }

        [DataTestMethod]
        [DataRow("https://127.0.0.1:8082/dbs", null)]
        [DataRow("https://127.0.0.2:8081/dbs", null)]
        [DataRow("http://127.0.0.1:8081/dbs", null)]
        [DataRow("https://example.invalid/dbs", null)]
        [DataRow("https://127.0.0.1:8081/dbs", "example.invalid")]
        public async Task EndpointClient_RejectsOtherDestinationsBeforeSending(string destination, string hostHeader)
        {
            using HttpClient client = new(new CompatibilityMatrixEndpoint.LoopbackHandler(
                new Uri("https://127.0.0.1:8081/"),
                new OfflineHttpHandler()));
            using HttpRequestMessage request = new(HttpMethod.Get, destination);
            if (hostHeader != null)
            {
                request.Headers.Host = hostHeader;
            }

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await client.SendAsync(request));
        }

        [TestMethod]
        public async Task EndpointClient_PassesRequestsToConfiguredOrigin()
        {
            using HttpClient client = new(new CompatibilityMatrixEndpoint.LoopbackHandler(
                new Uri("https://127.0.0.1:8081/"),
                new OfflineHttpHandler()));
            using HttpResponseMessage response = await client.GetAsync("https://127.0.0.1:8081/dbs");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [DataTestMethod]
        [DataRow("https://127.0.0.1:8081/dbs", true)]
        [DataRow("https://127.0.0.1:8082/dbs", false)]
        public void EndpointClient_SynchronousSendEnforcesConfiguredOrigin(string destination, bool allowed)
        {
            using HttpClient client = new(new CompatibilityMatrixEndpoint.LoopbackHandler(
                new Uri("https://127.0.0.1:8081/"),
                new OfflineHttpHandler()));
            using HttpRequestMessage request = new(HttpMethod.Get, destination);

            if (allowed)
            {
                using HttpResponseMessage response = client.Send(request);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }
            else
            {
                Assert.ThrowsException<InvalidOperationException>(() => client.Send(request));
            }
        }

        [TestMethod]
        public void EndpointClient_TransportKeepsRequestsAndCertificateExceptionOnConfiguredOrigin()
        {
            using CompatibilityMatrixEndpoint.LoopbackHandler guard =
                CompatibilityMatrixEndpoint.CreateHandler(new Uri("https://localhost:8081/"));
            Assert.IsInstanceOfType(guard.InnerHandler, typeof(HttpClientHandler));
            HttpClientHandler transport = (HttpClientHandler)guard.InnerHandler;
            using HttpRequestMessage allowed = new(HttpMethod.Get, "https://127.0.0.1:8081/dbs");
            using HttpRequestMessage otherOrigin = new(HttpMethod.Get, "https://127.0.0.1:8082/dbs");

            Assert.IsFalse(transport.UseProxy);
            Assert.IsFalse(transport.AllowAutoRedirect);
            Assert.IsNotNull(transport.ServerCertificateCustomValidationCallback);
            Assert.IsTrue(transport.ServerCertificateCustomValidationCallback(
                allowed, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.IsFalse(transport.ServerCertificateCustomValidationCallback(
                otherOrigin, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
        }

        private sealed class OfflineHttpHandler : HttpMessageHandler
        {
            protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return Task.FromResult(this.Send(request, cancellationToken));
            }
        }

        [TestMethod]
        public void ParseRecord_AcceptsObservation()
        {
            CompatibilityMatrixRecord record = CompatibilityMatrixProtocol.ParseRecord(
                "{\"kind\":\"observation\",\"scenarioId\":\"released-write-mde-newtonsoft\",\"status\":\"pass\"}");

            Assert.AreEqual("observation", record.Kind);
            Assert.AreEqual("released-write-mde-newtonsoft", record.ScenarioId);
            Assert.AreEqual("pass", record.Status);
        }

        [DataTestMethod]
        [DataRow("not-json")]
        [DataRow("")]
        [DataRow("null")]
        [DataRow("{\"role\":\"current\"}")]
        public void ParseRecord_RejectsInvalidInput(string line)
        {
            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixProtocol.ParseRecord(line));
        }

        [TestMethod]
        public void ValidateResults_AcceptsCompletePassingScenarioSet()
        {
            const string mde = "released-write-mde-newtonsoft";
            const string aead = "released-write-aead-newtonsoft";

            CompatibilityMatrixResultOracle.Validate(new[] { mde, aead }, new[] { Pass(aead), Pass(mde) });
        }

        [TestMethod]
        public void ValidateResults_RejectsDuplicateScenario()
        {
            IReadOnlyCollection<string> expected = new[] { "released-write-mde-newtonsoft" };
            CompatibilityMatrixRecord[] actual =
            {
                Pass("released-write-mde-newtonsoft"),
                Pass("released-write-mde-newtonsoft"),
            };

            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixResultOracle.Validate(expected, actual));
        }

        [TestMethod]
        public void ValidateResults_RejectsMissingScenario()
        {
            IReadOnlyCollection<string> expected = new[]
            {
                "released-write-mde-newtonsoft",
                "released-write-aead-newtonsoft",
            };

            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixResultOracle.Validate(expected, new[] { Pass("released-write-mde-newtonsoft") }));
        }

        [TestMethod]
        public void ValidateResults_RejectsUnexpectedScenario()
        {
            IReadOnlyCollection<string> expected = new[] { "released-write-mde-newtonsoft" };
            CompatibilityMatrixRecord[] actual =
            {
                Pass("released-write-mde-newtonsoft"),
                Pass("unexpected"),
            };

            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixResultOracle.Validate(expected, actual));
        }

        [TestMethod]
        public void ValidateResults_RejectsNonPassingScenario()
        {
            IReadOnlyCollection<string> expected = new[] { "released-write-mde-newtonsoft" };
            CompatibilityMatrixRecord actual = Pass("released-write-mde-newtonsoft");
            actual.Status = "fail";
            actual.Detail = "ciphertext was plaintext";

            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixResultOracle.Validate(expected, new[] { actual }));
        }

        [TestMethod]
        public void ValidateResults_RequiresProcessorEvidenceForPassingScenario()
        {
            IReadOnlyCollection<string> expected = new[] { "released-write-mde-newtonsoft" };
            CompatibilityMatrixRecord actual = Pass("released-write-mde-newtonsoft");
            actual.ActualProcessor = null;

            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixResultOracle.Validate(expected, new[] { actual }));
        }

        [TestMethod]
        public void ValidateIdentity_RequiresExactReleasedVersionAndCurrentHash()
        {
            CompatibilityMatrixRecord released = Identity("released", "1.0.0-preview07", "released-hash");
            CompatibilityMatrixRecord current = Identity("current", "1.0.0-preview09", "current-hash");

            CompatibilityMatrixIdentityValidator.Validate(released, current, current.AssemblySha256);

            released.PackageVersion = "1.0.0-preview08";
            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixIdentityValidator.Validate(released, current, current.AssemblySha256));

            released.PackageVersion = "1.0.0-preview07";
            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixIdentityValidator.Validate(released, current, "stale-current-hash"));
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void ValidateIdentity_RejectsEitherMatchingBinaryIdentifier(bool sameHash)
        {
            CompatibilityMatrixRecord released = Identity("released", "1.0.0-preview07", "released-hash");
            CompatibilityMatrixRecord current = Identity("current", "1.0.0-preview09", "current-hash");
            if (sameHash)
            {
                current.AssemblySha256 = released.AssemblySha256.ToUpperInvariant();
            }
            else
            {
                current.AssemblyMvid = released.AssemblyMvid.ToUpperInvariant();
            }

            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixIdentityValidator.Validate(released, current, current.AssemblySha256));
        }

        [TestMethod]
        public void ParseWorkerManifest_RequiresOneReleasedAndOneCurrentWorker()
        {
            string[] lines =
            {
                @"Q:\repo\CompatMatrix.Released.csproj|Q:\repo\bin\Debug\net8.0\CompatMatrix.Released.dll",
                @"Q:\repo\CompatMatrix.Current.csproj|Q:\repo\bin\Debug\net8.0\CompatMatrix.Current.dll",
            };

            IReadOnlyDictionary<string, string> workers = CompatibilityMatrixWorkerManifest.Parse(lines);

            Assert.AreEqual(@"Q:\repo\bin\Debug\net8.0\CompatMatrix.Released.dll", workers["released"]);
            Assert.AreEqual(@"Q:\repo\bin\Debug\net8.0\CompatMatrix.Current.dll", workers["current"]);
        }

        [DataTestMethod]
        [DataRow("CompatMatrix.Released.csproj|released.dll", "must contain one released and one current worker")]
        [DataRow("CompatMatrix.Released.csproj|released.dll\nCompatMatrix.Current.csproj|current.dll\nCompatMatrix.Current.csproj|duplicate.dll", "Duplicate current")]
        [DataRow("CompatMatrix.Released.csproj|released.dll\nCompatMatrix.Current.csproj|current.dll\nUnknown.csproj|unknown.dll", "Unknown compatibility worker project")]
        [DataRow("CompatMatrix.Released.csproj|released.dll\nCompatMatrix.Current.csproj|current.dll\nmissing-separator", "Invalid compatibility worker manifest line")]
        public void ParseWorkerManifest_RejectsInvalidEntries(string manifest, string expectedMessage)
        {
            InvalidOperationException error = Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixWorkerManifest.Parse(manifest.Split('\n')));

            StringAssert.Contains(error.Message, expectedMessage);
        }

        [TestMethod]
        public void CreateWorkerStartInfo_PassesAccountKeyOnlyThroughEnvironment()
        {
            const string accountKey = "secret-key";

            ProcessStartInfo startInfo = CompatibilityMatrixWorkerProcess.CreateStartInfo(
                @"Q:\repo\CompatMatrix.Current.dll",
                accountKey,
                new[] { "--action=write", "--database=test" });

            Assert.AreEqual(
                accountKey,
                startInfo.Environment[CompatibilityMatrixWorkerProcess.AccountKeyEnvironmentVariable]);
            Assert.IsFalse(startInfo.ArgumentList.Any(argument => argument.Contains(accountKey)));
        }

        [TestMethod]
        public void CreateWorkerStartInfo_RejectsAccountKeyArgument()
        {
            Assert.ThrowsException<InvalidOperationException>(
                () => CompatibilityMatrixWorkerProcess.CreateStartInfo(
                    @"Q:\repo\CompatMatrix.Current.dll",
                    "secret-key",
                    new[] { "--key=secret-key" }));
        }

        [TestMethod]
        [DoNotParallelize]
        public void CreateWorkerStartInfo_RemovesInheritedAccountKeyForIdentityAction()
        {
            const string variable = CompatibilityMatrixWorkerProcess.AccountKeyEnvironmentVariable;
            string originalValue = Environment.GetEnvironmentVariable(variable);
            Environment.SetEnvironmentVariable(variable, "inherited-test-key");
            try
            {
                ProcessStartInfo startInfo = CompatibilityMatrixWorkerProcess.CreateStartInfo(
                    @"Q:\repo\CompatMatrix.Current.dll",
                    null,
                    new[] { "--action=identity" });

                Assert.IsFalse(startInfo.Environment.ContainsKey(variable));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, originalValue);
            }
        }

        private static CompatibilityMatrixRecord Pass(string scenarioId)
        {
            return new CompatibilityMatrixRecord
            {
                Kind = "observation",
                ScenarioId = scenarioId,
                Status = "pass",
                RequestedProcessor = "Newtonsoft",
                ActualProcessor = "Newtonsoft",
            };
        }

        private static CompatibilityMatrixRecord Identity(string role, string version, string sha256)
        {
            return new CompatibilityMatrixRecord
            {
                Kind = "identity",
                Role = role,
                PackageVersion = version,
                AssemblySha256 = sha256,
                AssemblyMvid = role + "-mvid",
                AssemblyPath = role + ".dll",
            };
        }
    }
}
#endif
