//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    internal sealed class EmulatorControlFixture : IAsyncDisposable
    {
        internal const string DatabaseId = "complexdb";
        internal const string ContainerId = "items";
        private readonly InMemoryEmulator host;
        private readonly HttpClient management;
        private readonly List<IDisposable> clients = new List<IDisposable>();
        private readonly CancellationTokenSource cancellation;

        private EmulatorControlFixture(InMemoryEmulator host, TimeSpan timeout)
        {
            this.host = host;
            this.cancellation = new CancellationTokenSource(timeout);
            this.management = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = host.ManagementEndpoint,
                Timeout = TimeSpan.FromSeconds(10),
            };
        }

        internal CancellationToken CancellationToken => this.cancellation.Token;
        internal IReadOnlyDictionary<string, Uri> Regions { get; private set; }

        internal Uri GlobalEndpoint { get; private set; }

        internal static async Task<EmulatorControlFixture> StartAsync(
            string configFile = "emulator-complex-config.json", TimeSpan? timeout = null)
        {
            string executable = Environment.GetEnvironmentVariable(InMemoryEmulator.ExecutableVariable);
            if (string.IsNullOrEmpty(executable))
            {
                Assert.Inconclusive($"Set {InMemoryEmulator.ExecutableVariable} to run the owned in-memory host.");
            }

            InMemoryEmulator host = await InMemoryEmulator.StartAsync(
                executable, Path.Combine(AppContext.BaseDirectory, configFile));
            EmulatorControlFixture fixture = new EmulatorControlFixture(host, timeout ?? TimeSpan.FromSeconds(30));
            try
            {
                JObject capabilities = await fixture.SendAsync(HttpMethod.Get, "capabilities");
                foreach (string action in new[] { "partitionSplit", "partitionMerge", "replicationPauseResume" })
                {
                    Assert.IsTrue(capabilities["managementActions"].Values<string>().Contains(action),
                        $"The pinned host must support {action}.");
                }

                JObject account = await fixture.SendAsync(HttpMethod.Get, "account");
                Assert.AreEqual("single", (string)account["writeMode"]);
                Assert.AreEqual("Session", (string)account["consistency"]);
                using JsonDocument document = JsonDocument.Parse(account.ToString());
                Dictionary<string, Uri> regions = new Dictionary<string, Uri>();
                foreach (JsonElement region in document.RootElement.GetProperty("regions").EnumerateArray())
                {
                    regions.Add(region.GetProperty("name").GetString(),
                        InMemoryEmulator.ReadLoopbackEndpoint(region, "gatewayEndpoint"));
                }

                Assert.IsTrue(regions.ContainsKey("East US") && regions.ContainsKey("West US"));
                Assert.AreEqual(2, regions.Count);
                fixture.Regions = regions;
                fixture.GlobalEndpoint = InMemoryEmulator.ReadLoopbackEndpoint(document.RootElement, "globalEndpoint");
                Assert.AreNotEqual(regions["East US"].Host, regions["West US"].Host,
                    "Regions must advertise distinct hosts; the SDK maps gateway endpoints to regions by host.");
                Assert.IsFalse(regions.Values.Any(region => region.Host == fixture.GlobalEndpoint.Host),
                    "The global endpoint host must differ from every regional host.");
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        internal (CosmosClient Client, ObservingHttpHandler Observer) CreateClient(
            Uri endpoint = null, CosmosClientOptions options = null, bool limitToEndpoint = true)
        {
            endpoint ??= this.host.AccountEndpoint;
            Assert.IsTrue(this.Regions.Values.Contains(endpoint) || endpoint == this.GlobalEndpoint,
                "Clients must stay on owned regional or global endpoints.");
            ObservingHttpHandler observer = new ObservingHttpHandler();
            HttpClient http = new HttpClient(observer);
            this.clients.Add(http);
            options ??= new CosmosClientOptions();
            options.ConnectionMode = ConnectionMode.Gateway;
            options.LimitToEndpoint = limitToEndpoint;
            options.RequestTimeout = TimeSpan.FromSeconds(10);
            options.HttpClientFactory = () => http;
            CosmosClient client = new CosmosClient(endpoint.ToString(), Convert.ToBase64String(new byte[64]), options);
            this.clients.Add(client);
            return (client, observer);
        }

        internal async Task<JObject> SendAsync(
            HttpMethod method, string path, JObject body = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using HttpRequestMessage request = new HttpRequestMessage(method, path);
            if (body != null)
            {
                request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
            }

            using HttpResponseMessage response = await this.management.SendAsync(request, this.CancellationToken);
            string content = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(expected, response.StatusCode, content);
            return JObject.Parse(content);
        }

        internal Task<JObject> AdvanceAsync(string operationId)
        {
            return this.SendAsync(HttpMethod.Post, $"operations/{Uri.EscapeDataString(operationId)}/advance");
        }

        internal async Task<JObject> WaitForSuccessAsync(string operationId)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                JObject operation = await this.SendAsync(HttpMethod.Get, $"operations/{Uri.EscapeDataString(operationId)}");
                string status = (string)operation["status"];
                if (status == "Succeeded")
                {
                    Assert.AreEqual("Succeeded", (string)operation["phase"]);
                    return operation;
                }

                Assert.AreEqual("Running", status, operation.ToString());
                await Task.Delay(10, this.CancellationToken);
            }

            throw new TimeoutException($"The owned host operation {operationId} did not complete.");
        }

        internal Task<JObject> PauseWestAsync()
        {
            return this.SendAsync(HttpMethod.Post, "regions/West%20US/replication/pause");
        }

        internal Task<JObject> ResumeWestAsync()
        {
            return this.SendAsync(HttpMethod.Post, "regions/West%20US/replication/resume");
        }

        internal async Task<JArray> ReadTopologyAsync(string containerId = ContainerId)
        {
            using HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(this.host.AccountEndpoint, $"dbs/{DatabaseId}/colls/{containerId}/pkranges"));
            request.Headers.Add("x-ms-version", "2018-12-31");
            using HttpResponseMessage response = await http.SendAsync(request, this.CancellationToken);
            response.EnsureSuccessStatusCode();
            JObject body = JObject.Parse(await response.Content.ReadAsStringAsync());
            return (JArray)body["PartitionKeyRanges"];
        }

        // Splits the container's only range with a manual midpoint split. The callback runs while the split is
        // in its Preparing and Swapping phases, before the new topology is published.
        internal async Task<(string Parent, string[] Children)> SplitAsync(Func<string, Task> duringPhase = null)
        {
            JArray topology = await this.ReadTopologyAsync();
            Assert.AreEqual(1, topology.Count, "The split helper expects a single-range container.");
            string parent = (string)topology[0]["id"];
            JObject operation = await this.SendAsync(HttpMethod.Post,
                $"databases/{DatabaseId}/containers/{ContainerId}/partitions/{parent}/split",
                new JObject { ["mode"] = "midpoint", ["progressionMode"] = "manual" }, HttpStatusCode.Accepted);
            string operationId = (string)operation["operationId"];
            Assert.AreEqual("Preparing", (string)operation["phase"]);
            if (duringPhase != null)
            {
                await duringPhase("Preparing");
            }

            Assert.AreEqual("Swapping", (string)(await this.AdvanceAsync(operationId))["phase"]);
            if (duringPhase != null)
            {
                await duringPhase("Swapping");
            }

            await this.AdvanceAsync(operationId);
            JObject split = await this.WaitForSuccessAsync(operationId);
            string[] children = split["children"].Select(value => value.ToString()).ToArray();
            Assert.AreEqual(2, children.Distinct().Count());
            CollectionAssert.AreEquivalent(children, (await this.ReadTopologyAsync()).Select(range => (string)range["id"]).ToArray());
            return (parent, children);
        }

        internal async Task<string> MergeAsync(string[] ranges, Func<Task> whileSwapping = null)
        {
            Assert.AreEqual(2, ranges.Distinct().Count(), "The merge helper expects two distinct ranges.");
            JObject operation = await this.SendAsync(HttpMethod.Post,
                $"databases/{DatabaseId}/containers/{ContainerId}/partitions/merge",
                new JObject { ["partitionIds"] = new JArray(ranges.Select(int.Parse)), ["progressionMode"] = "manual" },
                HttpStatusCode.Accepted);
            Assert.AreEqual("Preparing", (string)operation["phase"]);
            string operationId = (string)operation["operationId"];
            Assert.AreEqual("Swapping", (string)(await this.AdvanceAsync(operationId))["phase"]);
            CollectionAssert.AreEquivalent(ranges,
                (await this.ReadTopologyAsync()).Select(range => (string)range["id"]).ToArray());
            if (whileSwapping != null)
            {
                await whileSwapping();
            }

            await this.AdvanceAsync(operationId);
            string mergedId = (await this.WaitForSuccessAsync(operationId))["into"].ToString();
            Assert.IsFalse(ranges.Contains(mergedId), "The merge must publish a new range.");
            CollectionAssert.AreEqual(new[] { mergedId },
                (await this.ReadTopologyAsync()).Select(range => (string)range["id"]).ToArray());
            return mergedId;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                this.cancellation.Cancel();
                for (int index = this.clients.Count - 1; index >= 0; index--)
                {
                    this.clients[index].Dispose();
                }
            }
            finally
            {
                try
                {
                    this.management.Dispose();
                    await this.host.DisposeAsync();
                }
                finally
                {
                    this.cancellation.Dispose();
                }
            }
        }
    }

    internal sealed record ObservedRequest(
        HttpMethod Method, Uri Endpoint, HttpStatusCode Status, int SubStatus, string SessionToken, string ConsistencyLevel,
        IReadOnlyDictionary<string, string> Headers, string ResponseETag = null, string ResponseBody = null,
        string ResponseActivityId = null, string ResponseRetryAfterMs = null)
    {
        internal string Header(string name)
        {
            return this.Headers.TryGetValue(name, out string value) ? value : null;
        }
    }

    internal sealed class ObservingHttpHandler : DelegatingHandler
    {
        private readonly ConcurrentQueue<ObservedRequest> requests = new ConcurrentQueue<ObservedRequest>();
        private readonly ConcurrentQueue<(HttpMethod Method, Uri Endpoint)> sent = new ConcurrentQueue<(HttpMethod, Uri)>();

        internal ObservingHttpHandler() : base(new HttpClientHandler { UseProxy = false })
        {
        }

        internal IReadOnlyList<ObservedRequest> ItemReads(string id)
        {
            return this.Items(id).Where(request => request.Method == HttpMethod.Get).ToArray();
        }

        internal IReadOnlyList<ObservedRequest> Items(string id)
        {
            return this.requests.Where(request => request.Endpoint.AbsolutePath.EndsWith("/docs/" + id)).ToArray();
        }

        internal IReadOnlyList<ObservedRequest> Documents(string containerId)
        {
            return this.requests.Where(request => request.Endpoint.AbsolutePath.Contains("/colls/" + containerId + "/docs")).ToArray();
        }

        // Incremental change feed reads (A-IM set) against a container's document feed.
        internal IReadOnlyList<ObservedRequest> ChangeFeedReads(string containerId)
        {
            return this.Documents(containerId)
                .Where(request => request.Method == HttpMethod.Get && request.Header("A-IM") != null).ToArray();
        }

        // Requests handed to the transport, including ones a hedging winner cancels before they complete.
        internal IReadOnlyList<(HttpMethod Method, Uri Endpoint)> Sent => this.sent.ToArray();

        // Optional test-side gate awaited after a request is recorded as sent and before it reaches the host.
        internal Func<HttpRequestMessage, CancellationToken, Task> BeforeSend { get; set; }

        // Partition key range change feed reads issued by the client's routing map cache.
        internal IReadOnlyList<ObservedRequest> PartitionKeyRangeReads()
        {
            return this.requests.Where(request => request.Endpoint.AbsolutePath.EndsWith("/pkranges")).ToArray();
        }

        internal void Clear()
        {
            while (this.requests.TryDequeue(out _))
            {
            }

            while (this.sent.TryDequeue(out _))
            {
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string session = Header("x-ms-session-token");
            string consistency = Header("x-ms-consistency-level");
            Dictionary<string, string> headers = request.Headers.ToDictionary(
                header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
            this.sent.Enqueue((request.Method, request.RequestUri));
            Func<HttpRequestMessage, CancellationToken, Task> gate = this.BeforeSend;
            if (gate != null)
            {
                await gate(request, cancellationToken);
            }

            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            int subStatus = response.Headers.TryGetValues("x-ms-substatus", out IEnumerable<string> statuses)
                ? int.Parse(statuses.Single(), System.Globalization.CultureInfo.InvariantCulture) : 0;
            string etag = response.Headers.TryGetValues("etag", out IEnumerable<string> etags) ? etags.Single() : null;
            string body = null;
            if (request.RequestUri.AbsolutePath.EndsWith("/pkranges") && response.StatusCode == HttpStatusCode.OK)
            {
                await response.Content.LoadIntoBufferAsync();
                body = await response.Content.ReadAsStringAsync();
            }

            this.requests.Enqueue(new ObservedRequest(
                request.Method, request.RequestUri, response.StatusCode, subStatus, session, consistency, headers, etag, body,
                ResponseHeader("x-ms-activity-id"), ResponseHeader("x-ms-retry-after-ms")));
            return response;

            string Header(string name) => request.Headers.TryGetValues(name, out IEnumerable<string> values)
                ? values.Single() : null;

            string ResponseHeader(string name) => response.Headers.TryGetValues(name, out IEnumerable<string> values)
                ? values.Single() : null;
        }
    }
}
