namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.MultiRegionSetupHelpers;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.TransportClientHelper;
    using ConsistencyLevel = Microsoft.Azure.Cosmos.ConsistencyLevel;
    using CosmosSystemTextJsonSerializer = MultiRegionSetupHelpers.CosmosSystemTextJsonSerializer;
    using Database = Database;
    using PartitionKey = PartitionKey;

    [TestClass]
    public class CosmosAvailabilityStrategyTests
    {
        private const string StrongMultiRegionConnectionStringVariable = "COSMOSDB_STRONG_MULTI_REGION";
        private const string DefaultMultiRegionConnectionStringVariable = "COSMOSDB_MULTI_REGION";

        private CosmosClient client;
        private Database database;
        private Container container;
        private Container changeFeedContainer;
        private CosmosSystemTextJsonSerializer cosmosSystemTextJsonSerializer;
        private string connectionString;

        private static string region1; 
        private static string region2;
        private static string region3;

        private static FaultInjectionCondition readConditon;
        private static FaultInjectionCondition queryConditon;
        private static FaultInjectionCondition readManyCondition;
        private static FaultInjectionCondition changeFeedCondtion;

        private static FaultInjectionCondition readConditonStep;
        private static FaultInjectionCondition queryConditonStep;
        private static FaultInjectionCondition readManyConditionStep;
        private static FaultInjectionCondition changeFeedCondtionStep;

        private static IFaultInjectionResult retryWithResult;
        private static IFaultInjectionResult internalServerErrorResult;
        private static IFaultInjectionResult readSessionNotAvailableResult;
        private static IFaultInjectionResult timeoutResult;
        private static IFaultInjectionResult partitionIsSplittingResult;
        private static IFaultInjectionResult partitionIsMigratingResult;
        private static IFaultInjectionResult serviceUnavailableResult;
        private static IFaultInjectionResult responseDelayResult;
        private static IFaultInjectionResult tooManyRequestsResult;

        private Dictionary<string, FaultInjectionCondition> conditions;
        private Dictionary<string, IFaultInjectionResult> results;

        [TestInitialize]
        public async Task TestInitAsync()
        {
            string strongConnectionString = "blabla==";
            this.connectionString = !string.IsNullOrWhiteSpace(strongConnectionString)
                ? strongConnectionString
                : ConfigurationManager.GetEnvironmentVariable<string>(
                    DefaultMultiRegionConnectionStringVariable,
                    null);
            JsonSerializerOptions jsonSerializerOptions = new JsonSerializerOptions()
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            this.cosmosSystemTextJsonSerializer = new MultiRegionSetupHelpers.CosmosSystemTextJsonSerializer(jsonSerializerOptions);

            if (string.IsNullOrWhiteSpace(this.connectionString))
            {
                Assert.Fail(
                    $"Set {StrongMultiRegionConnectionStringVariable} to the connection string for the " +
                    $"three-region Strong account. {DefaultMultiRegionConnectionStringVariable} remains supported as a fallback.");
            }
            this.client = new CosmosClient(
                this.connectionString,
                new CosmosClientOptions()
                {
                    Serializer = this.cosmosSystemTextJsonSerializer,
                });

            (this.database, this.container, this.changeFeedContainer) = await MultiRegionSetupHelpers.GetOrCreateMultiRegionDatabaseAndContainers(this.client);

            IDictionary<string, Uri> readRegions = this.client.DocumentClient.GlobalEndpointManager.GetAvailableReadEndpointsByLocation();
            Assert.IsTrue(readRegions.Count() >= 3);

            region1 = readRegions.Keys.ElementAt(0);
            region2 = readRegions.Keys.ElementAt(1);
            region3 = readRegions.Keys.ElementAt(2);

            this.CreateRules();
        }

        [TestCleanup]
        public async Task TestCleanup()
        {
            try
            {
                if (this.container != null)
                {
                    await this.container.DeleteItemAsync<CosmosIntegrationTestObject>("deleteMe", new PartitionKey("MMWrite"));
                }
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Ignore
            }
            finally
            {
                //Do not delete the resources (except MM Write test object), georeplication is slow and we want to reuse the resources
                this.client?.Dispose();
                Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, null);
            }
        }

        private void CreateRules()
        {
            readConditon = new FaultInjectionConditionBuilder()
                .WithRegion(region1)
                .WithOperationType(FaultInjectionOperationType.ReadItem)
                .Build();
            queryConditon = new FaultInjectionConditionBuilder()
                .WithRegion(region1)
                .WithOperationType(FaultInjectionOperationType.QueryItem)
                .Build();
            readManyCondition = new FaultInjectionConditionBuilder()
                .WithRegion(region1)
                .WithOperationType(FaultInjectionOperationType.QueryItem)
                .Build();
            changeFeedCondtion = new FaultInjectionConditionBuilder()
                .WithRegion(region1)
                .WithOperationType(FaultInjectionOperationType.ReadFeed)
                .Build();

            readConditonStep = new FaultInjectionConditionBuilder()
                .WithRegion(region2)
                .WithOperationType(FaultInjectionOperationType.ReadItem)
                .Build();
            queryConditonStep = new FaultInjectionConditionBuilder()
                .WithRegion(region2)
                .WithOperationType(FaultInjectionOperationType.QueryItem)
                .Build();
            readManyConditionStep = new FaultInjectionConditionBuilder()
                .WithRegion(region2)
                .WithOperationType(FaultInjectionOperationType.QueryItem)
                .Build();
            changeFeedCondtionStep = new FaultInjectionConditionBuilder()
                .WithRegion(region2)
                .WithOperationType(FaultInjectionOperationType.ReadFeed)
                .Build();

            retryWithResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.RetryWith)
                .Build();
            internalServerErrorResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.InternalServerError)
                .Build();
            readSessionNotAvailableResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.ReadSessionNotAvailable)
                .Build();
            timeoutResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.Timeout)
                .Build();
            partitionIsSplittingResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.PartitionIsSplitting)
                .Build();
            partitionIsMigratingResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.PartitionIsMigrating)
                .Build();
            serviceUnavailableResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                .Build();
            responseDelayResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                .WithDelay(TimeSpan.FromMilliseconds(4000))
                .Build();
            tooManyRequestsResult = FaultInjectionResultBuilder
                .GetResultBuilder(FaultInjectionServerErrorType.TooManyRequests)
                .Build();

            this.conditions = new Dictionary<string, FaultInjectionCondition>()
            {
                { "Read", readConditon },
                { "Query", queryConditon },
                { "ReadMany", readManyCondition },
                { "ChangeFeed", changeFeedCondtion },
                { "ReadStep", readConditonStep },
                { "QueryStep", queryConditonStep },
                { "ReadManyStep", readManyConditionStep },
                { "ChangeFeedStep", changeFeedCondtionStep}
            };

            this.results = new Dictionary<string, IFaultInjectionResult>()
            {
                { "RetryWith", retryWithResult },
                { "InternalServerError", internalServerErrorResult },
                { "ReadSessionNotAvailable", readSessionNotAvailableResult },
                { "Timeout", timeoutResult },
                { "PartitionIsSplitting", partitionIsSplittingResult },
                { "PartitionIsMigrating", partitionIsMigratingResult },
                { "ServiceUnavailable", serviceUnavailableResult },
                { "ResponseDelay", responseDelayResult },
                { "TooManyRequests", tooManyRequestsResult }
            };
        }

        [TestMethod]
        [DataRow(false, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest with preferred regions.")]
        [DataRow(true, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest w/o preferred regions.")]
        [TestCategory("MultiRegion")]
        public async Task AvailabilityStrategyNoTriggerTest(bool isPreferredLocationsEmpty)
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(500))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            FaultInjectionRule responseDelay2 = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region2)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(5000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay, responseDelay2 };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = isPreferredLocationsEmpty ? new List<string>() : new List<string>() { region1, region2 },
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                        threshold: TimeSpan.FromMilliseconds(300),
                        thresholdStep: TimeSpan.FromMilliseconds(50)),
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                responseDelay.Enable();
                ItemResponse<CosmosIntegrationTestObject> ir = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                if (isPreferredLocationsEmpty)
                {
                    Assert.IsTrue(traceDiagnostic.ToString()
                        .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"),
                            $"{traceDiagnostic} does not contain expected regions \"{region1}\", \"{region2}\", \"{region3}\"");
                }
                else
                {
                    Assert.IsTrue(traceDiagnostic.ToString()
                        .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"), 
                            $"{traceDiagnostic} does not contain expected regions \"{region1}\", \"{region2}\"");
                }
            }
            ;
        }

        [TestMethod]
        [DataRow(false, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest with preferred regions.")]
        [DataRow(true, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest w/o preferred regions.")]
        [TestCategory("MultiRegion")]
        public async Task AvailabilityStrategyRequestOptionsTriggerTest(bool isPreferredLocationsEmpty)
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(4000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = isPreferredLocationsEmpty? new List<string>() : new List<string>() { region1, region2 },
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                responseDelay.Enable();

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50))
                };
                ItemResponse<CosmosIntegrationTestObject> ir = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    "testId",
                    new PartitionKey("pk"),
                    requestOptions);

                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);
                Assert.IsTrue(traceDiagnostic.ToString()
                        .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\""));
            }
        }

        [TestMethod]
        [DataRow(false, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest with preferred regions.")]
        [DataRow(true, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest w/o preferred regions.")]
        [TestCategory("MultiRegion")]
        public async Task AvailabilityStrategyResponseRegionDiagnosticsTest(bool isPreferredLocationsEmpty)
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(4000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = isPreferredLocationsEmpty ? new List<string>() : new List<string>() { region1, region2 },
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                responseDelay.Enable();

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50))
                };
                ItemResponse<CosmosIntegrationTestObject> ir = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    "testId",
                    new PartitionKey("pk"),
                    requestOptions);

                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);
                Assert.IsTrue(traceDiagnostic.Value.TryGetDatum("Hedge Context", out object hedgeContext));
                Assert.IsInstanceOfType(hedgeContext, typeof(IEnumerable<string>));
                string[] hedgedRegions = ((IEnumerable<string>)hedgeContext).ToArray();
                CollectionAssert.AreEqual(new[] { region1, region2 }, hedgedRegions.Take(2).ToArray());
                CollectionAssert.IsSubsetOf(
                    hedgedRegions,
                    faultInjectionClient.DocumentClient.GlobalEndpointManager
                        .GetApplicableRegions(requestOptions.ExcludeRegions, isReadRequest: true).ToArray());
                Assert.IsTrue(traceDiagnostic.Value.TryGetDatum("Response Region", out object responseRegionObj));
                Assert.IsInstanceOfType(responseRegionObj, typeof(string));
                CollectionAssert.Contains(
                    hedgedRegions.Skip(1).ToArray(),
                    (string)responseRegionObj,
                    $"The response region must identify a dispatched secondary hedge. ActivityId={ir.ActivityId}. {traceDiagnostic}");
            }
        }

        [TestMethod]
        [DataRow(false, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest with preferred regions.")]
        [DataRow(true, DisplayName = "ValidateAvailabilityStrategyNoTriggerTest w/o preferred regions.")]
        [TestCategory("MultiRegion")]
        public async Task AvailabilityStrategyDisableOverideTest(bool isPreferredLocationsEmpty)
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .WithHitLimit(2)
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = isPreferredLocationsEmpty ? new List<string>() : new List<string>() { region1, region2 },
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50)),
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                responseDelay.Enable();
                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new DisabledAvailabilityStrategy()
                };

                ItemResponse<CosmosIntegrationTestObject> ir = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    "testId",
                    new PartitionKey("pk"),
                    requestOptions);

                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                Assert.IsFalse(traceDiagnostic.Value.Data.TryGetValue("Hedge Context", out object _));
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        [Timeout(180000)]
        public async Task LeaseNotFoundAcrossThreeRegionsWithoutHedgingDiagnosticsTest()
        {
            GlobalEndpointManager globalEndpointManager = this.client.DocumentClient.GlobalEndpointManager;
            AccountProperties accountProperties = await globalEndpointManager.GetDatabaseAccountAsync();
            Assert.AreEqual(
                ConsistencyLevel.Strong,
                accountProperties.Consistency.DefaultConsistencyLevel,
                "This test requires the live multi-region account to use Strong consistency.");

            string[] preferredRegions = globalEndpointManager
                .GetAvailableReadEndpointsByLocation()
                .Keys
                .Take(3)
                .ToArray();
            Assert.AreEqual(
                3,
                preferredRegions.Length,
                "This test requires at least three readable regions.");

            FaultInjectionEndpoint endpoint = new FaultInjectionEndpointBuilder(
                    MultiRegionSetupHelpers.dbName,
                    MultiRegionSetupHelpers.containerName,
                    FeedRange.FromPartitionKey(new PartitionKey("pk")))
                .WithIncludePrimary(true)
                .Build();

            List<FaultInjectionRule> leaseNotFoundRules = preferredRegions.Select(
                region => new FaultInjectionRuleBuilder(
                    id: $"lease-not-found-{region}-{Guid.NewGuid():N}",
                    condition: new FaultInjectionConditionBuilder()
                        .WithRegion(region)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithConnectionType(FaultInjectionConnectionType.Direct)
                        .WithEndpoint(endpoint)
                        .Build(),
                    result: FaultInjectionResultBuilder
                        .GetResultBuilder(FaultInjectionServerErrorType.LeaseNotFound)
                        .Build())
                    .IsEnabled(false)
                    .WithDuration(TimeSpan.FromMinutes(5))
                    .Build())
                .ToList();

            FaultInjector faultInjector = new FaultInjector(leaseNotFoundRules);
            CosmosClientOptions clientOptions = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                LimitToEndpoint = false,
                ConsistencyLevel = ConsistencyLevel.Strong,
                ApplicationPreferredRegions = preferredRegions,
                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                FaultInjector = faultInjector,
                Serializer = this.cosmosSystemTextJsonSerializer,
            };

            CosmosDiagnostics diagnostics = null;
            CosmosException failure = null;
            Stopwatch stopwatch;

            using (CosmosClient faultInjectionClient = new CosmosClient(this.connectionString, clientOptions))
            {
                Console.WriteLine(
                    $"Strong multi-region test account endpoint={faultInjectionClient.Endpoint}; " +
                    $"preferredRegions=[{string.Join(", ", preferredRegions)}]; hedging=disabled.");

                Container faultInjectionContainer = faultInjectionClient
                    .GetDatabase(MultiRegionSetupHelpers.dbName)
                    .GetContainer(MultiRegionSetupHelpers.containerName);

                // Initialize caches and bind each disabled rule to the Direct physical addresses
                // for the target partition in every configured region.
                ItemResponse<CosmosIntegrationTestObject> warmupResponse =
                    await faultInjectionContainer.ReadItemAsync<CosmosIntegrationTestObject>(
                        "testId",
                        new PartitionKey("pk"),
                        new ItemRequestOptions
                        {
                            ConsistencyLevel = ConsistencyLevel.Strong,
                            AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                        });
                Assert.AreEqual(HttpStatusCode.OK, warmupResponse.StatusCode);

                Assert.IsTrue(
                    leaseNotFoundRules.All(rule => rule.GetRegionEndpoints().Count == 1),
                    "Every regional rule must resolve exactly one logical region endpoint.");
                Assert.IsTrue(
                    leaseNotFoundRules.All(rule => rule.GetAddresses().Count > 0),
                    "Every regional rule must resolve Direct physical replica addresses before faults are enabled.");

                stopwatch = Stopwatch.StartNew();
                foreach (FaultInjectionRule rule in leaseNotFoundRules)
                {
                    rule.Enable();
                }

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> response =
                        await faultInjectionContainer.ReadItemAsync<CosmosIntegrationTestObject>(
                            "testId",
                            new PartitionKey("pk"),
                            new ItemRequestOptions
                            {
                                ConsistencyLevel = ConsistencyLevel.Strong,
                                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                            });
                    diagnostics = response.Diagnostics;
                }
                catch (CosmosException ex)
                {
                    failure = ex;
                    diagnostics = ex.Diagnostics;
                }
                finally
                {
                    foreach (FaultInjectionRule rule in leaseNotFoundRules)
                    {
                        rule.Disable();
                    }
                }
            }

            stopwatch.Stop();
            string diagnosticsText = diagnostics?.ToString();
            Console.WriteLine(
                $"Strong read with 410/1022 injected in [{string.Join(", ", preferredRegions)}], " +
                $"hedging disabled. Elapsed={stopwatch.Elapsed}. " +
                $"Outcome={(failure == null ? "success" : $"{(int)failure.StatusCode}/{failure.SubStatusCode}")}.");
            foreach ((string region, FaultInjectionRule rule) in preferredRegions.Zip(leaseNotFoundRules, (region, rule) => (region, rule)))
            {
                Console.WriteLine(
                    $"Region={region}; LeaseNotFoundRuleHits={rule.GetHitCount()}; " +
                    $"RegionEndpoints={rule.GetRegionEndpoints().Count}; Addresses={rule.GetAddresses().Count}");
            }
            Console.WriteLine(diagnosticsText);

            Assert.IsNotNull(diagnostics, "The operation must expose Cosmos diagnostics.");
            Assert.IsNotNull(failure, "A permanent 410/1022 in every configured region must not return a successful read.");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
            Assert.AreEqual((int)SubStatusCodes.LeaseNotFound, failure.SubStatusCode);
            Assert.IsFalse(diagnosticsText.Contains("\"Hedge Context\""), diagnosticsText);
            Assert.IsFalse(diagnosticsText.Contains("\"Hedge Config\""), diagnosticsText);
            Assert.IsTrue(diagnosticsText.Contains("(410, 1022)"), diagnosticsText);
            Assert.IsTrue(
                diagnosticsText.Replace(" ", string.Empty).Contains("\"IsValid\":false"),
                "Direct 410/1022 fault responses must be represented by invalid StoreResult entries.");
            Assert.IsTrue(leaseNotFoundRules.Any(rule => rule.GetHitCount() > 0), "At least one regional LeaseNotFound rule must be applied.");
        }

        [DataTestMethod]
        [TestCategory("MultiRegion")]
        [DataRow("Read", "Read", "RetryWith", false, DisplayName = "Read | RetryWith | With Preferred Regions")]
        [DataRow("Read", "Read", "InternalServerError", false, DisplayName = "Read | InternalServerError | With Preferred Regions")]
        [DataRow("Read", "Read", "ReadSessionNotAvailable", false, DisplayName = "Read | ReadSessionNotAvailable | With Preferred Regions")]
        [DataRow("Read", "Read", "Timeout", false, DisplayName = "Read | Timeout | With Preferred Regions")]
        [DataRow("Read", "Read", "PartitionIsSplitting", false, DisplayName = "Read | PartitionIsSplitting | With Preferred Regions")]
        [DataRow("Read", "Read", "PartitionIsMigrating", false, DisplayName = "Read | PartitionIsMigrating | With Preferred Regions")]
        [DataRow("Read", "Read", "ServiceUnavailable", false, DisplayName = "Read | ServiceUnavailable | With Preferred Regions")]
        [DataRow("Read", "Read", "ResponseDelay", false, DisplayName = "Read | ResponseDelay | With Preferred Regions")]
        [DataRow("Read", "Read", "TooManyRequests", false, DisplayName = "Read | TooManyRequests | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "RetryWith", false, DisplayName = "SinglePartitionQuery | RetryWith | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "InternalServerError", false, DisplayName = "SinglePartitionQuery | InternalServerError | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "ReadSessionNotAvailable", false, DisplayName = "SinglePartitionQuery | ReadSessionNotAvailable | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "Timeout", false, DisplayName = "SinglePartitionQuery | Timeout | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "PartitionIsSplitting", false, DisplayName = "SinglePartitionQuery | PartitionIsSplitting | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "PartitionIsMigrating", false, DisplayName = "SinglePartitionQuery | PartitionIsMigrating | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "ServiceUnavailable", false, DisplayName = "SinglePartitionQuery | ServiceUnavailable | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "ResponseDelay", false, DisplayName = "SinglePartitionQuery | ResponseDelay | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "TooManyRequests", false, DisplayName = "SinglePartitionQuery | TooManyRequests | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "RetryWith", false, DisplayName = "CrossPartitionQuery | RetryWith | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "InternalServerError", false, DisplayName = "CrossPartitionQuery | InternalServerError | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "ReadSessionNotAvailable", false, DisplayName = "CrossPartitionQuery | ReadSessionNotAvailable | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "Timeout", false, DisplayName = "CrossPartitionQuery | Timeout | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "PartitionIsSplitting", false, DisplayName = "CrossPartitionQuery | PartitionIsSplitting | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "PartitionIsMigrating", false, DisplayName = "CrossPartitionQuery | PartitionIsMigrating | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "ServiceUnavailable", false, DisplayName = "CrossPartitionQuery | ServiceUnavailable | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "ResponseDelay", false, DisplayName = "CrossPartitionQuery | ResponseDelay | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "TooManyRequests", false, DisplayName = "CrossPartitionQuery | TooManyRequests | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "RetryWith", false, DisplayName = "ReadMany | RetryWith | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "InternalServerError", false, DisplayName = "ReadMany | InternalServerError | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ReadSessionNotAvailable", false, DisplayName = "ReadMany | ReadSessionNotAvailable | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "Timeout", false, DisplayName = "ReadMany | Timeout | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "PartitionIsSplitting", false, DisplayName = "ReadMany | PartitionIsSplitting | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "PartitionIsMigrating", false, DisplayName = "ReadMany | PartitionIsMigrating | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ServiceUnavailable", false, DisplayName = "ReadMany | ServiceUnavailable | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ResponseDelay", false, DisplayName = "ReadMany | ResponseDelay | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "TooManyRequests", false, DisplayName = "ReadMany | TooManyRequests | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "RetryWith", false, DisplayName = "ChangeFeed | RetryWith | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "InternalServerError", false, DisplayName = "ChangeFeed | InternalServerError | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ReadSessionNotAvailable", false, DisplayName = "ChangeFeed | ReadSessionNotAvailable | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "Timeout", false, DisplayName = "ChangeFeed | Timeout | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "PartitionIsSplitting", false, DisplayName = "ChangeFeed | PartitionIsSplitting | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "PartitionIsMigrating", false, DisplayName = "ChangeFeed | PartitionIsMigrating | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ServiceUnavailable", false, DisplayName = "ChangeFeed | ServiceUnavailable | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ResponseDelay", false, DisplayName = "ChangeFeed | ResponseDelay | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "TooManyRequests", false, DisplayName = "ChangeFeed | TooManyRequests | With Preferred Regions")]
        [DataRow("Read", "Read", "RetryWith", true, DisplayName = "Read | RetryWith | W/O Preferred Regions")]
        [DataRow("Read", "Read", "InternalServerError", true, DisplayName = "Read | InternalServerError | W/O Preferred Regions")]
        [DataRow("Read", "Read", "ReadSessionNotAvailable", true, DisplayName = "Read | ReadSessionNotAvailable | W/O Preferred Regions")]
        [DataRow("Read", "Read", "Timeout", true, DisplayName = "Read | Timeout | W/O Preferred Regions")]
        [DataRow("Read", "Read", "PartitionIsSplitting", true, DisplayName = "Read | PartitionIsSplitting | W/O Preferred Regions")]
        [DataRow("Read", "Read", "PartitionIsMigrating", true, DisplayName = "Read | PartitionIsMigrating | W/O Preferred Regions")]
        [DataRow("Read", "Read", "ServiceUnavailable", true, DisplayName = "Read | ServiceUnavailable | W/O Preferred Regions")]
        [DataRow("Read", "Read", "ResponseDelay", true, DisplayName = "Read | ResponseDelay | W/O Preferred Regions")]
        [DataRow("Read", "Read", "TooManyRequests", true, DisplayName = "Read | TooManyRequests | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "RetryWith", true, DisplayName = "SinglePartitionQuery | RetryWith | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "InternalServerError", true, DisplayName = "SinglePartitionQuery | InternalServerError | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "ReadSessionNotAvailable", true, DisplayName = "SinglePartitionQuery | ReadSessionNotAvailable | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "Timeout", true, DisplayName = "SinglePartitionQuery | Timeout | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "PartitionIsSplitting", true, DisplayName = "SinglePartitionQuery | PartitionIsSplitting | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "PartitionIsMigrating", true, DisplayName = "SinglePartitionQuery | PartitionIsMigrating | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "ServiceUnavailable", true, DisplayName = "SinglePartitionQuery | ServiceUnavailable | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "ResponseDelay", true, DisplayName = "SinglePartitionQuery | ResponseDelay | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "TooManyRequests", true, DisplayName = "SinglePartitionQuery | TooManyRequests | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "RetryWith", true, DisplayName = "CrossPartitionQuery | RetryWith | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "InternalServerError", true, DisplayName = "CrossPartitionQuery | InternalServerError | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "ReadSessionNotAvailable", true, DisplayName = "CrossPartitionQuery | ReadSessionNotAvailable | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "Timeout", true, DisplayName = "CrossPartitionQuery | Timeout | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "PartitionIsSplitting", true, DisplayName = "CrossPartitionQuery | PartitionIsSplitting | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "PartitionIsMigrating", true, DisplayName = "CrossPartitionQuery | PartitionIsMigrating | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "ServiceUnavailable", true, DisplayName = "CrossPartitionQuery | ServiceUnavailable | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "ResponseDelay", true, DisplayName = "CrossPartitionQuery | ResponseDelay | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "TooManyRequests", true, DisplayName = "CrossPartitionQuery | TooManyRequests | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "RetryWith", true, DisplayName = "ReadMany | RetryWith | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "InternalServerError", true, DisplayName = "ReadMany | InternalServerError | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ReadSessionNotAvailable", true, DisplayName = "ReadMany | ReadSessionNotAvailable | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "Timeout", true, DisplayName = "ReadMany | Timeout | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "PartitionIsSplitting", true, DisplayName = "ReadMany | PartitionIsSplitting | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "PartitionIsMigrating", true, DisplayName = "ReadMany | PartitionIsMigrating | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ServiceUnavailable", true, DisplayName = "ReadMany | ServiceUnavailable | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ResponseDelay", true, DisplayName = "ReadMany | ResponseDelay | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "TooManyRequests", true, DisplayName = "ReadMany | TooManyRequests | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "RetryWith", true, DisplayName = "ChangeFeed | RetryWith | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "InternalServerError", true, DisplayName = "ChangeFeed | InternalServerError | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ReadSessionNotAvailable", true, DisplayName = "ChangeFeed | ReadSessionNotAvailable | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "Timeout", true, DisplayName = "ChangeFeed | Timeout | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "PartitionIsSplitting", true, DisplayName = "ChangeFeed | PartitionIsSplitting | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "PartitionIsMigrating", true, DisplayName = "ChangeFeed | PartitionIsMigrating | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ServiceUnavailable", true, DisplayName = "ChangeFeed | ServiceUnavailable | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ResponseDelay", true, DisplayName = "ChangeFeed | ResponseDelay | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "TooManyRequests", true, DisplayName = "ChangeFeed | TooManyRequests | W/O Preferred Regions")]
        public async Task AvailabilityStrategyAllFaultsTests(string operation, string conditonName, string resultName, bool isPreferredLocationsEmpty)
        {
            FaultInjectionCondition conditon = this.conditions[conditonName];
            IFaultInjectionResult result = this.results[resultName];

            FaultInjectionRule rule = new FaultInjectionRuleBuilder(
                id: operation,
                condition: conditon,
                result: result)
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { rule };
            FaultInjector faultInjector = new FaultInjector(rules);

            rule.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = isPreferredLocationsEmpty ? new List<string>() : new List<string>() { region1, region2 },
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                       // Threshold is intentionally aggressive: for single-master read 404/1002,
                       // ClientRetryPolicy.ShouldRetryOnSessionNotAvailable retries wire 2 to the
                       // WRITE region (RetryLocationIndex = 0, RetryRequestOnPreferredLocations = false).
                       // When the write region differs from region1 and has no fault, wire 2 succeeds
                       // in ~50-100ms — beating any threshold >= 50ms.
                       threshold: TimeSpan.FromMilliseconds(50),
                       thresholdStep: TimeSpan.FromMilliseconds(20)),
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                CosmosTraceDiagnostics traceDiagnostic;

                switch (operation)
                {
                    case "Read":
                        rule.Enable();

                        ItemRequestOptions itemRequestOptions = new ItemRequestOptions();

                        if (isPreferredLocationsEmpty)
                        {
                            itemRequestOptions.ExcludeRegions = new List<string>() { region3 };
                        }

                        ItemResponse<CosmosIntegrationTestObject> ir = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            "testId",
                            new PartitionKey("pk"),
                            itemRequestOptions);

                        Assert.IsTrue(rule.GetHitCount() > 0);
                        traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                        Assert.IsNotNull(traceDiagnostic);
                        Assert.IsTrue(traceDiagnostic.ToString()
                            .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));


                        break;

                    case "SinglePartitionQuery":
                        string queryString = "SELECT * FROM c";

                        QueryRequestOptions requestOptions = new QueryRequestOptions()
                        {
                            PartitionKey = new PartitionKey("pk"),
                        };

                        if (isPreferredLocationsEmpty)
                        {
                            requestOptions.ExcludeRegions = new List<string>() { region3 };
                        }

                        FeedIterator<CosmosIntegrationTestObject> queryIterator = container.GetItemQueryIterator<CosmosIntegrationTestObject>(
                            new QueryDefinition(queryString),
                            requestOptions: requestOptions);

                        rule.Enable();

                        while (queryIterator.HasMoreResults)
                        {
                            FeedResponse<CosmosIntegrationTestObject> feedResponse = await queryIterator.ReadNextAsync();

                            Assert.IsTrue(rule.GetHitCount() > 0);
                            traceDiagnostic = feedResponse.Diagnostics as CosmosTraceDiagnostics;
                            Assert.IsNotNull(traceDiagnostic);
                            Assert.IsTrue(traceDiagnostic.ToString()
                                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));
                        }

                        break;

                    case "CrossPartitionQuery":
                        string crossPartitionQueryString = "SELECT * FROM c";

                        QueryRequestOptions queryRequestOptions = new QueryRequestOptions();
                        
                        if (isPreferredLocationsEmpty)
                        {
                            queryRequestOptions.ExcludeRegions = new List<string>() { region3 };
                        }
                        
                        FeedIterator<CosmosIntegrationTestObject> crossPartitionQueryIterator = container.GetItemQueryIterator<CosmosIntegrationTestObject>(
                            new QueryDefinition(crossPartitionQueryString),
                            null,
                            queryRequestOptions);

                        rule.Enable();

                        while (crossPartitionQueryIterator.HasMoreResults)
                        {
                            FeedResponse<CosmosIntegrationTestObject> feedResponse = await crossPartitionQueryIterator.ReadNextAsync();

                            Assert.IsTrue(rule.GetHitCount() > 0);
                            traceDiagnostic = feedResponse.Diagnostics as CosmosTraceDiagnostics;
                            Assert.IsNotNull(traceDiagnostic);
                            Assert.IsTrue(traceDiagnostic.ToString()
                                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));
                        }

                        break;

                    case "ReadMany":
                        rule.Enable();

                        ReadManyRequestOptions readManyRequestOptions = new ReadManyRequestOptions();
                        
                        if (isPreferredLocationsEmpty)
                        {
                            readManyRequestOptions.ExcludeRegions = new List<string>() { region3 };
                        }

                        FeedResponse<CosmosIntegrationTestObject> readManyResponse = await container.ReadManyItemsAsync<CosmosIntegrationTestObject>(
                            new List<(string, PartitionKey)>()
                            {
                            ("testId", new PartitionKey("pk")),
                            ("testId2", new PartitionKey("pk2")),
                            ("testId3", new PartitionKey("pk3")),
                            ("testId4", new PartitionKey("pk4"))
                            },
                            readManyRequestOptions);

                        Assert.IsTrue(rule.GetHitCount() > 0);
                        traceDiagnostic = readManyResponse.Diagnostics as CosmosTraceDiagnostics;
                        Assert.IsNotNull(traceDiagnostic);
                        Assert.IsTrue(traceDiagnostic.ToString()
                                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));

                        break;

                    case "ChangeFeed":
                        Container leaseContainer = database.GetContainer(MultiRegionSetupHelpers.changeFeedContainerName);
                        ChangeFeedProcessor changeFeedProcessor = container.GetChangeFeedProcessorBuilder<CosmosIntegrationTestObject>(
                            processorName: "AvialabilityStrategyTest",
                            onChangesDelegate: HandleChangesAsync)
                            .WithInstanceName("test")
                            .WithLeaseContainer(leaseContainer)
                            .Build();
                        await changeFeedProcessor.StartAsync();
                        await Task.Delay(1000);

                        rule.Enable();
                        
                        CosmosIntegrationTestObject testObject = new CosmosIntegrationTestObject
                        {
                            Id = "item4",
                            Pk = "pk4",
                            Other = Guid.NewGuid().ToString()
                        };
                        await container.UpsertItemAsync<CosmosIntegrationTestObject>(testObject);

                        await Task.Delay(15000);

                        Assert.IsTrue(rule.GetHitCount() > 0);

                        rule.Disable();
                        await changeFeedProcessor.StopAsync();

                        break;

                    default:

                        Assert.Fail("Invalid operation");
                        break;
                }

                rule.Disable();
            }
        }

        [DataTestMethod]
        [TestCategory("MultiRegion")]
        [DataRow("Read", "Read", "ReadStep", false, DisplayName = "Read | ReadStep | With Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "QueryStep", false, DisplayName = "Query | SinglePartitionQueryStep | With Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "QueryStep", false, DisplayName = "Query | CrossPartitionQueryStep | With Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ReadManyStep", false, DisplayName = "ReadMany | ReadManyStep | With Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ChangeFeedStep", false, DisplayName = "ChangeFeed | ChangeFeedStep | With Preferred Regions")]
        [DataRow("Read", "Read", "ReadStep", true, DisplayName = "Read | ReadStep | W/O Preferred Regions")]
        [DataRow("SinglePartitionQuery", "Query", "QueryStep", true, DisplayName = "Query | SinglePartitionQueryStep | W/O Preferred Regions")]
        [DataRow("CrossPartitionQuery", "Query", "QueryStep", true, DisplayName = "Query | CrossPartitionQueryStep | W/O Preferred Regions")]
        [DataRow("ReadMany", "ReadMany", "ReadManyStep", true, DisplayName = "ReadMany | ReadManyStep | W/O Preferred Regions")]
        [DataRow("ChangeFeed", "ChangeFeed", "ChangeFeedStep", true, DisplayName = "ChangeFeed | ChangeFeedStep | W/O Preferred Regions")]
        public async Task AvailabilityStrategyStepTests(string operation, string conditonName1, string conditionName2, bool isPreferredRegionsEmpty)
        {
            FaultInjectionCondition conditon1 = this.conditions[conditonName1];
            FaultInjectionCondition conditon2 = this.conditions[conditionName2];
            IFaultInjectionResult result = responseDelayResult;

            FaultInjectionRule rule1 = new FaultInjectionRuleBuilder(
                id: operation,
                condition: conditon1,
                result: result)
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            FaultInjectionRule rule2 = new FaultInjectionRuleBuilder(
                id: operation,
                condition: conditon2,
                result: result)
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { rule1, rule2 };
            FaultInjector faultInjector = new FaultInjector(rules);

            rule1.Disable();
            rule2.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = isPreferredRegionsEmpty ? new List<string>() : new List<string>() { region1, region2, region3 },
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50)),
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                CosmosTraceDiagnostics traceDiagnostic;

                switch (operation)
                {
                    case "Read":
                        rule1.Enable();
                        rule2.Enable();

                        ItemResponse<CosmosIntegrationTestObject> ir = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            "testId",
                            new PartitionKey("pk"));

                        traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                        Assert.IsNotNull(traceDiagnostic);
                        Assert.IsTrue(traceDiagnostic.ToString()
                            .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));

                        break;

                    case "SinglePartitionQuery":
                        string queryString = "SELECT * FROM c";

                        QueryRequestOptions requestOptions = new QueryRequestOptions()
                        {
                            PartitionKey = new PartitionKey("pk"),
                        };

                        FeedIterator<CosmosIntegrationTestObject> queryIterator = container.GetItemQueryIterator<CosmosIntegrationTestObject>(
                            new QueryDefinition(queryString),
                            requestOptions: requestOptions);

                        rule1.Enable();
                        rule2.Enable();

                        while (queryIterator.HasMoreResults)
                        {
                            FeedResponse<CosmosIntegrationTestObject> feedResponse = await queryIterator.ReadNextAsync();

                            traceDiagnostic = feedResponse.Diagnostics as CosmosTraceDiagnostics;
                            Assert.IsNotNull(traceDiagnostic);
                            Assert.IsTrue(traceDiagnostic.ToString()
                                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));
                        }

                        break;

                    case "CrossPartitionQuery":
                        string crossPartitionQueryString = "SELECT * FROM c";
                        FeedIterator<CosmosIntegrationTestObject> crossPartitionQueryIterator = container.GetItemQueryIterator<CosmosIntegrationTestObject>(
                            new QueryDefinition(crossPartitionQueryString));

                        rule1.Enable();
                        rule2.Enable();

                        while (crossPartitionQueryIterator.HasMoreResults)
                        {
                            FeedResponse<CosmosIntegrationTestObject> feedResponse = await crossPartitionQueryIterator.ReadNextAsync();

                            traceDiagnostic = feedResponse.Diagnostics as CosmosTraceDiagnostics;
                            Assert.IsNotNull(traceDiagnostic);
                            Assert.IsTrue(traceDiagnostic.ToString()
                                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));
                        }

                        break;

                    case "ReadMany":
                        rule1.Enable();
                        rule2.Enable();

                        FeedResponse<CosmosIntegrationTestObject> readManyResponse = await container.ReadManyItemsAsync<CosmosIntegrationTestObject>(
                            new List<(string, PartitionKey)>()
                            {
                            ("testId", new PartitionKey("pk")),
                            ("testId2", new PartitionKey("pk2")),
                            ("testId3", new PartitionKey("pk3")),
                            ("testId4", new PartitionKey("pk4"))
                            });

                        traceDiagnostic = readManyResponse.Diagnostics as CosmosTraceDiagnostics;
                        Assert.IsNotNull(traceDiagnostic);
                        Assert.IsTrue(traceDiagnostic.ToString()
                            .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));

                        break;

                    case "ChangeFeed":
                        Container leaseContainer = database.GetContainer(MultiRegionSetupHelpers.changeFeedContainerName);
                        ChangeFeedProcessor changeFeedProcessor = container.GetChangeFeedProcessorBuilder<CosmosIntegrationTestObject>(
                            processorName: "AvialabilityStrategyTest",
                            onChangesDelegate: HandleChangesStepAsync)
                            .WithInstanceName("test")
                            .WithLeaseContainer(leaseContainer)
                            .Build();
                        await changeFeedProcessor.StartAsync();
                        await Task.Delay(1000);

                        CosmosIntegrationTestObject testObject = new CosmosIntegrationTestObject
                        {
                            Id = "item4",
                            Pk = "pk4",
                            Other = Guid.NewGuid().ToString()
                        };
                        await container.UpsertItemAsync<CosmosIntegrationTestObject>(testObject);

                        rule1.Enable();
                        rule2.Enable();

                        await Task.Delay(5000);

                        rule1.Disable();
                        rule2.Disable();

                        await changeFeedProcessor.StopAsync();

                        break;

                    default:
                        Assert.Fail("Invalid operation");
                        break;
                }

                rule1.Disable();
                rule2.Disable();
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        public async Task AvailabilityStrategyMultiMasterWriteBeforeTest()
        {
            FaultInjectionRule sendDelay = new FaultInjectionRuleBuilder(
                id: "sendDelay",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.SendDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { sendDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            sendDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string>() { region1, region2 },
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                sendDelay.Enable();

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50),
                        enableMultiWriteRegionHedge: true)
                };

                CosmosIntegrationTestObject CosmosIntegrationTestObject = new CosmosIntegrationTestObject
                {
                    Id = "deleteMe",
                    Pk = "MMWrite",
                    Other = "test"
                };

                ItemResponse<CosmosIntegrationTestObject> ir = await container.CreateItemAsync<CosmosIntegrationTestObject>(
                    CosmosIntegrationTestObject,
                    requestOptions: requestOptions);

                sendDelay.Disable();

                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);
                Assert.IsTrue(traceDiagnostic.ToString()
                    .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        public async Task AvailabilityStrategyMultiMasterWriteAfterTest()
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDelay",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string>() { region1, region2 },
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                responseDelay.Enable();

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50),
                        enableMultiWriteRegionHedge: true)
                };

                CosmosIntegrationTestObject CosmosIntegrationTestObject = new CosmosIntegrationTestObject
                {
                    Id = "deleteMe",
                    Pk = "MMWrite",
                    Other = "test"
                };

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> ir = await container.CreateItemAsync<CosmosIntegrationTestObject>(
                    CosmosIntegrationTestObject,
                    requestOptions: requestOptions);
                }
                catch (CosmosException ex)
                {
                    Assert.AreEqual(HttpStatusCode.Conflict, ex.StatusCode);

                    CosmosTraceDiagnostics traceDiagnostic = ex.Diagnostics as CosmosTraceDiagnostics;
                    Assert.IsNotNull(traceDiagnostic);
                    Assert.IsTrue(traceDiagnostic.ToString()
                        .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));
                }
                finally
                {
                    responseDelay.Disable();
                }
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        public async Task AvailabilityStrategyMultiMasterWriteBeforeStepTest()
        {
            FaultInjectionRule sendDelay = new FaultInjectionRuleBuilder(
                id: "sendDelay",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.SendDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            FaultInjectionRule sendDelay2 = new FaultInjectionRuleBuilder(
                id: "sendDelay2",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region2)
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.SendDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { sendDelay, sendDelay2 };
            FaultInjector faultInjector = new FaultInjector(rules);

            sendDelay.Disable();
            sendDelay2.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string>() { region1, region2, region3 },
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50),
                        enableMultiWriteRegionHedge: true)
                };

                CosmosIntegrationTestObject CosmosIntegrationTestObject = new CosmosIntegrationTestObject
                {
                    Id = "deleteMe",
                    Pk = "MMWrite",
                    Other = "test"
                };

                try
                {
                    await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(
                        CosmosIntegrationTestObject.Id,
                        new PartitionKey(CosmosIntegrationTestObject.Pk));
                }
                catch (Exception)
                {
                    // Ignore
                }

                sendDelay.Enable();
                sendDelay2.Enable();

                ItemResponse<CosmosIntegrationTestObject> ir = await container.CreateItemAsync<CosmosIntegrationTestObject>(
                    CosmosIntegrationTestObject,
                    requestOptions: requestOptions);

                sendDelay.Disable();
                sendDelay2.Disable();

                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);
                Assert.IsTrue(traceDiagnostic.ToString()
                    .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        public async Task AvailabilityStrategyMultiMasterWriteAfterStepTest()
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDelay",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            FaultInjectionRule responseDelay2 = new FaultInjectionRuleBuilder(
                id: "responseDelay2",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region2)
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay, responseDelay2 };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();
            responseDelay2.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string>() { region1, region2, region3 },
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50),
                        enableMultiWriteRegionHedge: true)
                };

                CosmosIntegrationTestObject CosmosIntegrationTestObject = new CosmosIntegrationTestObject
                {
                    Id = "deleteMe",
                    Pk = "MMWrite",
                    Other = "test"
                };

                try
                {
                    await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(
                        CosmosIntegrationTestObject.Id,
                        new PartitionKey(CosmosIntegrationTestObject.Pk));
                }
                catch (Exception)
                {
                    // Ignore
                }

                responseDelay.Enable();
                responseDelay2.Enable();

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> ir = await container.CreateItemAsync<CosmosIntegrationTestObject>(
                    CosmosIntegrationTestObject,
                    requestOptions: requestOptions);
                }
                catch (CosmosException ex)
                {
                    Assert.AreEqual(HttpStatusCode.Conflict, ex.StatusCode);

                    CosmosTraceDiagnostics traceDiagnostic = ex.Diagnostics as CosmosTraceDiagnostics;
                    Assert.IsNotNull(traceDiagnostic);
                    Assert.IsTrue(traceDiagnostic.ToString()
                        .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));
                }
                finally
                {
                    responseDelay.Disable();
                    responseDelay2.Disable();
                }
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        public async Task AvailabilityStrategyWithCancellationTokenThrowsExceptionTest()
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region1)
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(6000))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .WithHitLimit(2)
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { responseDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            responseDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string>() { region1, region2 },
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                        threshold: TimeSpan.FromMilliseconds(300),
                        thresholdStep: null),
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                CancellationTokenSource cts = new CancellationTokenSource();
                cts.Cancel();

                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                //warm up connections read
                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                CosmosOperationCanceledException cancelledException = await Assert.ThrowsExceptionAsync<CosmosOperationCanceledException>(() =>
                        container.ReadItemAsync<CosmosIntegrationTestObject>(
                            "testId",
                            new PartitionKey("pk"), cancellationToken: cts.Token
                    ));
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        public async Task HedgingCancellationTokenHandling()
        {
            List<FeedRange> feedRanges = (List<FeedRange>)await this.container.GetFeedRangesAsync();
            Assert.IsTrue(feedRanges.Any());

            try
            {
                await this.container.DeleteItemAsync<CosmosIntegrationTestObject>("deleteMe", new PartitionKey("MMWrite"));
            }
            catch (Exception) { }


            FaultInjectionRule sendDelay = new FaultInjectionRuleBuilder(
                             id: "sendDelay",
                             condition:
                                 new FaultInjectionConditionBuilder()
                                     .WithRegion(region1)
                                     .WithOperationType(FaultInjectionOperationType.CreateItem)
                                     .Build(),
                            result:
                                FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.SendDelay)
                                    .WithDelay(TimeSpan.FromMilliseconds(8000))
                                    .Build())
                            .WithDuration(TimeSpan.FromMinutes(90))
                            .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { sendDelay };
            FaultInjector faultInjector = new FaultInjector(rules);

            sendDelay.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ApplicationPreferredRegions = new List<string>() { region1, region2 },
                Serializer = this.cosmosSystemTextJsonSerializer,
                RequestTimeout = TimeSpan.FromMilliseconds(5000)
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                ItemResponse<CosmosIntegrationTestObject> _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));

                sendDelay.Enable();

                CancellationTokenSource cts = new CancellationTokenSource();
                cts.CancelAfter(TimeSpan.FromSeconds(5)); // Cancellation token expiry time is 5 seconds.

                ItemRequestOptions requestOptions = new ItemRequestOptions
                {
                    AvailabilityStrategy = new CrossRegionHedgingAvailabilityStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50),
                        enableMultiWriteRegionHedge: true)
                };

                CosmosIntegrationTestObject CosmosIntegrationTestObject = new CosmosIntegrationTestObject
                {
                    Id = "deleteMe",
                    Pk = "MMWrite",
                    Other = "test"
                };

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> ir = await container.CreateItemAsync<CosmosIntegrationTestObject>(
                    CosmosIntegrationTestObject,
                    requestOptions: requestOptions,
                    cancellationToken: cts.Token);

                    CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                    Assert.IsNotNull(traceDiagnostic);
                    Assert.IsTrue(traceDiagnostic.ToString()
                        .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));
                }
                catch (CosmosException ex)
                {
                    Assert.Fail(ex.Message);
                }


                sendDelay.Disable();
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        public async Task UpsertRequestOptionsTest()
        {
            FaultInjectionRule responseDelay = new FaultInjectionRuleBuilder(
                id: "responseDely",
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithRegion(region2)
                        .WithOperationType(FaultInjectionOperationType.Batch)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(600))
                        .Build())
                .WithDuration(TimeSpan.FromMinutes(90))
                .WithHitLimit(2)
                .Build();

            responseDelay.Disable();

            FaultInjector injector = new FaultInjector(new List<FaultInjectionRule>() { responseDelay });

            CosmosClient client = new CosmosClient(
                this.connectionString,
                new CosmosClientOptions()
                {
                    ApplicationPreferredRegions = new List<string> { region2, region1 },
                    AllowBulkExecution = true,
                    Serializer = this.cosmosSystemTextJsonSerializer,
                    FaultInjector = injector,
                    AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                        threshold: TimeSpan.FromMilliseconds(100),
                        thresholdStep: TimeSpan.FromMilliseconds(50),
                        enableMultiWriteRegionHedge: false)
                });

            Container container = client.GetContainer(
                MultiRegionSetupHelpers.dbName, 
                MultiRegionSetupHelpers.containerName);

            _ = await container.ReadContainerAsync();

            CosmosIntegrationTestObject test = new CosmosIntegrationTestObject()
            {
                Id = "testId",
                Pk = "pk",
                Other = "moreInfo" + DateTime.Now.ToString()
            };

            responseDelay.Enable();

            AvailabilityStrategy writeStrat = AvailabilityStrategy.CrossRegionHedgingStrategy(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(50),
                true);

            ItemRequestOptions options = new ItemRequestOptions()
            {
                AvailabilityStrategy = writeStrat,
            };

            try
            {
                ItemResponse<CosmosIntegrationTestObject> ir = await container.UpsertItemAsync<CosmosIntegrationTestObject>(
                    test,
                    requestOptions: options);
                CosmosTraceDiagnostics traceDiagnostic = ir.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);
                Assert.IsTrue(traceDiagnostic.ToString()
                    .Contains($"\"Hedge Context\":[\"{region2}\",\"{region1}\"]"));
                Assert.IsTrue((int)ir.StatusCode < 400);
            }
            catch (CosmosException ex)
            {
                Assert.Fail(ex.Message);
                throw;
            }
            finally
            {
                responseDelay.Disable();
            }
        }

        /// <summary>
        /// Comparison-only transport wrapper retained for reproducing the synthetic 410/1022 path.
        /// It mutates a completed successful response, so it must not be assigned to
        /// <see cref="CosmosClientOptions.TransportClientHandlerFactory"/> for the production-faithful test.
        /// </summary>
        private static TransportClient CreatePostResultLeaseNotFoundTransportClient(TransportClient transport)
        {
            return new TransportClientWrapper(
                transport,
                interceptorAfterResult: (request, storeResponse) =>
                {
                    if (request.OperationType == OperationType.Read)
                    {
                        storeResponse.Status = (int)StatusCodes.Gone;
                        storeResponse.Headers.Set(
                            WFConstants.BackendHeaders.SubStatus,
                            ((int)SubStatusCodes.LeaseNotFound).ToString(CultureInfo.InvariantCulture));
                    }

                    return storeResponse;
                });
        }

        private static async Task HandleChangesAsync(
            ChangeFeedProcessorContext context,
            IReadOnlyCollection<CosmosIntegrationTestObject> changes,
            CancellationToken cancellationToken)
        {
            if (context.Diagnostics.GetClientElapsedTime() > TimeSpan.FromSeconds(1))
            {
                Assert.Fail("Change Feed Processor took too long");
            }

            CosmosTraceDiagnostics traceDiagnostic = context.Diagnostics as CosmosTraceDiagnostics;
            Assert.IsNotNull(traceDiagnostic);
            Assert.IsTrue(traceDiagnostic.ToString()
                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\"]"));
            await Task.Delay(1);
        }

        private static async Task HandleChangesStepAsync(
            ChangeFeedProcessorContext context,
            IReadOnlyCollection<CosmosIntegrationTestObject> changes,
            CancellationToken cancellationToken)
        {
            if (context.Diagnostics.GetClientElapsedTime() > TimeSpan.FromSeconds(1))
            {
                Assert.Fail("Change Feed Processor took too long");
            }
            
            CosmosTraceDiagnostics traceDiagnostic = context.Diagnostics as CosmosTraceDiagnostics;
            Assert.IsNotNull(traceDiagnostic);
            Assert.IsTrue(traceDiagnostic.ToString()
                .Contains($"\"Hedge Context\":[\"{region1}\",\"{region2}\",\"{region3}\"]"));
            await Task.Delay(1);
        }

        /// <summary>
        /// E2E test: Verifies the full hub region discovery flow with hedging enabled.
        /// The primary request goes through 2× 404/1002 → hub header set → 403/3 (non-hub)
        /// → retry delayed → hedging triggers. The hedge request picks up the hub region
        /// header from the shared CrossRegionAvailabilityContext, goes through its own
        /// 403/3 discovery, and eventually succeeds via the real backend.
        ///
        /// Flow:
        /// 1. Primary: 1st attempt → no hub header → 404/1002
        /// 2. Primary: 2nd attempt → no hub header → 404/1002
        ///    ── ClientRetryPolicy sets addHubRegionProcessingOnlyHeader = true
        ///    ── Shared CrossRegionAvailabilityContext flag set to true
        /// 3. Primary: 3rd attempt → hub header present → 403/3 (WriteForbidden, non-hub)
        /// 4. Primary: 4th attempt → hub header present → delayed (exceeds hedge threshold)
        ///    ── Hedging triggers: hedge clone created from shared-context request
        /// 5. Hedge: 1st attempt → hub header present (from shared context) → 403/3
        /// 6. Hedge: 2nd attempt → hub header present → passthrough to real backend → 200 OK
        ///
        /// Key assertions:
        /// - At least 2 requests without hub header (404/1002 discovery phase)
        /// - Primary set hub header after 2× 404/1002
        /// - Hedge request has hub header from shared CrossRegionAvailabilityContext
        /// - At least one 403/3 was returned
        /// - Diagnostics contain Hedge Context (hedging occurred)
        /// </summary>
        [TestMethod]
        [TestCategory("MultiRegion")]
        [Owner("aavasthy")]
        [Description("Full flow: 2x 404/1002 -> hub header -> 403/3 -> hedge picks up hub header -> 403/3 -> success. " +
                     "Proves CrossRegionAvailabilityContext propagates hub header from primary to hedge mid-flight.")]
        public async Task AvailabilityStrategy_HedgePicksUpHubHeaderAfter_404_1002_And_403_3()
        {
            // ── Tracking counters (thread-safe for concurrent primary + hedge) ──
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, "False");
            int noHubHeaderRequestCount = 0;
            int hubHeaderRequestCount = 0;
            int return403Count = 0;
            bool primarySetHubHeader = false;
            bool hedgeHadHubHeader = false;

            HttpClientHandlerHelper httpHandler = new HttpClientHandlerHelper
            {
                RequestCallBack = async (request, cancellationToken) =>
                {
                    // Only intercept document read requests (GET /docs/)
                    if (request.Method != HttpMethod.Get
                        || request.RequestUri == null
                        || !request.RequestUri.AbsolutePath.Contains("/docs/"))
                    {
                        return null; // Non-doc requests pass through to real backend
                    }

                    bool hasHubHeader = request.Headers
                        .TryGetValues(
                            HttpConstants.HttpHeaders.ShouldProcessOnlyInHubRegion,
                            out IEnumerable<string> values)
                        && values.Any();

                    // ════════════════════════════════════════════════════════════
                    // Phase 1: No hub header → return 404/1002
                    // Primary's first 2 attempts land here. After 2× 404/1002,
                    // ClientRetryPolicy sets addHubRegionProcessingOnlyHeader = true
                    // AND sharedContext.ShouldAddHubRegionProcessingOnlyHeader = true.
                    // ════════════════════════════════════════════════════════════
                    if (!hasHubHeader)
                    {
                        // Explicitly verify no hub header on these early requests.
                        Assert.IsFalse(
                            hasHubHeader,
                            "Phase 1 requests must NOT have the hub region header (hub discovery has not triggered yet).");

                        Interlocked.Increment(ref noHubHeaderRequestCount);

                        HttpResponseMessage notFoundResponse = new HttpResponseMessage(HttpStatusCode.NotFound)
                        {
                            Content = new StringContent(
                                JsonConvert.SerializeObject(new { code = "NotFound", message = "Simulated 404/1002" }),
                                Encoding.UTF8,
                                "application/json")
                        };
                        notFoundResponse.Headers.Add("x-ms-substatus", "1002");
                        notFoundResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                        notFoundResponse.Headers.Add("x-ms-request-charge", "1.0");

                        return notFoundResponse;
                    }

                    // ════════════════════════════════════════════════════════════
                    // Phase 2+: Hub header IS present.
                    // Sequence the responses using an atomic counter so we can
                    // distinguish primary retries from hedge requests.
                    // ════════════════════════════════════════════════════════════
                    int hubReqNum = Interlocked.Increment(ref hubHeaderRequestCount);

                    if (hubReqNum == 1)
                    {
                        // ── Primary's 3rd attempt (hub header present) ──
                        // Explicitly verify the hub region header is present on the primary's first hub-aware request.
                        Assert.IsTrue(
                            hasHubHeader,
                            "Primary's 3rd attempt (hubReqNum == 1) MUST have the hub region header after 2x 404/1002.");

                        // Return 403/3 (WriteForbidden) to simulate hitting a non-hub region.
                        primarySetHubHeader = true;
                        Interlocked.Increment(ref return403Count);

                        HttpResponseMessage forbiddenResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
                        {
                            Content = new StringContent(
                                JsonConvert.SerializeObject(new { code = "Forbidden", message = "Simulated 403/3 - not hub region" }),
                                Encoding.UTF8,
                                "application/json")
                        };
                        forbiddenResponse.Headers.Add("x-ms-substatus", ((int)SubStatusCodes.WriteForbidden).ToString());
                        forbiddenResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                        forbiddenResponse.Headers.Add("x-ms-request-charge", "1.0");

                        return forbiddenResponse;
                    }

                    if (hubReqNum == 2)
                    {
                        // ── Primary's 4th attempt (retry after 403/3) ──
                        // Explicitly verify the hub region header persists across retries.
                        Assert.IsTrue(
                            hasHubHeader,
                            "Primary's 4th attempt (hubReqNum == 2) MUST still have the hub region header on retry after 403/3.");

                        // Delay indefinitely until cancelled — this exceeds the hedge threshold
                        // and triggers CrossRegionHedgingAvailabilityStrategy to launch a hedge.
                        TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>();
                        using (cancellationToken.Register(() => tcs.TrySetResult(true)))
                        {
                            await tcs.Task;
                        }

                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }

                    // ════════════════════════════════════════════════════════════
                    // hubReqNum >= 3: This is a HEDGE request.
                    // It has the hub header because Clone() shallow-copies
                    // Properties, and the shared CrossRegionAvailabilityContext
                    // flag was set by the primary's ClientRetryPolicy.
                    // ════════════════════════════════════════════════════════════

                    // Explicitly verify the hub region header is present on the hedge request.
                    Assert.IsTrue(
                        hasHubHeader,
                        "Hedge request (hubReqNum >= 3) MUST carry the hub region header. " +
                        "This proves CrossRegionAvailabilityContext propagated the flag from primary to hedge.");

                    hedgeHadHubHeader = true;

                    // Return 403/3 once for the hedge so it also exercises
                    // the WriteForbidden discovery flow independently.
                    if (Interlocked.Increment(ref return403Count) <= 2)
                    {
                        HttpResponseMessage hedgeForbidden = new HttpResponseMessage(HttpStatusCode.Forbidden)
                        {
                            Content = new StringContent(
                                JsonConvert.SerializeObject(new { code = "Forbidden", message = "Simulated 403/3 from hedge" }),
                                Encoding.UTF8,
                                "application/json")
                        };
                        hedgeForbidden.Headers.Add("x-ms-substatus", ((int)SubStatusCodes.WriteForbidden).ToString());
                        hedgeForbidden.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                        hedgeForbidden.Headers.Add("x-ms-request-charge", "1.0");

                        return hedgeForbidden;
                    }

                    // Hedge's retry after 403/3 → passthrough to real backend → 200 OK
                    return null;
                }
            };

            CosmosClientOptions clientOptions = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                ApplicationPreferredRegions = new List<string> { region1, region2 },
                ConsistencyLevel = Cosmos.ConsistencyLevel.Session,
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                    threshold: TimeSpan.FromMilliseconds(1000),
                    thresholdStep: TimeSpan.FromMilliseconds(500)),
                HttpClientFactory = () => new HttpClient(httpHandler)
            };

            using CosmosClient cosmosClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: clientOptions);
            Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

            ItemResponse<CosmosIntegrationTestObject> response =
                await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    "testId", new PartitionKey("pk"));

            // ── Assertions ──

            // Operation succeeded end-to-end
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsNotNull(response.Resource);

            // Phase 1: At least 2 requests without hub header triggered hub discovery
            Assert.IsTrue(noHubHeaderRequestCount >= 2,
                $"Expected at least 2 requests without hub header (404/1002 phase), got {noHubHeaderRequestCount}.");

            // Phase 2: Primary set the hub header after 2× 404/1002
            Assert.IsTrue(primarySetHubHeader,
                "Primary request must have hub header set after 2x 404/1002 (3rd attempt).");

            // KEY ASSERTION: Hedge request had the hub region header
            // This proves CrossRegionAvailabilityContext propagation from primary to hedge mid-flight.
            Assert.IsTrue(hedgeHadHubHeader,
                "Hedge request MUST have the hub region header from the shared CrossRegionAvailabilityContext. " +
                "This proves the hub header propagates from primary to hedged request during mid-flight.");

            // At least one 403/3 was observed (primary and/or hedge exercised discovery)
            Assert.IsTrue(return403Count >= 1,
                $"Expected at least 1 WriteForbidden (403/3) response, got {return403Count}.");

            // Diagnostics confirm hedging occurred
            CosmosTraceDiagnostics traceDiagnostics = response.Diagnostics as CosmosTraceDiagnostics;
            Assert.IsNotNull(traceDiagnostics);
            Assert.IsTrue(
                traceDiagnostics.ToString().Contains("Hedge Context"),
                "Diagnostics must contain Hedge Context confirming hedging was triggered.");
        }
    }
}
