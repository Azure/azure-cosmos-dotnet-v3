//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.EmulatorTests.Query
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using PartitionKey = Microsoft.Azure.Cosmos.PartitionKey;
    using TestCommon = Microsoft.Azure.Cosmos.SDK.EmulatorTests.TestCommon;

    internal sealed class QueryRoutingTestSupport : IDisposable
    {
        internal const string ModeVariable = "AZURE_COSMOS_QUERY_ROUTING_TEST_MODE";
        internal const string RequiredVariable = "AZURE_COSMOS_QUERY_ROUTING_REQUIRED";
        internal static readonly string[] Profiles = { "V1_EPK_OFF", "V1_EPK_ON", "V2_EPK_OFF", "V2_EPK_ON" };
        internal static readonly string[] ContainerNames = { "HashV1", "HashV2", "HPK" };

        private readonly string originalThinClient;
        private readonly string originalBypass;
        private readonly CaptureHandler capture;

        private QueryRoutingTestSupport(string connectionString, string endpoint, string key, int transport, bool gatewayPlan, bool emulator)
        {
            this.originalThinClient = Environment.GetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled);
            this.originalBypass = Environment.GetEnvironmentVariable(ConfigurationManager.BypassQueryParsing);
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, transport == 2 ? "true" : "false");
            Environment.SetEnvironmentVariable(ConfigurationManager.BypassQueryParsing, gatewayPlan ? "true" : "false");
            this.capture = new CaptureHandler(emulator);
            try
            {
                CosmosClientOptions options = new CosmosClientOptions
                {
                    ConnectionMode = transport == 0 ? ConnectionMode.Direct : ConnectionMode.Gateway,
                    HttpClientFactory = () => new HttpClient(this.capture, disposeHandler: false),
                    MaxRetryAttemptsOnRateLimitedRequests = 0,
                    ConsistencyLevel = Cosmos.ConsistencyLevel.Session,
                };
                this.Client = emulator
                    ? new CosmosClient(endpoint, key, options)
                    : new CosmosClient(connectionString, options);
                this.Transport = transport;
                this.GatewayPlan = gatewayPlan;
            }
            catch
            {
                this.Dispose();
                throw;
            }
        }

        internal CosmosClient Client { get; }

        internal int Transport { get; }
        internal bool GatewayPlan { get; }

        internal static void RequireMode(string mode)
        {
            if (Environment.GetEnvironmentVariable(ModeVariable) != mode)
            {
                string message = $"Opt in with {ModeVariable}={mode}. These tests must not use a generic account fixture.";
                if (Environment.GetEnvironmentVariable(RequiredVariable) == "true")
                {
                    Assert.Fail(message);
                }

                Assert.Inconclusive(message);
            }
        }

        internal static QueryRoutingTestSupport Live(string profile, int transport, bool gatewayPlan = false)
        {
            RequireMode("live");
            Assert.IsTrue(Profiles.Contains(profile), "Unknown live account role.");
            Assert.IsTrue(transport != 2 || profile.StartsWith("V2_", StringComparison.Ordinal), "V2 requires a V2-capable profile.");
            string variable = $"AZURE_COSMOS_QUERY_ROUTING_{profile}_CONNECTION_STRING";
            string connectionString = Environment.GetEnvironmentVariable(variable);
            Assert.IsFalse(string.IsNullOrWhiteSpace(connectionString), $"Missing required variable {variable}.");
            using (CosmosClient configuration = new CosmosClient(connectionString))
            {
                Assert.IsTrue(configuration.Endpoint.Scheme == Uri.UriSchemeHttps && !configuration.Endpoint.IsLoopback,
                    "Live qualification requires a non-loopback HTTPS account.");
            }

            return new QueryRoutingTestSupport(connectionString, null, null, transport, gatewayPlan, emulator: false);
        }

        internal static QueryRoutingTestSupport Emulator(bool computeGateway, int transport, bool gatewayPlan = false)
        {
            RequireMode("emulator");
            (string endpoint, string key) = TestCommon.GetAccountInfo();
            if (computeGateway)
            {
                endpoint = Utils.ConfigurationManager.AppSettings["ComputeGatewayEndpoint"];
            }

            Uri uri = new Uri(endpoint);
            Assert.IsTrue(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttps, "Emulator fixtures may only create resources on loopback HTTPS.");
            Assert.IsTrue(transport == 0 || transport == 1, "The Windows emulator matrix uses Direct and Gateway V1.");
            return new QueryRoutingTestSupport(null, endpoint, key, transport, gatewayPlan, emulator: true);
        }

        internal async Task WarmUpAsync(Container container)
        {
            await container.ReadContainerAsync();
            if (this.Transport == 2)
            {
                await this.Client.DocumentClient.GlobalEndpointManager.RunThinClientProbeCycleAsync();
            }
        }

        internal async Task<string> ValidateLiveFixtureAsync(Container container, string shape)
        {
            ContainerResponse response = await container.ReadContainerAsync(new ContainerRequestOptions { PopulateQuotaInfo = true });
            ContainerProperties properties = response.Resource;
            string fixtureContext = $"Fixture={shape} ActivityId={response.ActivityId}{Environment.NewLine}{response.Diagnostics}";
            Assert.AreEqual("100", response.Headers[HttpConstants.HttpHeaders.CollectionIndexTransformationProgress],
                $"A transforming or unqualified index invalidates RU calibration. {fixtureContext}");
            Assert.AreEqual(shape == "HPK" ? 2 : 1, properties.PartitionKey.Paths.Count, fixtureContext);
            Assert.AreEqual("/tenantId", properties.PartitionKey.Paths[0], fixtureContext);
            Assert.AreEqual(shape == "HPK" ? PartitionKind.MultiHash : PartitionKind.Hash, properties.PartitionKey.Kind, fixtureContext);
            if (shape != "HashV1")
            {
                Assert.AreEqual(Documents.PartitionKeyDefinitionVersion.V2, properties.PartitionKey.Version, fixtureContext);
            }

            IReadOnlyList<FeedRange> ranges = await container.GetFeedRangesAsync();
            Assert.IsTrue(ranges.Count >= 3, $"The prepared fixture needs at least three physical partitions. {fixtureContext}");
            string[] boundaries = ranges.Cast<FeedRangeEpk>()
                .OrderBy(range => range.Range.Min, StringComparer.Ordinal)
                .Select(range => range.Range.ToString()).ToArray();
            if (shape == "HPK")
            {
                Assert.AreEqual("/id", properties.PartitionKey.Paths[1], fixtureContext);
                Documents.Routing.Range<string> prefix = new PartitionKeyBuilder().Add("abc").Build()
                    .InternalKey.GetEPKRangeForPrefixPartitionKey(properties.PartitionKey);
                Assert.IsTrue(ranges.Cast<FeedRangeEpk>().Count(range =>
                    Documents.Routing.Range<string>.CheckOverlapping(prefix, range.Range)) > 1,
                    $"The abc prefix must span multiple physical partitions. {fixtureContext}");
            }

            string fingerprint = JsonConvert.SerializeObject(new
            {
                properties.PartitionKey,
                properties.IndexingPolicy,
                Boundaries = boundaries,
            });
            string actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)));
            string expected = shape switch
            {
                "HashV1" => "283A53D798D44CCDAACCAF67BE6687B7D34DD9BBAED66AFB20E6401BE12F9CBC",
                "HashV2" => "F038CCA667EA9902BBB68962F0ECA29D5E6F9DDD4BBB3E50114A95AE591DB3F2",
                "HPK" => "75180AADD2073057E58BFBB72AD00D590EECFBEE61077B6CC83D09F5A63E7814",
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };
            Assert.AreEqual(expected, actual, $"The calibrated partition/index/topology fixture changed; do not move RU limits automatically. {fixtureContext}");
            return actual;
        }

        internal async Task<QueryResult> QueryAsync(
            Container container,
            string sql,
            PartitionKey? partitionKey = null,
            FeedRange feedRange = null,
            int pageSize = 128,
            bool resumeEachPage = false,
            string scenario = null,
            bool logDiagnostics = false)
        {
            int firstCapture = this.capture.Requests.Count;
            List<JToken> values = new List<JToken>();
            double charge = 0;
            long retrieved = 0;
            int pages = 0;
            bool directObserved = false;
            bool plannerObserved = false;
            bool metricsAvailable = true;
            List<string> serverMetrics = new List<string>();
            HashSet<string> indexMetrics = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> activityIds = new HashSet<string>(StringComparer.Ordinal);
            List<string> pageDiagnostics = new List<string>();
            string queryContext = $"scenario={scenario ?? "unspecified"} transport={this.Transport} gatewayPlan={this.GatewayPlan} SQL={sql} PK={partitionKey?.ToString() ?? "<none>"} FeedRange={feedRange?.ToString() ?? "<none>"}";
            Console.WriteLine($"QUERY_START {DateTime.UtcNow:O} {queryContext}");
            string continuation = null;
            Stopwatch timer = Stopwatch.StartNew();
            QueryRequestOptions options = new QueryRequestOptions
            {
                PartitionKey = partitionKey,
                MaxConcurrency = 1,
                MaxItemCount = pageSize,
                EnableOptimisticDirectExecution = false,
                EnableDistributedQueryGatewayMode = false,
                PopulateIndexMetrics = true,
                EnableScanInQuery = true,
            };
            do
            {
                using FeedIterator<JToken> iterator = feedRange == null
                    ? container.GetItemQueryIterator<JToken>(new QueryDefinition(sql), continuation, options)
                    : container.GetItemQueryIterator<JToken>(feedRange, new QueryDefinition(sql), continuation, options);
                do
                {
                    FeedResponse<JToken> page;
                    try
                    {
                        page = await iterator.ReadNextAsync();
                    }
                    catch (CosmosException exception)
                    {
                        Console.WriteLine($"QUERY_EXCEPTION {queryContext} ActivityId={exception.ActivityId} StatusCode={exception.StatusCode} SubStatusCode={exception.SubStatusCode}{Environment.NewLine}{exception.Diagnostics}");
                        throw;
                    }

                    string diagnosticsText = page.Diagnostics.ToString();
                    ITrace trace = ((CosmosTraceDiagnostics)page.Diagnostics).Value;
                    if (!string.IsNullOrEmpty(page.ActivityId))
                    {
                        activityIds.Add(page.ActivityId);
                    }
                    activityIds.UnionWith(GetActivityIds(trace));
                    pageDiagnostics.Add(diagnosticsText);
                    if (logDiagnostics)
                    {
                        Console.WriteLine($"QUERY_DIAGNOSTICS {queryContext}{Environment.NewLine}{diagnosticsText}");
                    }
                    string pageContext = $"{queryContext} page={pages + 1} ActivityIds=[{string.Join(",", activityIds)}]";
                    Console.WriteLine($"QUERY_PAGE {DateTime.UtcNow:O} {pageContext} RU={page.RequestCharge.ToString(CultureInfo.InvariantCulture)} failedRequests={page.Diagnostics.GetFailedRequestCount()}");
                    Assert.AreEqual(0, page.Diagnostics.GetFailedRequestCount(),
                        $"Failed internal requests invalidate clean routing qualification. {pageContext}{Environment.NewLine}{diagnosticsText}");
                    values.AddRange(page);
                    charge += page.RequestCharge;
                    ServerSideCumulativeMetrics metrics = page.Diagnostics.GetQueryMetrics();
                    if (metrics == null)
                    {
                        metricsAvailable = false;
                    }
                    else
                    {
                        retrieved += metrics.CumulativeMetrics.RetrievedDocumentCount;
                        serverMetrics.Add(JsonConvert.SerializeObject(metrics));
                    }

                    if (!string.IsNullOrEmpty(page.IndexMetrics))
                    {
                        indexMetrics.Add(page.IndexMetrics);
                    }
                    pages++;
                    Assert.IsTrue(pages <= 256, $"The bounded routing scenario failed to drain. {pageContext}{Environment.NewLine}{diagnosticsText}");
                    continuation = page.ContinuationToken;
                    plannerObserved |= EnumerateTraces(trace).Any(current =>
                        current.Name == (this.GatewayPlan ? "Gateway QueryPlan" : "Service Interop Query Plan"));
                    directObserved |= EnumerateTraces(trace).SelectMany(current => current.Data.Values)
                        .OfType<ClientSideRequestStatisticsTraceDatum>()
                        .Any(statistics => statistics.StoreResponseStatisticsList.Count > 0);
                    if (resumeEachPage)
                    {
                        break;
                    }
                }
                while (iterator.HasMoreResults);
            }
            while (continuation != null);

            timer.Stop();
            WireRequest[] captures = this.capture.Requests.Skip(firstCapture).ToArray();
            WireRequest[] requests = captures.Where(request => request.IsQuery).ToArray();
            foreach (WireRequest request in requests)
            {
                if (!string.IsNullOrEmpty(request.ActivityId))
                {
                    activityIds.Add(request.ActivityId);
                }
                if (!string.IsNullOrEmpty(request.ResponseActivityId))
                {
                    activityIds.Add(request.ResponseActivityId);
                }
                if (!string.IsNullOrEmpty(request.ProxyRequestActivityId))
                {
                    activityIds.Add(request.ProxyRequestActivityId);
                }
                if (!string.IsNullOrEmpty(request.ProxyResponseActivityId))
                {
                    activityIds.Add(request.ProxyResponseActivityId);
                }
                Console.WriteLine($"QUERY_WIRE {queryContext} {request.ToDiagnosticString()}");
            }
            string failureContext = $"{queryContext} ActivityIds=[{string.Join(",", activityIds)}]{Environment.NewLine}{string.Join(Environment.NewLine, pageDiagnostics)}";
            if (this.Transport == 0)
            {
                Assert.IsTrue(directObserved, $"The requested Direct data transport was not observed. {failureContext}");
            }
            else
            {
                Assert.IsTrue(requests.Length > 0, $"No data-query request was observed. {failureContext}");
                Assert.IsTrue(requests.All(request => request.Proxy == (this.Transport == 2)),
                    $"Actual data transport differs from the requested transport; fallback is not V2 coverage. {failureContext}");
                Assert.IsTrue(requests.All(request => request.Status == HttpStatusCode.OK), $"A retried/failed request invalidates RU qualification. {failureContext}");
            }

            return new QueryResult(values, charge, retrieved, pages, timer.Elapsed, requests)
            {
                PlannerObserved = plannerObserved,
                PlanningCharge = SumKnownCharges(captures.Where(request => request.IsQueryPlan)),
                MetadataCharge = SumKnownCharges(captures.Where(request => !request.IsQueryPlan && !request.IsQuery)),
                MetricsAvailable = metricsAvailable,
                ServerMetrics = serverMetrics,
                IndexMetrics = indexMetrics,
                ActivityIds = activityIds.ToArray(),
                FailureContext = failureContext,
            };
        }

        internal static IReadOnlyCollection<string> GetActivityIds(ITrace trace)
        {
            if (trace is Microsoft.Azure.Cosmos.Tracing.Trace concreteTrace)
            {
                concreteTrace.SetWalkingStateRecursively();
            }

            HashSet<string> activityIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (object datum in EnumerateTraces(trace).SelectMany(current => current.Data.Values))
            {
                switch (datum)
                {
                    case PointOperationStatisticsTraceDatum point:
                        AddActivityId(point.ActivityId);
                        break;
                    case ClientSideRequestStatisticsTraceDatum statistics:
                        foreach (ClientSideRequestStatisticsTraceDatum.StoreResponseStatistics response in statistics.StoreResponseStatisticsList)
                        {
                            AddActivityId(response.StoreResult?.ActivityId);
                        }
                        foreach (ClientSideRequestStatisticsTraceDatum.HttpResponseStatistics response in statistics.HttpResponseStatisticsList)
                        {
                            AddActivityId(response.ActivityId);
                        }
                        break;
                }
            }
            return activityIds;

            void AddActivityId(string value)
            {
                if (Guid.TryParse(value, out Guid activityId))
                {
                    activityIds.Add(activityId.ToString());
                }
            }
        }

        private static IEnumerable<ITrace> EnumerateTraces(ITrace trace)
        {
            yield return trace;
            foreach (ITrace child in trace.Children)
            {
                foreach (ITrace descendant in EnumerateTraces(child))
                {
                    yield return descendant;
                }
            }
        }

        private static double? SumKnownCharges(IEnumerable<WireRequest> requests)
        {
            double charge = 0;
            foreach (WireRequest request in requests)
            {
                if (!request.Charge.HasValue)
                {
                    return null;
                }

                charge += request.Charge.Value;
            }

            return charge;
        }

        public void Dispose()
        {
            this.Client?.Dispose();
            this.capture?.Dispose();
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, this.originalThinClient);
            Environment.SetEnvironmentVariable(ConfigurationManager.BypassQueryParsing, this.originalBypass);
        }

        internal sealed class QueryResult
        {
            internal QueryResult(List<JToken> values, double charge, long retrieved, int pages, TimeSpan elapsed, WireRequest[] requests)
            {
                this.Values = values;
                this.Charge = charge;
                this.Retrieved = retrieved;
                this.Pages = pages;
                this.Elapsed = elapsed;
                this.Requests = requests;
            }

            internal List<JToken> Values { get; }
            internal double Charge { get; }
            internal long Retrieved { get; }
            internal int Pages { get; }
            internal TimeSpan Elapsed { get; }
            internal WireRequest[] Requests { get; }
            internal bool PlannerObserved { get; init; }
            internal double? PlanningCharge { get; init; }
            internal double? MetadataCharge { get; init; }
            internal bool MetricsAvailable { get; init; }
            internal IReadOnlyList<string> ServerMetrics { get; init; }
            internal IReadOnlyCollection<string> IndexMetrics { get; init; }
            internal IReadOnlyList<string> ActivityIds { get; init; }
            internal string FailureContext { get; init; }
        }

        internal sealed class WireRequest
        {
            internal bool Proxy { get; init; }
            internal bool IsQuery { get; init; }
            internal bool IsQueryPlan { get; init; }
            internal HttpStatusCode Status { get; set; }
            internal double? Charge { get; set; }
            internal string ActivityId { get; init; }
            internal string ResponseActivityId { get; set; }
            internal string ProxyRequestActivityId { get; init; }
            internal string ProxyResponseActivityId { get; set; }
            internal string CorrelatedActivityId { get; init; }
            internal Dictionary<string, string> Headers { get; init; }
            internal Dictionary<ushort, byte[]> Tokens { get; init; }

            internal bool Has(ushort token, string header) => this.Proxy
                ? this.Tokens.ContainsKey(token)
                : this.Headers.ContainsKey(header);

            internal string ToDiagnosticString() => JsonConvert.SerializeObject(new
            {
                OuterRequestActivityId = this.ActivityId,
                OuterResponseActivityId = this.ResponseActivityId,
                this.ProxyRequestActivityId,
                this.ProxyResponseActivityId,
                this.CorrelatedActivityId,
                this.Proxy,
                this.Status,
                this.Charge,
                Headers = this.Proxy ? null : this.Headers,
                Tokens = this.Proxy ? this.Tokens
                    .Where(token => token.Key is 0x002B or 0x002C or 0x005A or 0x0062 or 0x0063 or 0x0064 or 0x00D2 or 0x00D3 or 0x0108)
                    .ToDictionary(token => $"0x{token.Key:X4}", token =>
                        token.Key is 0x005A or 0x0064 or 0x00D2 or 0x00D3
                            ? Convert.ToHexString(token.Value)
                            : Encoding.UTF8.GetString(token.Value)) : null,
            });
        }

        private sealed class CaptureHandler : DelegatingHandler
        {
            internal CaptureHandler(bool emulator)
            {
                HttpClientHandler transport = new HttpClientHandler();
                if (emulator)
                {
                    transport.ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) => request.RequestUri.IsLoopback;
                }

                this.InnerHandler = transport;
            }

            internal ConcurrentQueue<WireRequest> Requests { get; } = new ConcurrentQueue<WireRequest>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                bool query = request.Headers.Contains("x-ms-documentdb-isquery");
                bool queryPlan = request.Headers.Contains("x-ms-cosmos-is-query-plan-request");
                Dictionary<ushort, byte[]> tokens = null;
                string proxyRequestActivityId = null;
                if (request.Method == HttpMethod.Post && request.Content != null && !query)
                {
                    byte[] bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                    if (bytes.Length >= 24 && BitConverter.ToInt32(bytes, 0) >= 24
                        && BitConverter.ToInt32(bytes, 0) <= bytes.Length)
                    {
                        tokens = DecodeTokens(bytes);
                        proxyRequestActivityId = new Guid(bytes.AsSpan(8, 16)).ToString();
                        query = BitConverter.ToUInt16(bytes, 6) == 0x000F;
                    }
                }

                WireRequest observed = new WireRequest
                {
                    Proxy = tokens != null,
                    IsQuery = query && !queryPlan,
                    IsQueryPlan = queryPlan,
                    Tokens = tokens,
                    Headers = request.Headers.Where(header =>
                        header.Key.Contains("partitionkey", StringComparison.OrdinalIgnoreCase)
                        || header.Key is "x-ms-start-epk" or "x-ms-end-epk" or "x-ms-read-key-type")
                        .ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase),
                    ActivityId = request.Headers.TryGetValues("x-ms-activity-id", out IEnumerable<string> requestIds)
                        ? requestIds.Single() : null,
                    ProxyRequestActivityId = proxyRequestActivityId,
                    CorrelatedActivityId = tokens != null
                        ? (tokens.TryGetValue(0x00B0, out byte[] correlatedId) ? new Guid(correlatedId).ToString() : null)
                        : (request.Headers.TryGetValues("x-ms-cosmos-correlated-activityid", out IEnumerable<string> correlatedIds)
                            ? correlatedIds.Single() : null),
                };
                HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
                observed.Status = response.StatusCode;
                observed.ResponseActivityId = response.Headers.TryGetValues("x-ms-activity-id", out IEnumerable<string> responseIds)
                    ? responseIds.Single() : null;
                if (observed.Proxy && response.Content != null)
                {
                    byte[] responseBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    if (responseBytes.Length >= 24 && BitConverter.ToUInt32(responseBytes, 0) >= 24
                        && BitConverter.ToUInt32(responseBytes, 0) <= responseBytes.Length)
                    {
                        observed.ProxyResponseActivityId = new Guid(responseBytes.AsSpan(8, 16)).ToString();
                    }
                }
                if (response.Headers.TryGetValues("x-ms-request-charge", out IEnumerable<string> charges))
                {
                    observed.Charge = double.Parse(charges.Single(), CultureInfo.InvariantCulture);
                }

                this.Requests.Enqueue(observed);
                return response;
            }

            private static Dictionary<ushort, byte[]> DecodeTokens(byte[] bytes)
            {
                Dictionary<ushort, byte[]> tokens = new Dictionary<ushort, byte[]>();
                using BinaryReader reader = new BinaryReader(new MemoryStream(bytes, writable: false));
                int headerLength = reader.ReadInt32();
                reader.BaseStream.Position = 24;
                while (reader.BaseStream.Position < headerLength)
                {
                    ushort identifier = reader.ReadUInt16();
                    byte type = reader.ReadByte();
                    int length = type switch
                    {
                        0x00 => 1,
                        0x01 => 2,
                        0x02 or 0x03 or 0x0D => 4,
                        0x04 or 0x05 or 0x0E => 8,
                        0x06 => 16,
                        0x07 or 0x0A => reader.ReadByte(),
                        0x08 or 0x0B => reader.ReadUInt16(),
                        0x09 or 0x0C => checked((int)reader.ReadUInt32()),
                        _ => throw new InvalidDataException($"Unknown RNTBD token wire type {type}."),
                    };
                    Assert.IsTrue(length <= headerLength - reader.BaseStream.Position, "RNTBD token exceeds the frame header.");
                    tokens.Add(identifier, reader.ReadBytes(length));
                }

                Assert.AreEqual(headerLength, reader.BaseStream.Position, "RNTBD header was not consumed exactly.");
                return tokens;
            }
        }
    }
}
