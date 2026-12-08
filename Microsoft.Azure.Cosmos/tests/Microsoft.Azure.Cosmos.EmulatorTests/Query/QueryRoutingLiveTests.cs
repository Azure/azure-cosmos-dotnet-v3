//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.EmulatorTests.Query
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    [TestCategory("QueryRoutingLive")]
    [DoNotParallelize]
    public sealed class QueryRoutingLiveTests
    {
        private const string RunKnownServiceIssueVariable = "AZURE_COSMOS_QUERY_ROUTING_RUN_KNOWN_SVC_ISSUE";

        public TestContext TestContext { get; set; }

        public static IEnumerable<object[]> GetCases()
        {
            if (Environment.GetEnvironmentVariable(RunKnownServiceIssueVariable) == "true")
            {
                yield return new object[] { "V2_EPK_OFF", "HPK", 2, false };
                yield return new object[] { "V2_EPK_ON", "HPK", 2, false };
                yield return new object[] { "V2_EPK_OFF", "HPK", 2, true };
                yield break;
            }

            foreach (string profile in QueryRoutingTestSupport.Profiles)
            {
                foreach (string shape in QueryRoutingTestSupport.ContainerNames)
                {
                    yield return new object[] { profile, shape, 0, false };
                    yield return new object[] { profile, shape, 1, false };
                    if (profile.StartsWith("V2_", StringComparison.Ordinal))
                    {
                        yield return new object[] { profile, shape, 2, false };
                    }
                }
            }

            yield return new object[] { "V1_EPK_OFF", "HPK", 0, true };
            yield return new object[] { "V1_EPK_OFF", "HPK", 1, true };
            yield return new object[] { "V2_EPK_OFF", "HPK", 2, true };
        }

        public static IEnumerable<object[]> GetControlCases()
        {
            foreach (string profile in QueryRoutingTestSupport.Profiles)
            {
                foreach (string shape in QueryRoutingTestSupport.ContainerNames)
                {
                    yield return new object[] { profile, shape };
                }
            }
        }

        [DataTestMethod]
        [TestCategory("QueryRoutingCalibration")]
        [DynamicData(nameof(GetControlCases), DynamicDataSourceType.Method)]
        public async Task CalibrateEfficientControlsAsync(string profile, string shape)
        {
            using QueryRoutingTestSupport support = QueryRoutingTestSupport.Live(profile, 1);
            Container container = support.Client.GetContainer("TestDB", shape);
            await support.WarmUpAsync(container);
            this.TestContext.WriteLine($"CONTROL_FIXTURE {profile}/{shape} {await support.ValidateLiveFixtureAsync(container, shape)}");
            foreach (string scenario in new[] { "all", "where" })
            {
                string sql = scenario == "all" ? "SELECT VALUE COUNT(1) FROM c"
                    : "SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"abc\"";
                List<double> samples = new List<double>();
                for (int sample = -3; sample < 10; sample++)
                {
                    QueryRoutingTestSupport.QueryResult result = await support.QueryAsync(
                        container, sql, scenario: $"{profile}/{shape}/calibration/{scenario}/sample={sample}");
                    Assert.AreEqual(1, result.Values.Count, result.FailureContext);
                    Assert.AreEqual(scenario == "all" ? 200000L : 100000L, (long)result.Values.Single(), result.FailureContext);
                    Assert.IsTrue(result.MetricsAvailable, $"Missing query metrics cannot qualify an index-only control. {result.FailureContext}");
                    Assert.AreEqual(0L, result.Retrieved, $"The efficient control must not load documents. {result.FailureContext}");
                    if (sample >= 0)
                    {
                        samples.Add(result.Charge);
                    }
                }

                double[] ordered = samples.OrderBy(value => value).ToArray();
                this.TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "CONTROL profile={0} shape={1} scenario={2} median={3:F3} p95={4:F3} samples={5}",
                    profile, shape, scenario, (ordered[4] + ordered[5]) / 2, ordered[9],
                    string.Join(",", samples.Select(value => value.ToString("F3", CultureInfo.InvariantCulture)))));
            }
        }

        [DataTestMethod]
        [DynamicData(nameof(GetCases), DynamicDataSourceType.Method)]
        public async Task AggregateRoutingAsync(string profile, string shape, int transport, bool gatewayPlan)
        {
            // A service-side EPK-bound handling issue defeats the full-prefix PPK fallback.
            // Re-enable these three rows after the service fix is deployed.
            if (Environment.GetEnvironmentVariable(RunKnownServiceIssueVariable) != "true" && (profile, shape, transport, gatewayPlan) is
                ("V2_EPK_OFF", "HPK", 2, false) or
                ("V2_EPK_ON", "HPK", 2, false) or
                ("V2_EPK_OFF", "HPK", 2, true))
            {
                Assert.Inconclusive("Disabled for a known service issue in backend EPK-bound handling. Re-enable after the service fix is deployed.");
            }

            using QueryRoutingTestSupport support = QueryRoutingTestSupport.Live(profile, transport, gatewayPlan);
            Container container = support.Client.GetContainer("TestDB", shape);
            await support.WarmUpAsync(container);
            string fingerprint = await support.ValidateLiveFixtureAsync(container, shape);
            this.TestContext.WriteLine($"FIXTURE {profile}/{shape}/{transport}/{gatewayPlan} fingerprint={fingerprint}");
            List<(string Scenario, QueryRoutingTestSupport.QueryResult Result)> results = new List<(string, QueryRoutingTestSupport.QueryResult)>();
            results.Add(("all", await this.AssertCountAsync(support, container, profile, shape, transport, gatewayPlan,
                "all", "SELECT VALUE COUNT(1) FROM c", null, 200000)));
            results.Add(("where", await this.AssertCountAsync(support, container, profile, shape, transport, gatewayPlan,
                "where", "SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"abc\"", null, 100000)));
            PartitionKey scope = new PartitionKeyBuilder().Add("abc").Build();
            results.Add(("scope", await this.AssertCountAsync(support, container, profile, shape, transport, gatewayPlan,
                "scope", "SELECT VALUE COUNT(1) FROM c", scope, 100000)));
            results.Add(("matching", await this.AssertCountAsync(support, container, profile, shape, transport, gatewayPlan,
                "matching", "SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"abc\"", scope, 100000)));
            results.Add(("disjoint", await this.AssertCountAsync(support, container, profile, shape, transport, gatewayPlan,
                "disjoint", "SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"missing\"", scope, 0)));

            List<string> defects = new List<string>();
            ContainerProperties properties = await container.ReadContainerAsync();
            Documents.Routing.Range<string> prefixRange = shape == "HPK"
                ? scope.InternalKey.GetEPKRangeForPrefixPartitionKey(properties.PartitionKey)
                : null;
            foreach ((string scenario, QueryRoutingTestSupport.QueryResult result) in results)
            {
                int previousDefects = defects.Count;
                // Efficient controls: ten identical samples, p95 <= 8.68/11.67 (all)
                // and 3.09/5.89 (tenant). Fixed rounded limits allow at least 25% margin.
                double maximum = scenario == "all" ? (shape == "HPK" ? 15 : 11) : (shape == "HPK" ? 8 : 4);
                if (result.Charge > maximum)
                {
                    defects.Add($"{scenario}: {result.Charge:F3} RU exceeds fixed maximum {maximum:F3}. ActivityIds=[{string.Join(",", result.ActivityIds)}]");
                }
                foreach (QueryRoutingTestSupport.WireRequest request in result.Requests)
                {
                    bool scoped = scenario is "scope" or "matching" or "disjoint";
                    bool partialPk = scoped && shape == "HPK";
                    bool hasStart = request.Has(0x0062, "x-ms-start-epk");
                    bool hasEnd = request.Has(0x0063, "x-ms-end-epk");
                    bool hasKeyType = request.Has(0x0064, "x-ms-read-key-type");
                    if (partialPk ? !(hasStart && hasEnd && hasKeyType) : hasStart || hasEnd || hasKeyType)
                    {
                        defects.Add(partialPk
                            ? $"{scenario}: PPK compatibility fallback is missing."
                            : $"{scenario}: redundant backend EPK filtering was emitted.");
                    }

                    if (partialPk && hasStart && hasEnd)
                    {
                        string start = request.Proxy
                            ? Encoding.UTF8.GetString(request.Tokens[0x0062])
                            : request.Headers["x-ms-start-epk"];
                        string end = request.Proxy
                            ? Encoding.UTF8.GetString(request.Tokens[0x0063])
                            : request.Headers["x-ms-end-epk"];
                        if (start != prefixRange.Min || end != prefixRange.Max)
                        {
                            defects.Add($"{scenario}: PPK fallback was clipped instead of covering the full prefix.");
                        }
                    }

                    bool completePk = scoped && shape != "HPK";
                    if (!completePk && !request.Has(0x002C, "x-ms-documentdb-partitionkeyrangeid"))
                    {
                        defects.Add($"{scenario}: physical partition identity is missing.");
                    }

                    if (scoped && shape == "HPK" && !request.Has(0x0108, "x-ms-documentdb-partialpartitionkey"))
                    {
                        defects.Add($"{scenario}: PPK scope was not sent.");
                    }

                    if (request.Proxy)
                    {
                        bool routingPresent = completePk ? request.Tokens.ContainsKey(0x005A)
                            : request.Tokens.ContainsKey(0x00D2) && request.Tokens.ContainsKey(0x00D3);
                        if (!routingPresent)
                        {
                            defects.Add($"{scenario}: required proxy routing metadata is absent.");
                        }
                    }
                    if (defects.Count != previousDefects)
                    {
                        defects.Add(result.FailureContext);
                    }
                }
            }

            Assert.AreEqual(0, defects.Count, string.Join(Environment.NewLine, defects.Distinct()));
        }

        [DataTestMethod]
        [DataRow("V1_EPK_OFF")]
        [DataRow("V1_EPK_ON")]
        [DataRow("V2_EPK_OFF")]
        [DataRow("V2_EPK_ON")]
        public async Task ExplicitPrefixRangeRemainsAnExpensiveControlAsync(string profile)
        {
            using QueryRoutingTestSupport support = QueryRoutingTestSupport.Live(profile, 1);
            Container container = support.Client.GetContainer("TestDB", "HPK");
            await support.WarmUpAsync(container);
            ContainerProperties properties = await container.ReadContainerAsync();
            FeedRangeEpk prefix = new FeedRangeEpk(new PartitionKeyBuilder().Add("abc").Build()
                .InternalKey.GetEPKRangeForPrefixPartitionKey(properties.PartitionKey));
            await Task.Delay(TimeSpan.FromSeconds(2));
            QueryRoutingTestSupport.QueryResult result = await support.QueryAsync(
                container, "SELECT VALUE COUNT(1) FROM c", feedRange: prefix, scenario: $"{profile}/HPK/explicit-prefix-control");
            Assert.AreEqual(1, result.Values.Count, result.FailureContext);
            Assert.AreEqual(100000L, (long)result.Values.Single(), result.FailureContext);
            Assert.IsTrue(result.Requests.All(request => request.Has(0x0063, "x-ms-end-epk")),
                $"A caller-supplied strict prefix FeedRange still requires filtering. {result.FailureContext}");
            Assert.IsTrue(result.Charge > 32,
                $"The expensive control no longer distinguishes the calibrated workload; investigate instead of moving optimized limits. {result.FailureContext}");
            Assert.IsTrue(result.MetricsAvailable, $"Query metrics are required to qualify the EPK-index control. {result.FailureContext}");
            Assert.AreEqual(profile.EndsWith("_ON", StringComparison.Ordinal), result.Retrieved == 0,
                $"The EPK-index control does not match the prepared account role. {result.FailureContext}");
            this.TestContext.WriteLine($"EXPENSIVE_CONTROL {profile} ru={result.Charge:F3} retrieved={result.Retrieved}");
        }

        private async Task<QueryRoutingTestSupport.QueryResult> AssertCountAsync(
            QueryRoutingTestSupport support,
            Container container,
            string profile,
            string shape,
            int transport,
            bool gatewayPlan,
            string scenario,
            string sql,
            PartitionKey? scope,
            long expected)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            QueryRoutingTestSupport.QueryResult result = await support.QueryAsync(
                container, sql, scope, scenario: $"{profile}/{shape}/{transport}/{gatewayPlan}/{scenario}",
                logDiagnostics: Environment.GetEnvironmentVariable(RunKnownServiceIssueVariable) == "true");
            Assert.AreEqual(1, result.Values.Count, $"{scenario}: aggregate must return exactly one scalar. {result.FailureContext}");
            Assert.AreEqual(expected, (long)result.Values.Single(), $"{scenario}: wrong count. {result.FailureContext}");
            Assert.IsTrue(result.MetricsAvailable, $"{scenario}: query metrics are unavailable. {result.FailureContext}");
            if (scenario == "all")
            {
                Assert.IsTrue(result.PlannerObserved, $"The requested native/gateway planner was not observed. {result.FailureContext}");
            }
            this.TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "MEASURE profile={0} shape={1} transport={2} gatewayPlan={3} scenario={4} ru={5:F3} retrieved={6} pages={7} requests={8} elapsedMs={9:F1} epkFilters={10} activityIds={11}",
                profile, shape, transport, gatewayPlan, scenario, result.Charge, result.Retrieved, result.Pages,
                result.Requests.Length, result.Elapsed.TotalMilliseconds,
                result.Requests.Count(request => request.Has(0x0063, "x-ms-end-epk")), string.Join(",", result.ActivityIds)));
            this.TestContext.WriteLine($"AUXILIARY_CHARGE plan={result.PlanningCharge?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"} metadata={result.MetadataCharge?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}");
            this.TestContext.WriteLine($"SERVER_METRICS {string.Join(";", result.ServerMetrics)}");
            this.TestContext.WriteLine($"INDEX_METRICS {(result.IndexMetrics.Count == 0 ? "not returned" : string.Join(";", result.IndexMetrics))}");
            return result;
        }
    }
}
