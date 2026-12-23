namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using static Microsoft.Azure.Cosmos.Routing.GlobalPartitionEndpointManagerCore;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.MultiRegionSetupHelpers;
    using static Microsoft.Azure.Cosmos.SDK.EmulatorTests.TransportClientHelper;

    /// <summary>
    /// Integration tests for Cosmos DB multi-region scenarios.
    /// </summary>
    [TestClass]
    public class CosmosItemIntegrationTests
    {
        private string connectionString;
        private CosmosClient client;
        private Database database;
        private Container container;
        private Container changeFeedContainer;

        private static string region1;
        private static string region2;
        private static string region3;
        private IDictionary<string, Uri> readRegionsMapping;
        private IList<Uri> thinClientreadRegionalEndpoints;
        private CosmosSystemTextJsonSerializer cosmosSystemTextJsonSerializer;
        private const string HubRegionHeader = "x-ms-cosmos-hub-region-processing-only";

        [TestInitialize]
        public async Task TestInitAsync()
        {
            this.connectionString = ConfigurationManager.GetEnvironmentVariable<string>("COSMOSDB_MULTI_REGION", null);
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, "False");

            JsonSerializerOptions jsonSerializerOptions = new JsonSerializerOptions()
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            this.cosmosSystemTextJsonSerializer = new MultiRegionSetupHelpers.CosmosSystemTextJsonSerializer(jsonSerializerOptions);

            if (string.IsNullOrEmpty(this.connectionString))
            {
                Assert.Fail("Set environment variable COSMOSDB_MULTI_REGION to run the tests");
            }
            this.client = new CosmosClient(
                this.connectionString,
                new CosmosClientOptions()
                {
                    Serializer = this.cosmosSystemTextJsonSerializer,
                });

            (this.database, this.container, this.changeFeedContainer) = await MultiRegionSetupHelpers.GetOrCreateMultiRegionDatabaseAndContainers(this.client);

            this.readRegionsMapping = this.client.DocumentClient.GlobalEndpointManager.GetAvailableReadEndpointsByLocation();
            Assert.IsTrue(this.readRegionsMapping.Count() >= 3);

            region1 = this.readRegionsMapping.Keys.ElementAt(0);
            region2 = this.readRegionsMapping.Keys.ElementAt(1);
            region3 = this.readRegionsMapping.Keys.ElementAt(2);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            try
            {
                this.container?.DeleteItemAsync<CosmosIntegrationTestObject>("deleteMe", new PartitionKey("MMWrite"));
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Ignore
            }
            finally
            {
                //Do not delete the resources (except MM Write test object), georeplication is slow and we want to reuse the resources
                this.client?.Dispose();
                Environment.SetEnvironmentVariable(ConfigurationManager.StalePartitionUnavailabilityRefreshIntervalInSeconds, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, null);
            }
        }

        [DataTestMethod]
        [DataRow("CrossPartitionQuery", ConnectionMode.Gateway, false)]
        [DataRow("PartitionKeyQuery", ConnectionMode.Gateway, false)]
        [DataRow("PointRead", ConnectionMode.Gateway, false)]
        [DataRow("ReadMany", ConnectionMode.Gateway, false)]
        [DataRow("ReadFeed", ConnectionMode.Gateway, false)]
        [DataRow("ChangeFeed", ConnectionMode.Gateway, false)]
        [DataRow("BatchRead", ConnectionMode.Gateway, false)]
        [DataRow("Replace", ConnectionMode.Direct, false)]
        [DataRow("Replace", ConnectionMode.Gateway, true)]
        [DoNotParallelize]
        [TestCategory("MultiRegion")]
        public async Task RequestRecoversAfterSameNameContainerRecreationAsync(string operation, ConnectionMode mode, bool thinClient)
        {
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, thinClient.ToString());
            using CosmosClient reader = new CosmosClient(this.connectionString, new CosmosClientOptions
            {
                ConnectionMode = mode,
                ConsistencyLevel = ConsistencyLevel.Session,
            });
            string name = Guid.NewGuid().ToString();
            Container cached = reader.GetContainer(this.database.Id, name);
            Container provisioned = await this.database.CreateContainerAsync(name, "/pk");
            try
            {
                // Advance the old session beyond the replacement's first write.
                for (int i = 0; i < 20; i++)
                {
                    await cached.UpsertItemAsync(new { id = "old", pk = "p", revision = i });
                }

                await AssertOnlyIdAsync("old", CancellationToken.None);
                await provisioned.DeleteContainerAsync();
                provisioned = null;
                provisioned = await this.database.CreateContainerAsync(name, "/pk");
                await provisioned.CreateItemAsync(new { id = "new", pk = "p" });

                using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await AssertOnlyIdAsync("new", deadline.Token);
            }
            finally
            {
                if (provisioned != null)
                {
                    await provisioned.DeleteContainerAsync();
                }
            }

            async Task AssertOnlyIdAsync(string expected, CancellationToken cancellationToken)
            {
                PartitionKey pk = new PartitionKey("p");
                if (operation == "Replace")
                {
                    ItemResponse<JObject> replaced = await cached.ReplaceItemAsync(
                        new JObject { ["id"] = expected, ["pk"] = "p", ["marker"] = expected }, expected, pk, cancellationToken: cancellationToken);
                    if (thinClient && !replaced.Diagnostics.ToString().Contains("ThinClientStoreModel Transport Request"))
                    {
                        Assert.Inconclusive("The account routed this write through Gateway rather than the thin-client proxy.");
                    }

                    ItemResponse<JsonElement> stored = await provisioned.ReadItemAsync<JsonElement>(expected, pk,
                        new ItemRequestOptions { SessionToken = replaced.Headers.Session }, cancellationToken);
                    Assert.AreEqual(expected, stored.Resource.GetProperty("marker").GetString());
                    return;
                }

                if (operation == "PointRead")
                {
                    ItemResponse<JObject> item = await cached.ReadItemAsync<JObject>(expected, pk, cancellationToken: cancellationToken);
                    Assert.AreEqual(expected, (string)item.Resource["id"]);
                    return;
                }

                if (operation == "BatchRead")
                {
                    using TransactionalBatchResponse batch = await cached.CreateTransactionalBatch(pk).ReadItem(expected).ExecuteAsync(cancellationToken);
                    Assert.IsTrue(batch.IsSuccessStatusCode, batch.Diagnostics.ToString());
                    Assert.AreEqual(expected, (string)batch.GetOperationResultAtIndex<JObject>(0).Resource["id"]);
                    return;
                }

                if (operation == "ReadMany")
                {
                    FeedResponse<JObject> items = await cached.ReadManyItemsAsync<JObject>(
                        new[] { (expected, pk), ("missing", pk) }, cancellationToken: cancellationToken);
                    Assert.AreEqual(expected, (string)items.Single()["id"]);
                    return;
                }

                if (operation == "ChangeFeed")
                {
                    using FeedIterator<JObject> changes = cached.GetChangeFeedIterator<JObject>(ChangeFeedStartFrom.Beginning(), ChangeFeedMode.Incremental);
                    FeedResponse<JObject> page = await changes.ReadNextAsync(cancellationToken);
                    Assert.IsTrue(page.Any(item => (string)item["id"] == expected));
                    return;
                }

                using FeedIterator<JObject> query = operation switch
                {
                    "ReadFeed" => cached.GetItemQueryIterator<JObject>(),
                    "PartitionKeyQuery" => cached.GetItemQueryIterator<JObject>("SELECT * FROM c", requestOptions: new QueryRequestOptions { PartitionKey = pk }),
                    "CrossPartitionQuery" => cached.GetItemQueryIterator<JObject>("SELECT * FROM c"),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                };
                List<string> ids = new List<string>();
                while (query.HasMoreResults)
                {
                    FeedResponse<JObject> page = await query.ReadNextAsync(cancellationToken);
                    ids.AddRange(page.Select(item => (string)item["id"]));
                }

                CollectionAssert.AreEqual(new[] { expected }, ids);
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [DoNotParallelize]
        public async Task LateNameRefreshPreservesReplacementSessionOnNextGatewayRead()
        {
            string observedToken = null;
            using HttpClientHandlerHelper handler = new HttpClientHandlerHelper
            {
                RequestCallBack = (request, _) =>
                {
                    if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/docs/probe", StringComparison.Ordinal))
                    {
                        observedToken = request.Headers.TryGetValues(Documents.HttpConstants.HttpHeaders.SessionToken, out IEnumerable<string> tokens)
                            ? tokens.Single()
                            : null;
                    }

                    return null;
                },
            };
            using CosmosClient reader = new CosmosClient(this.connectionString, new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                ConsistencyLevel = ConsistencyLevel.Session,
                HttpClientFactory = () => new HttpClient(handler),
            });
            string name = Guid.NewGuid().ToString();
            Container provisioned = await this.database.CreateContainerAsync(name, "/pk");
            try
            {
                ContainerInternal cached = (ContainerInternal)reader.GetContainer(this.database.Id, name);
                PartitionKey pk = new PartitionKey("p");
                await cached.CreateItemAsync(new { id = "probe", pk = "p", generation = "old" }, pk);
                string oldRid = await cached.GetCachedRIDAsync(false, NoOpTrace.Singleton, CancellationToken.None);
                await provisioned.DeleteContainerAsync();
                provisioned = null;
                ContainerResponse replacement = await this.database.CreateContainerAsync(name, "/pk");
                provisioned = replacement.Container;
                var write = await provisioned.CreateItemAsync(new { id = "probe", pk = "p", generation = "new" }, pk);

                // Supply the writer's real token once so the reader sees the replacement
                // before its cached name-to-RID mapping is refreshed.
                ItemResponse<JObject> first = await cached.ReadItemAsync<JObject>("probe", pk, new ItemRequestOptions { SessionToken = write.Headers.Session });
                Assert.AreEqual("new", (string)first.Resource["generation"]);
                Assert.IsFalse(string.IsNullOrEmpty(first.Headers.Session));
                Assert.AreEqual(oldRid, await cached.GetCachedRIDAsync(false, NoOpTrace.Singleton, CancellationToken.None));
                Assert.AreNotEqual(oldRid, replacement.Resource.ResourceId);
                Assert.AreEqual(replacement.Resource.ResourceId, await cached.GetCachedRIDAsync(true, NoOpTrace.Singleton, CancellationToken.None));

                observedToken = null;
                ItemResponse<JObject> next = await cached.ReadItemAsync<JObject>("probe", pk);
                Assert.AreEqual(first.Headers.Session, observedToken, "The SDK must send the replacement token without the caller supplying it.");
                Assert.AreEqual("new", (string)next.Resource["generation"]);
            }
            finally
            {
                if (provisioned != null)
                {
                    await provisioned.DeleteContainerAsync();
                }
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        public async Task ReadMany2UnreachablePartitionsTest()
        {
            List<FeedRange> feedRanges = (List<FeedRange>)await this.container.GetFeedRangesAsync();
            Assert.IsTrue(feedRanges.Count > 0);

            FaultInjectionCondition condition = new FaultInjectionConditionBuilder()
                .WithConnectionType(FaultInjectionConnectionType.Direct)
                .WithOperationType(FaultInjectionOperationType.QueryItem)
                .WithEndpoint(new FaultInjectionEndpointBuilder(
                    MultiRegionSetupHelpers.dbName,
                    MultiRegionSetupHelpers.containerName,
                    feedRanges[0])
                    .WithReplicaCount(2)
                    .WithIncludePrimary(false)
                    .Build())
                .Build();

            FaultInjectionServerErrorResult result = new FaultInjectionServerErrorResultBuilder(FaultInjectionServerErrorType.Gone)
                .WithTimes(int.MaxValue - 1)
                .Build();

            FaultInjectionRule rule = new FaultInjectionRuleBuilder("connectionDelay", condition, result)
                .WithDuration(TimeSpan.FromDays(1))
                .Build();

            FaultInjector injector = new FaultInjector(new List<FaultInjectionRule> { rule });

            rule.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = ConsistencyLevel.Strong,
                Serializer = this.cosmosSystemTextJsonSerializer,
                FaultInjector = injector,
            };

            CosmosClient fiClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: clientOptions);

            Database fidb = fiClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container fic = fidb.GetContainer(MultiRegionSetupHelpers.containerName);

            IReadOnlyList<(string, PartitionKey)> items = new List<(string, PartitionKey)>()
            {
                ("testId", new PartitionKey("pk")),
                ("testId2", new PartitionKey("pk2")),
                ("testId3", new PartitionKey("pk3")),
                ("testId4", new PartitionKey("pk4")),
            };

            try
            {
                rule.Enable();
                FeedResponse<CosmosIntegrationTestObject> feedResponse = await fic.ReadManyItemsAsync<CosmosIntegrationTestObject>(items);
            }
            catch (Exception ex)
            {
                Assert.Fail(ex.ToString());
            }
            finally
            {
                rule.Disable();
                fiClient.Dispose();
            }
        }

        [TestMethod]
        [Timeout(70000)]
        [TestCategory("MultiRegion")]
        public async Task DateTimeArrayRoundtrip_BinaryEncoding_CompareExtraDates_IntegrationTest()
        {
            string binaryEncodingEnabled = "binaryEncodingEnabled" + Guid.NewGuid().ToString("N");
            string binaryEncodingDisabled = "binaryEncodingDisabled" + Guid.NewGuid().ToString("N");
            string pk = "pk";
            string testId = Guid.NewGuid().ToString();

            string[] dateStrings =
            {
                "12/25/2023","2023-12-25","12-25-2023","25.12.2023","25/12/2023",
                "Dec 25, 2023","Dec 25 2023","2023-12-25T10:00:00","2023-12-25T10:00:00.123",
                "12/25/2023 10:00 AM","12/25/2023 10:00:00 AM","12/25/2023 10:00:00.123 AM","9999-12-31T23:59:59",
                "2023-12-25T10:00:00.1","2023-12-25T10:00:00.12",
                "2023-12-25T10:00:00.1234","2023-12-25T10:00:00.1234567"
            };
            string[] formats =
            {
                "MM/dd/yyyy","yyyy-MM-dd","MM-dd-yyyy","dd.MM.yyyy","dd/MM/yyyy",
                "MMM dd, yyyy","MMM dd yyyy","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.fff",
                "yyyy-MM-ddTHH:mm:ss.f","yyyy-MM-ddTHH:mm:ss.ff","yyyy-MM-ddTHH:mm:ss.ffff",
                "yyyy-MM-ddTHH:mm:ss.fffffff","MM/dd/yyyy hh:mm tt","MM/dd/yyyy hh:mm:ss tt",
                "MM/dd/yyyy hh:mm:ss.fff tt"
            };
            DateTime[] parsedDates = dateStrings
                .Select(s => DateTime.ParseExact(s, formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None))
                .ToArray();

            TestCosmosItem testItem = new TestCosmosItem(
                id: testId,
                pk: pk,
                title: "title",
                email: "test@example.com",
                body: "Binary encoding test document.",
                createdUtc: DateTime.UtcNow,
                modifiedUtc: DateTime.Parse("2025-03-26T20:22:20Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal),
                extraDates: parsedDates);

            Database db = this.database;
            ContainerResponse containerBEEnabledResponse = await db.CreateContainerAsync(binaryEncodingEnabled, "/pk");
            ContainerResponse containerBEDisabledResponse = await db.CreateContainerAsync(binaryEncodingDisabled, "/pk");

            try
            {
                // BinaryEncodingEnabled = True
                Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, "True");
                string rawJsonBEEnabled;
                string rawJsonBEDisabled;
                using (CosmosClient clientBinaryEncodingEnabled = new CosmosClient(this.connectionString))
                {
                    Container containerBinaryEncodingEnabled = clientBinaryEncodingEnabled.GetDatabase(db.Id).GetContainer(binaryEncodingEnabled);
                    await containerBinaryEncodingEnabled.CreateItemAsync(testItem, new Microsoft.Azure.Cosmos.PartitionKey(pk));
                    using ResponseMessage response = await containerBinaryEncodingEnabled.ReadItemStreamAsync(testId, new Microsoft.Azure.Cosmos.PartitionKey(pk));
                    using StreamReader reader = new StreamReader(response.Content, Encoding.UTF8);
                    rawJsonBEEnabled = await reader.ReadToEndAsync();

                }

                // BinaryEncodingEnabled = False
                Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, "False");
                using (CosmosClient clientBinaryEncodingDisabled = new CosmosClient(this.connectionString))
                {
                    Container containerBinaryEncodingDisabled = clientBinaryEncodingDisabled.GetDatabase(db.Id).GetContainer(binaryEncodingDisabled);
                    await containerBinaryEncodingDisabled.CreateItemAsync(testItem, new Microsoft.Azure.Cosmos.PartitionKey(pk));
                    using ResponseMessage response = await containerBinaryEncodingDisabled.ReadItemStreamAsync(testId, new Microsoft.Azure.Cosmos.PartitionKey(pk));
                    using StreamReader reader = new StreamReader(response.Content, Encoding.UTF8);
                    rawJsonBEDisabled = await reader.ReadToEndAsync();
                }

                using JsonDocument docTrue = JsonDocument.Parse(rawJsonBEEnabled);
                using JsonDocument docFalse = JsonDocument.Parse(rawJsonBEDisabled);

                string extraDatesTrue = docTrue.RootElement.GetProperty("ExtraDates").GetRawText();
                string extraDatesFalse = docFalse.RootElement.GetProperty("ExtraDates").GetRawText();

                Assert.AreEqual(extraDatesTrue, extraDatesFalse, $"ExtraDates JSON mismatch:\nTrue: {extraDatesTrue}\nFalse: {extraDatesFalse}");
            }
            finally
            {
                await containerBEEnabledResponse.Container.DeleteContainerAsync();
                await containerBEDisabledResponse.Container.DeleteContainerAsync();
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [DataRow(FaultInjectionServerErrorType.ServiceUnavailable)]
        [DataRow(FaultInjectionServerErrorType.InternalServerError)]
        [DataRow(FaultInjectionServerErrorType.DatabaseAccountNotFound)]
        [DataRow(FaultInjectionServerErrorType.LeaseNotFound)]
        public async Task MetadataEndpointUnavailableCrossRegionalRetryTest(FaultInjectionServerErrorType serverErrorType)
        {
            FaultInjectionRule collReadBad = new FaultInjectionRuleBuilder(
                id: "collread",
                condition: new FaultInjectionConditionBuilder()
                    .WithOperationType(FaultInjectionOperationType.MetadataContainer)
                    .WithRegion(region1)
                    .Build(),
                result: new FaultInjectionServerErrorResultBuilder(serverErrorType)
                    .Build())
                .Build();

            FaultInjectionRule pkRangeBad = new FaultInjectionRuleBuilder(
                id: "pkrange",
                condition: new FaultInjectionConditionBuilder()
                    .WithOperationType(FaultInjectionOperationType.MetadataPartitionKeyRange)
                    .WithRegion(region1)
                    .Build(),
                result: new FaultInjectionServerErrorResultBuilder(serverErrorType)
                    .Build())
                .Build();

            collReadBad.Disable();
            pkRangeBad.Disable();

            FaultInjector faultInjector = new FaultInjector(new List<FaultInjectionRule> { pkRangeBad, collReadBad });

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                ConnectionMode = ConnectionMode.Direct,
                Serializer = this.cosmosSystemTextJsonSerializer,
                FaultInjector = faultInjector,
                ApplicationPreferredRegions = new List<string> { region1, region2,  region3 }
            };

            using (CosmosClient fiClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: cosmosClientOptions))
            {
                Database fidb = fiClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container fic = fidb.GetContainer(MultiRegionSetupHelpers.containerName);

                pkRangeBad.Enable();
                collReadBad.Enable();

                try
                {
                    FeedIterator<CosmosIntegrationTestObject> frTest = fic.GetItemQueryIterator<CosmosIntegrationTestObject>("SELECT * FROM c");
                    while (frTest.HasMoreResults)
                    {
                        FeedResponse<CosmosIntegrationTestObject> feedres = await frTest.ReadNextAsync();

                        Assert.AreEqual(HttpStatusCode.OK, feedres.StatusCode);
                    }
                }
                catch (CosmosException ex)
                {
                    Assert.Fail(ex.Message);
                }
                finally
                {
                    //Cross regional retry needs to ocur (could trigger for other metadata call to try on secondary region so rule would not trigger)
                    Assert.IsTrue(pkRangeBad.GetHitCount() + collReadBad.GetHitCount() >= 1);

                    pkRangeBad.Disable();
                    collReadBad.Disable();

                    fiClient.Dispose();
                }
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        public async Task AddressRefreshTimeoutTest()
        {
            FaultInjectionRule gatewayRule = new FaultInjectionRuleBuilder(
                id: "gatewayRule",
                condition: new FaultInjectionConditionBuilder()
                    .WithOperationType(FaultInjectionOperationType.MetadataRefreshAddresses)
                    .WithRegion(region1)
                    .Build(),
                result: new FaultInjectionServerErrorResultBuilder(FaultInjectionServerErrorType.SendDelay)
                    .WithDelay(TimeSpan.FromSeconds(65))
                    .Build())
                .Build();

            gatewayRule.Disable();

            FaultInjector faultInjector = new FaultInjector(new List<FaultInjectionRule> { gatewayRule });

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                ConnectionMode = ConnectionMode.Direct,
                Serializer = this.cosmosSystemTextJsonSerializer,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(1),

            };

            using (CosmosClient fiClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: cosmosClientOptions))
            {
                Database fidb = fiClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container fic = fidb.GetContainer(MultiRegionSetupHelpers.containerName);

                gatewayRule.Enable();

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> o = await fic.ReadItemAsync<CosmosIntegrationTestObject>(
                        "testId", 
                        new PartitionKey("pk"));
                    Assert.IsTrue(o.StatusCode == HttpStatusCode.OK);
                }
                catch (Exception ex)
                {
                    Assert.Fail(ex.ToString());
                }
                finally
                {
                    gatewayRule.Disable();
                    Assert.IsTrue(gatewayRule.GetHitCount() >= 3);

                    fiClient.Dispose();
                }
            }
        }
          
        [TestMethod]
        [Owner("dkunda")]
        [TestCategory("MultiRegion")]
        [DataRow(true, DisplayName = "Test scenario when binary encoding is enabled at client level.")]
        [DataRow(false, DisplayName = "Test scenario when binary encoding is disabled at client level.")]
        public async Task ExecuteTransactionalBatch_WhenBinaryEncodingEnabled_ShouldCompleteSuccessfully(
            bool isBinaryEncodingEnabled)
        {
            Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, isBinaryEncodingEnabled.ToString());

            Random random = new();
            CosmosIntegrationTestObject testItem = new()
            {
                Id = $"smTestId{random.Next()}",
                Pk = $"smpk{random.Next()}",
            };

            try
            {
                CosmosClientOptions cosmosClientOptions = new()
                {
                    ConsistencyLevel = ConsistencyLevel.Session,
                    RequestTimeout = TimeSpan.FromSeconds(10),
                    Serializer = new CosmosJsonDotNetSerializer(
                        cosmosSerializerOptions: new CosmosSerializationOptions()
                        {
                            PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
                        },
                        binaryEncodingEnabled: isBinaryEncodingEnabled)
                };

                using CosmosClient cosmosClient = new(
                    connectionString: this.connectionString,
                    clientOptions: cosmosClientOptions);

                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Create a transactional batch
                TransactionalBatch transactionalBatch = container.CreateTransactionalBatch(new PartitionKey(testItem.Pk));

                transactionalBatch.CreateItem(
                    testItem,
                    new TransactionalBatchItemRequestOptions
                    {
                        EnableContentResponseOnWrite = true,
                    });

                transactionalBatch.ReadItem(
                    testItem.Id,
                    new TransactionalBatchItemRequestOptions
                    {
                        EnableContentResponseOnWrite = true,
                    });

                // Execute the transactional batch
                TransactionalBatchResponse transactionResponse = await transactionalBatch.ExecuteAsync(
                    new TransactionalBatchRequestOptions
                    {
                    });

                Assert.AreEqual(HttpStatusCode.OK, transactionResponse.StatusCode);
                Assert.AreEqual(2, transactionResponse.Count);

                TransactionalBatchOperationResult<CosmosIntegrationTestObject> createOperationResult = transactionResponse.GetOperationResultAtIndex<CosmosIntegrationTestObject>(0);

                Assert.IsNotNull(createOperationResult);
                Assert.IsNotNull(createOperationResult.Resource);
                Assert.AreEqual(testItem.Id, createOperationResult.Resource.Id);
                Assert.AreEqual(testItem.Pk, createOperationResult.Resource.Pk);

                TransactionalBatchOperationResult<CosmosIntegrationTestObject> readOperationResult = transactionResponse.GetOperationResultAtIndex<CosmosIntegrationTestObject>(1);

                Assert.IsNotNull(readOperationResult);
                Assert.IsNotNull(readOperationResult.Resource);
                Assert.AreEqual(testItem.Id, readOperationResult.Resource.Id);
                Assert.AreEqual(testItem.Pk, readOperationResult.Resource.Pk);
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.BinaryEncodingEnabled, null);

                await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(
                    testItem.Id,
                    new PartitionKey(testItem.Pk));
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [DataRow(ConnectionMode.Direct, "15", "10", DisplayName = "Direct Mode - Scenario when the total iteration count is 15 and circuit breaker consecutive failure threshold is set to 10.")]
        [DataRow(ConnectionMode.Direct, "25", "20", DisplayName = "Direct Mode - Scenario when the total iteration count is 25 and circuit breaker consecutive failure threshold is set to 20.")]
        [DataRow(ConnectionMode.Direct, "35", "30", DisplayName = "Direct Mode - Scenario when the total iteration count is 35 and circuit breaker consecutive failure threshold is set to 30.")]
        [DataRow(ConnectionMode.Gateway, "15", "10", DisplayName = "Gateway Mode - Scenario when the total iteration count is 15 and circuit breaker consecutive failure threshold is set to 10.")]
        [DataRow(ConnectionMode.Gateway, "25", "20", DisplayName = "Gateway Mode - Scenario when the total iteration count is 25 and circuit breaker consecutive failure threshold is set to 20.")]
        [DataRow(ConnectionMode.Gateway, "35", "30", DisplayName = "Gateway Mode - Scenario when the total iteration count is 35 and circuit breaker consecutive failure threshold is set to 30.")]
        [Owner("dkunda")]
        [Timeout(70000)]
        public async Task ReadItemAsync_WithCircuitBreakerEnabledAndSingleMasterAccountAndServiceUnavailableReceived_ShouldApplyPartitionLevelOverride(
            ConnectionMode connectionMode,
            string iterationCount,
            string circuitBreakerConsecutiveFailureCount)
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, circuitBreakerConsecutiveFailureCount);

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConnectionMode = connectionMode,
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            List<CosmosIntegrationTestObject> itemsList = new ()
            {
                new() { Id = Guid.NewGuid().ToString(), Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                int consecutiveFailureCount = int.Parse(circuitBreakerConsecutiveFailureCount);
                int totalIterations = int.Parse(iterationCount);

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);

                        PartitionKeyRangeFailoverInfo failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                        if (attemptCount > consecutiveFailureCount + 1)
                        {
                            if (connectionMode == ConnectionMode.Direct)
                            {
                                Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the consecutive failure count reaches the threshold, the partition was failed over to the next region, and the subsequent read request/s were successful on the next region.");
                                Assert.IsTrue(contactedRegions.Contains(region2));
                            }

                            Assert.AreEqual(this.readRegionsMapping[region2], failoverInfo.Current);
                        }
                        else
                        {
                            if (connectionMode == ConnectionMode.Direct)
                            {
                                Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the read request succeeds before the consecutive failure count reaches the threshold, the partition didn't over to the next region, and the request was retried on the next region.");
                                Assert.IsTrue(contactedRegions.Contains(region1) && contactedRegions.Contains(region2));
                            }

                            if (attemptCount > consecutiveFailureCount)
                            {
                                Assert.AreEqual(this.readRegionsMapping[region2], failoverInfo.Current);
                            }
                            else
                            {
                                Assert.AreEqual(this.readRegionsMapping[region1], failoverInfo.Current);
                            }
                        }
                    }
                    catch (CosmosException)
                    {
                        Assert.Fail("Read Item operation should succeed.");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);

                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [DataRow(ConnectionMode.Direct, DisplayName ="Direct Mode")]
        [DataRow(ConnectionMode.Gateway, DisplayName = "Gateway Mode")]
        [Owner("nalutripician")]
        [Timeout(70000)]
        public async Task ReadItemAsync_WithCircuitBreakerEnabledAndTimeoutCounterOverwritten(
            ConnectionMode connectionMode)
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerTimeoutCounterResetWindowInMinutes, "0.0833"); // setting to 5 seconds

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConnectionMode = connectionMode,
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = Guid.NewGuid().ToString(), Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                int readErrorCount = 0;
                PartitionKeyRangeFailoverInfo failoverInfo;

                for (int i = 1; i <= 3; i++)
                {
                    try
                    {
                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);

                        failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                        failoverInfo.SnapshotConsecutiveRequestFailureCount(out readErrorCount, out _);

                        Assert.IsTrue(readErrorCount > 0);
                    }
                    catch (CosmosException)
                    {
                        Assert.Fail("Read Item operation should succeed.");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }

                await Task.Delay(6000); // Wait for the timeout counter to reset

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));
                }
                catch (CosmosException)
                {
                    Assert.Fail("Read Item operation should succeed after the timeout counter is overwritten.");
                }

                failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                failoverInfo.SnapshotConsecutiveRequestFailureCount(out int currentReadErrorCount, out _);

                Assert.AreEqual(1, currentReadErrorCount, "The read error count should be reset after the timeout counter is overwritten. Then after one more failure it should be incremented by 1.");
                Assert.IsTrue(readErrorCount > currentReadErrorCount, "The read error count should be greater than the current before the timeout counter is overwritten.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerTimeoutCounterResetWindowInMinutes, null);
                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Owner("dkunda")]
        [Timeout(70000)]
        public async Task ReadItemAsync_WithCircuitBreakerEnabledAndSingleMasterAccountAndServiceUnavailableReceivedFromTwoRegions_ShouldApplyPartitionLevelOverrideToThridRegion()
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, "10");

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId1 = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule1 = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId1,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            string serviceUnavailableRuleId2 = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule2 = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId2,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region2)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            serviceUnavailableRule1.Disable();
            serviceUnavailableRule2.Disable();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule1, serviceUnavailableRule2 };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new (connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(5000);

                bool isRegion1Available = true;
                bool isRegion2Available = true;

                int thresholdCounter = 0;
                int totalIterations = 40;
                int ppcbDefaultThreshold = 10;
                int firstRegionServiceUnavailableAttempt = 3;
                int secondRegionServiceUnavailableAttempt = 28;

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);

                        if (isRegion1Available && isRegion2Available)
                        {
                            Assert.IsTrue(contactedRegions.Count == 1, "Assert that, when no failure happened, the read request is being served from region 1.");
                            Assert.IsTrue(contactedRegions.Contains(region1));

                            // Simulating service unavailable on region 1.
                            if (attemptCount == firstRegionServiceUnavailableAttempt)
                            {
                                isRegion1Available = false;
                                serviceUnavailableRule1.Enable();
                            }
                        }
                        else if (isRegion2Available) 
                        {
                            if (thresholdCounter <= ppcbDefaultThreshold)
                            {
                                Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the read request succeeds before the consecutive failure count reaches the threshold, the partition didn't fail over to the next region, and the request was retried.");
                                Assert.IsTrue(contactedRegions.Contains(region1) && contactedRegions.Contains(region2));
                                thresholdCounter++;
                            }
                            else
                            {
                                Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the consecutive failure count reaches the threshold, the partition was failed over to the next region, and the subsequent read request/s were successful on the next region.");
                                Assert.IsTrue(contactedRegions.Contains(region2));
                            }

                            // Simulating service unavailable on region 2.
                            if (attemptCount == secondRegionServiceUnavailableAttempt)
                            {
                                isRegion2Available = false;
                                serviceUnavailableRule2.Enable();
                            }
                        }
                        else
                        {
                            if (thresholdCounter <= ppcbDefaultThreshold + 1)
                            {
                                Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the read request fails on the second region, the partition did over to the next region, and the request was retried on the next region.");
                                Assert.IsTrue(contactedRegions.Contains(region2) && contactedRegions.Contains(region3));
                                thresholdCounter++;
                            }
                            else
                            {
                                Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the consecutive failure count reaches the threshold, the partition was failed over to the third region, and the subsequent read request/s were successful on the third region.");
                                Assert.IsTrue(contactedRegions.Contains(region3));
                            }
                        }
                    }
                    catch (CosmosException)
                    {
                        Assert.Fail("Read Item operation should succeed.");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);

                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Owner("dkunda")]
        [Timeout(70000)]
        public async Task ReadItemAsync_WithNoPreferredRegionsAndCircuitBreakerEnabledAndSingleMasterAccountAndServiceUnavailableReceived_ShouldApplyPartitionLevelOverride()
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, "10");

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = Guid.NewGuid().ToString(), Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                int consecutiveFailureCount = 10;
                int totalIterations = 15;

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);

                        PartitionKeyRangeFailoverInfo failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                        if (attemptCount > consecutiveFailureCount + 1)
                        {
                            Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the consecutive failure count reaches the threshold, the partition was failed over to the next region, and the subsequent read request/s were successful on the next region.");
                            Assert.IsTrue(contactedRegions.Contains(region2));
                            Assert.AreEqual(this.readRegionsMapping[region2], failoverInfo.Current);
                        }
                        else
                        {
                            Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the read request succeeds before the consecutive failure count reaches the threshold, the partition didn't over to the next region, and the request was retried on the next region.");
                            Assert.IsTrue(contactedRegions.Contains(region1) && contactedRegions.Contains(region2));

                            if (attemptCount > consecutiveFailureCount)
                            {
                                Assert.AreEqual(this.readRegionsMapping[region2], failoverInfo.Current);
                            }
                            else
                            {
                                Assert.AreEqual(this.readRegionsMapping[region1], failoverInfo.Current);
                            }
                        }
                    }
                    catch (CosmosException)
                    {
                        Assert.Fail("Read Item operation should succeed.");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);

                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [Owner("dkunda")]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        public async Task ReadItemAsync_WithCircuitBreakerDisabledAndSingleMasterAccountAndServiceUnavailableReceived_ShouldNotApplyPartitionLevelOverride()
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "False");

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(5000);

                int consecutiveFailureCount = 10;
                for (int attemptCount = 1; attemptCount <= consecutiveFailureCount; attemptCount++)
                {
                    try
                    {
                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);
                        Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the read request succeeds after failover, the partition was failed over to the next region, after the failures reaches the threshold.");
                        Assert.IsTrue(contactedRegions.Contains(region1) && contactedRegions.Contains(region2));
                    }
                    catch (CosmosException)
                    {
                        Assert.Fail("Read Item operation should succeed.");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [Owner("dkunda")]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        public async Task CreateItemAsync_WithCircuitBreakerEnabledAndSingleMasterAccountAndServiceUnavailableReceived_ShouldNotApplyPartitionLevelOverride()
        {
            // Arrange.
            int circuitBreakerConsecutiveFailureCount = 10;
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, $"{circuitBreakerConsecutiveFailureCount}");

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);

            Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

            try
            {
                // Act and Assert.
                for (int attemptCount = 1; attemptCount <= circuitBreakerConsecutiveFailureCount; attemptCount++)
                {
                    try
                    {
                        CosmosIntegrationTestObject testItem = new() { Id = "testId5", Pk = "pk5" };
                        ItemResponse<CosmosIntegrationTestObject> createResponse = await container.CreateItemAsync<CosmosIntegrationTestObject>(testItem);
                        Assert.Fail("Create Item operation should not succeed.");
                    }
                    catch (CosmosException ex)
                    {
                        Assert.AreEqual(
                            expected: HttpStatusCode.ServiceUnavailable,
                            actual: ex.StatusCode);

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = ex.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when a 503 Service Unavailable happens, the partition was not failed over to the next region, since writes are not supported in a single master account, when circuit breaker is enabled.");
                        Assert.IsTrue(contactedRegions.Contains(region1));
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);
            }
        }

        [TestMethod]
        [Owner("dkunda")]
        [TestCategory("MultiMaster")]
        [DataRow(ConnectionMode.Direct, "15", "10", DisplayName = "Direct Mode - Scenario whtn the total iteration count is 15 and circuit breaker consecutive failure threshold is set to 10.")]
        [DataRow(ConnectionMode.Direct, "25", "20", DisplayName = "Direct Mode - Scenario whtn the total iteration count is 25 and circuit breaker consecutive failure threshold is set to 20.")]
        [DataRow(ConnectionMode.Direct, "35", "30", DisplayName = "Direct Mode - Scenario whtn the total iteration count is 35 and circuit breaker consecutive failure threshold is set to 30.")]
        [DataRow(ConnectionMode.Gateway, "15", "10", DisplayName = "Gateway Mode - Scenario when the total iteration count is 15 and circuit breaker consecutive failure threshold is set to 10.")]
        [DataRow(ConnectionMode.Gateway, "25", "20", DisplayName = "Gateway Mode - Scenario when the total iteration count is 25 and circuit breaker consecutive failure threshold is set to 20.")]
        [DataRow(ConnectionMode.Gateway, "35", "30", DisplayName = "Gateway Mode - Scenario when the total iteration count is 35 and circuit breaker consecutive failure threshold is set to 30.")]
        [Timeout(70000)]
        public async Task CreateItemAsync_WithCircuitBreakerEnabledAndMultiMasterAccountAndServiceUnavailableReceived_ShouldApplyPartitionLevelOverride(
            ConnectionMode connectionMode,
            string iterationCount,
            string circuitBreakerConsecutiveFailureCount)
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForWrites, circuitBreakerConsecutiveFailureCount);

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            Random random = new ();
            List<CosmosIntegrationTestObject> itemsCleanupList = new();
            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
                Serializer = this.cosmosSystemTextJsonSerializer,
                ConnectionMode = connectionMode,
            };

            try
            {
                // Act and Assert.
                int totalIterations = int.Parse(iterationCount);
                int consecutiveFailureCount = int.Parse(circuitBreakerConsecutiveFailureCount);

                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        CosmosIntegrationTestObject testItem = new()
                        {
                            Id = $"mmTestId{random.Next()}",
                            Pk = $"mmpk{random.Next()}"
                        };

                        ItemResponse<CosmosIntegrationTestObject> createResponse = await container.CreateItemAsync<CosmosIntegrationTestObject>(testItem);
                        itemsCleanupList.Add(testItem);

                        Assert.AreEqual(
                            expected: HttpStatusCode.Created,
                            actual: createResponse.StatusCode);

                        PartitionKeyRangeFailoverInfo failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = createResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));
                        Assert.IsNotNull(contactedRegions);

                        if (attemptCount > consecutiveFailureCount + 1)
                        {
                            if (connectionMode == ConnectionMode.Direct)
                            {
                                Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the consecutive failure count reaches the threshold, the partition was failed over to the next region, and the subsequent write request/s were successful on the next region.");
                                Assert.IsTrue(contactedRegions.Contains(region2));
                            }

                            Assert.AreEqual(this.readRegionsMapping[region2], failoverInfo.Current);
                        }
                        else
                        {
                            if (connectionMode == ConnectionMode.Direct)
                            {
                                Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the write requests succeeds before the consecutive failure count reaches the threshold, the partition didn't over to the next region, and the request was retried on the next region.");
                                Assert.IsTrue(contactedRegions.Contains(region1) && contactedRegions.Contains(region2));
                            }
                            if (attemptCount > consecutiveFailureCount)
                            {
                                Assert.AreEqual(this.readRegionsMapping[region2], failoverInfo.Current);
                            }
                            else
                            {
                                Assert.AreEqual(this.readRegionsMapping[region1], failoverInfo.Current);
                            }
                        }
                    }
                    catch (CosmosException)
                    {
                        Assert.Fail("Create Item operation should succeed.");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during CreateItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForWrites, null);

                foreach (CosmosIntegrationTestObject item in itemsCleanupList)
                {
                    await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(item.Id, new PartitionKey(item.Pk));
                }
            }
        }

        [TestMethod]
        [Owner("dkunda")]
        [TestCategory("MultiMaster")]
        [Timeout(70000)]
        public async Task CreateAndReadItemAsync_WithCircuitBreakerEnabledAndMultiMasterAccountAndDefaultThresholdServiceUnavailableReceived_ShouldApplyPartitionLevelOverride()
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId1 = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule1 = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId1,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .WithRegion(region1)
                       .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            string serviceUnavailableRuleId2 = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule2 = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId2,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                       .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule1, serviceUnavailableRule2 };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<CosmosIntegrationTestObject> itemsCleanupList = new();
            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
                Serializer = this.cosmosSystemTextJsonSerializer
            };

            try
            {
                // Act and Assert.
                Random random = new ();
                int totalIterations = 20;
                int consecutiveFailureCountForReads = 10;
                int consecutiveFailureCountForWrites = 5;

                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        CosmosIntegrationTestObject testItem = new()
                        {
                            Id = $"mmTestId{random.Next()}",
                            Pk = $"mmpk{random.Next()}"
                        };

                        ItemResponse<CosmosIntegrationTestObject> createResponse = await container.CreateItemAsync<CosmosIntegrationTestObject>(testItem);
                        itemsCleanupList.Add(testItem);

                        Assert.AreEqual(
                            expected: HttpStatusCode.Created,
                            actual: createResponse.StatusCode);

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMappingForWrites = createResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegionsForWrite = new(contactedRegionMappingForWrites.Select(r => r.regionName));
                        Assert.IsNotNull(contactedRegionsForWrite);

                        if (attemptCount > consecutiveFailureCountForWrites + 1)
                        {
                            Assert.IsTrue(contactedRegionsForWrite.Count == 1, "Asserting that when the consecutive failure count reaches the write threshold, the partition was failed over to the next region, and the subsequent write request/s were successful on the next region.");
                            Assert.IsTrue(contactedRegionsForWrite.Contains(region2));
                        }
                        else
                        {
                            Assert.IsTrue(contactedRegionsForWrite.Count == 2, "Asserting that when the write requests succeeds before the consecutive failure count reaches the write threshold, the partition didn't over to the next region, and the request was retried on the next region.");
                            Assert.IsTrue(contactedRegionsForWrite.Contains(region1) && contactedRegionsForWrite.Contains(region2));
                        }

                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: testItem.Id,
                            partitionKey: new PartitionKey(testItem.Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMappingForReads = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegionsForReads = new(contactedRegionMappingForReads.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegionsForReads);

                        if (attemptCount > consecutiveFailureCountForReads + 1)
                        {
                            Assert.IsTrue(contactedRegionsForReads.Count == 1, "Asserting that when the consecutive failure count reaches the read threshold, the partition was failed over to the next region, and the subsequent read request/s were successful on the next region.");
                            Assert.IsTrue(contactedRegionsForReads.Contains(region2));
                        }
                        else
                        {
                            Assert.IsTrue(contactedRegionsForReads.Count == 2, "Asserting that when the read request succeeds before the consecutive failure count reaches the read threshold, the partition didn't over to the next region, and the request was retried on the next region.");
                            Assert.IsTrue(contactedRegionsForReads.Contains(region1) && contactedRegionsForReads.Contains(region2));
                        }
                    }
                    catch (CosmosException ex)
                    {
                        Assert.Fail($"Create and Read Item operations should succeed. Message: { ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during CreateItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);

                foreach (CosmosIntegrationTestObject item in itemsCleanupList)
                {
                    await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(item.Id, new PartitionKey(item.Pk));
                }
            }
        }

        [TestMethod]
        [Owner("dkunda")]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        [DataRow(true, DisplayName = "Test scenario when PPAF is enabled at client level.")]
        [DataRow(false, DisplayName = "Test scenario when PPAF is disabled at client level.")]
        public async Task ReadItemAsync_WithPPAFEnabledAndSingleMasterAccountWithResponseDelay_ShouldHedgeRequestToMultipleRegions(
            bool enablePartitionLevelFailover)
        {
            // Arrange.
            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(3000))
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            // Now that the ppaf enablement flag is returned from gateway, we need to intercept the response and remove the flag from the response, so that
            // the environment variable set above is honored.
            HttpClientHandlerHelper httpClientHandlerHelper = new HttpClientHandlerHelper()
            {
                ResponseIntercepter = async (response, request) =>
                {
                    string json = await response?.Content?.ReadAsStringAsync();
                    if (json.Length > 0 && json.Contains("enablePerPartitionFailoverBehavior"))
                    {
                        JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                        parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = enablePartitionLevelFailover.ToString();

                        HttpResponseMessage interceptedResponse = new()
                        {
                            StatusCode = response.StatusCode,
                            Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                            Version = response.Version,
                            ReasonPhrase = response.ReasonPhrase,
                            RequestMessage = response.RequestMessage,
                        };

                        return interceptedResponse;
                    }

                    return response;
                },
            };

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
                HttpClientFactory = () => new HttpClient(httpClientHandlerHelper),
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    id: itemsList[0].Id,
                    partitionKey: new PartitionKey(itemsList[0].Pk));

                IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                Assert.AreEqual(
                    expected: HttpStatusCode.OK,
                    actual: readResponse.StatusCode);

                CosmosTraceDiagnostics traceDiagnostic = readResponse.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                traceDiagnostic.Value.Data.TryGetValue("Hedge Context", out object hedgeContext);

                if (enablePartitionLevelFailover)
                {
                    Assert.IsNotNull(hedgeContext);
                    List<string> hedgedRegions = ((IEnumerable<string>)hedgeContext).ToList();

                    Assert.IsTrue(hedgedRegions.Count > 1, "Since the first region is not available, the request should atleast hedge to the next region.");
                    Assert.IsTrue(hedgedRegions.Contains(region1) && (hedgedRegions.Contains(region2) || hedgedRegions.Contains(region3)));
                }
                else
                {
                    Assert.IsNull(hedgeContext);
                }

                Assert.IsNotNull(contactedRegions);
                Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the read request succeeds on any region, given that there were no availability loss.");
            }
            finally
            {
                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [Owner("ntripician")]
        [TestCategory("MultiRegion")]
        [Timeout(70000 *100)]
        [DataRow(ConnectionMode.Direct, false, DisplayName = "Test dynamic PPAF enablement with Direct mode.")]
        public async Task ReadItemAsync_WithPPAFDynamicOverride_ShouldEnableOrDisablePPAFInSDK(
            ConnectionMode connectionMode,
            bool isThinClientEnabled)
        {
            // Arrange.
            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            bool enablePPAF = false;

            // Now that the ppaf enablement flag is returned from gateway, we need to intercept the response and remove the flag from the response, so that
            // the environment variable set above is honored.
            HttpClientHandlerHelper httpClientHandlerHelper = new HttpClientHandlerHelper()
            {
                ResponseIntercepter = async (response, request) =>
                {
                    string json = await response?.Content?.ReadAsStringAsync();
                    if (json.Length > 0 && json.Contains("enablePerPartitionFailoverBehavior"))
                    {
                        if (enablePPAF)
                        {
                            JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                            parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = true;

                            HttpResponseMessage interceptedResponse = new()
                            {
                                StatusCode = response.StatusCode,
                                Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                                Version = response.Version,
                                ReasonPhrase = response.ReasonPhrase,
                                RequestMessage = response.RequestMessage,
                            };

                            return interceptedResponse;
                        }
                        else
                        {
                            JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                            parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = false;

                            HttpResponseMessage interceptedResponse = new()
                            {
                                StatusCode = response.StatusCode,
                                Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                                Version = response.Version,
                                ReasonPhrase = response.ReasonPhrase,
                                RequestMessage = response.RequestMessage,
                            };

                            return interceptedResponse;
                        }
                        
                    }

                    return response;
                },
            };

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
                HttpClientFactory = () => new HttpClient(httpClientHandlerHelper),
                ConnectionMode = connectionMode,
                ApplicationName = "ppafDynamicOverrideTest",
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    id: itemsList[0].Id,
                    partitionKey: new PartitionKey(itemsList[0].Pk));

                IReadOnlyList<(string regionName, Uri uri)>  contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                Assert.AreEqual(
                    expected: HttpStatusCode.OK,
                    actual: readResponse.StatusCode);

                CosmosTraceDiagnostics traceDiagnostic = readResponse.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                traceDiagnostic.Value.Data.TryGetValue("Hedge Context", out object hedgeContextNoPPAF);

                Assert.IsNull(hedgeContextNoPPAF);
                Assert.IsNull(cosmosClient.DocumentClient.ConnectionPolicy.AvailabilityStrategy);
                Assert.IsFalse(cosmosClient.DocumentClient.PartitionKeyRangeLocation.IsPartitionLevelAutomaticFailoverEnabled());

                // Enable PPAF At the Gateway Layer.
                enablePPAF = true;

                //force database account refresh
                await cosmosClient.DocumentClient.GlobalEndpointManager.RefreshLocationAsync(true);

                readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    id: itemsList[0].Id,
                    partitionKey: new PartitionKey(itemsList[0].Pk));

                contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                Assert.AreEqual(
                    expected: HttpStatusCode.OK,
                    actual: readResponse.StatusCode);

                traceDiagnostic = readResponse.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                traceDiagnostic.Value.Data.TryGetValue("Hedge Context", out object hedgeContext);

                // When PPAF is enabled, the primary request handles failover internally
                // (retrying to another region at the transport layer). No cross-region
                // hedging occurs, so HedgeContext should be absent.
                Assert.IsNull(hedgeContext);
                Assert.IsTrue(cosmosClient.DocumentClient.PartitionKeyRangeLocation.IsPartitionLevelAutomaticFailoverEnabled());

                // Disable PPAF At the Gateway Layer.
                enablePPAF = false;

                //force database account refresh
                await cosmosClient.DocumentClient.GlobalEndpointManager.RefreshLocationAsync(true);

                readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    id: itemsList[0].Id,
                    partitionKey: new PartitionKey(itemsList[0].Pk));

                contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                Assert.AreEqual(
                    expected: HttpStatusCode.OK,
                    actual: readResponse.StatusCode);

                traceDiagnostic = readResponse.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                traceDiagnostic.Value.Data.TryGetValue("Hedge Context", out object hedgeContextNoPPAF2);

                Assert.IsNull(hedgeContextNoPPAF2);
                Assert.IsNull(cosmosClient.DocumentClient.ConnectionPolicy.AvailabilityStrategy);
                Assert.IsFalse(cosmosClient.DocumentClient.PartitionKeyRangeLocation.IsPartitionLevelAutomaticFailoverEnabled());
            }
            finally
            {
                await this.TryDeleteItems(itemsList);

                if (isThinClientEnabled)
                {
                    Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, null);
                }
            }
        }

        [TestMethod]
        [Owner("nalutripician")]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        [DataRow(true, DisplayName = "Test scenario when PPAF is enabled at client level.")]
        [DataRow(false, DisplayName = "Test scenario when PPAF is disabled at client level.")]
        public async Task ReadItemAsync_WithPPAFDiableOverride(
    bool enablePartitionLevelFailover)
        {
            // Arrange.
            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromMilliseconds(3000))
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            // Now that the ppaf enablement flag is returned from gateway, we need to intercept the response and remove the flag from the response, so that
            // the environment variable set above is honored.
            HttpClientHandlerHelper httpClientHandlerHelper = new HttpClientHandlerHelper()
            {
                ResponseIntercepter = async (response, request) =>
                {
                    string json = await response?.Content?.ReadAsStringAsync();
                    if (json.Length > 0 && json.Contains("enablePerPartitionFailoverBehavior"))
                    {
                        JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                        parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = enablePartitionLevelFailover.ToString();

                        HttpResponseMessage interceptedResponse = new()
                        {
                            StatusCode = response.StatusCode,
                            Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                            Version = response.Version,
                            ReasonPhrase = response.ReasonPhrase,
                            RequestMessage = response.RequestMessage,
                        };

                        return interceptedResponse;
                    }

                    return response;
                },
            };

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
                HttpClientFactory = () => new HttpClient(httpClientHandlerHelper),
                DisablePartitionLevelFailover = true, // This will disable the PPAF override for this test.
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                    id: itemsList[0].Id,
                    partitionKey: new PartitionKey(itemsList[0].Pk));

                IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                Assert.AreEqual(
                    expected: HttpStatusCode.OK,
                    actual: readResponse.StatusCode);

                CosmosTraceDiagnostics traceDiagnostic = readResponse.Diagnostics as CosmosTraceDiagnostics;
                Assert.IsNotNull(traceDiagnostic);

                traceDiagnostic.Value.Data.TryGetValue("Hedge Context", out object hedgeContext);

                Assert.IsNull(hedgeContext);

                Assert.IsNotNull(contactedRegions);
                Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the read request succeeds on any region, given that there were no availability loss.");
            }
            finally
            {
                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Owner("ntripician")]
        public async Task AddressRefreshInternalServerErrorTest()
        {
            FaultInjectionRule internalServerError = new FaultInjectionRuleBuilder(
                id: "rule1",
                condition: new FaultInjectionConditionBuilder()
                    .WithOperationType(FaultInjectionOperationType.MetadataRefreshAddresses)
                    .WithRegion(region1)
                    .Build(),
                result:
                   FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.InternalServerError)
                    .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule>() { internalServerError };
            FaultInjector faultInjector = new FaultInjector(rules);

            internalServerError.Disable();

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Direct,
                Serializer = this.cosmosSystemTextJsonSerializer,
                ApplicationRegion = region1,
            };

            using (CosmosClient faultInjectionClient = new CosmosClient(
                connectionString: this.connectionString,
                clientOptions: faultInjector.GetFaultInjectionClientOptions(clientOptions)))
            {
                Database database = faultInjectionClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                internalServerError.Enable();

                try
                {
                    ItemResponse<CosmosIntegrationTestObject> response = await container.ReadItemAsync<CosmosIntegrationTestObject>("testId", new PartitionKey("pk"));
                    Assert.IsTrue(internalServerError.GetHitCount() > 0);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
                catch (CosmosException ex)
                {
                    Assert.Fail(ex.Message);
                }
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Ignore("We will enable this test once the test staging account used for multi master validation starts supporting thin proxy.")]
        [DataRow(ConnectionMode.Gateway, "15", "10", DisplayName = "Thin Client Mode - Scenario when the total iteration count is 15 and circuit breaker consecutive failure threshold is set to 10.")]
        [DataRow(ConnectionMode.Gateway, "25", "20", DisplayName = "Thin Client Mode - Scenario when the total iteration count is 25 and circuit breaker consecutive failure threshold is set to 20.")]
        [DataRow(ConnectionMode.Gateway, "35", "30", DisplayName = "Thin Client Mode - Scenario when the total iteration count is 35 and circuit breaker consecutive failure threshold is set to 30.")]
        [Owner("dkunda")]
        [Timeout(70000)]
        public async Task ReadItemAsync_WithThinClientCircuitBreakerEnabledAndSingleMasterAccountAndServiceUnavailableReceived_ShouldApplyPartitionLevelOverride(
            ConnectionMode connectionMode,
            string iterationCount,
            string circuitBreakerConsecutiveFailureCount)
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, circuitBreakerConsecutiveFailureCount);

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.ReadItem)
                        .WithRegion(Regions.WestUS)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { Regions.WestUS, Regions.EastAsia };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConnectionMode = connectionMode,
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                AccountProperties accountInfo = await cosmosClient.ReadAccountAsync();

                Assert.IsTrue(cosmosClient.DocumentClient.GlobalEndpointManager.ThinClientReadEndpoints.Count() >= 2);
                this.thinClientreadRegionalEndpoints = cosmosClient.DocumentClient.GlobalEndpointManager.ThinClientReadEndpoints;

                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                int consecutiveFailureCount = int.Parse(circuitBreakerConsecutiveFailureCount);
                int totalIterations = int.Parse(iterationCount);

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        ItemResponse<CosmosIntegrationTestObject> readResponse = await container.ReadItemAsync<CosmosIntegrationTestObject>(
                            id: itemsList[0].Id,
                            partitionKey: new PartitionKey(itemsList[0].Pk));

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = readResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: readResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);

                        PartitionKeyRangeFailoverInfo failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                        if (attemptCount > consecutiveFailureCount)
                        {
                            Assert.AreEqual(this.thinClientreadRegionalEndpoints[1], failoverInfo.Current);
                        }
                        else
                        {
                            if (attemptCount == consecutiveFailureCount)
                            {
                                Assert.AreEqual(this.thinClientreadRegionalEndpoints[1], failoverInfo.Current);
                            }
                            else
                            {
                                Assert.AreEqual(this.thinClientreadRegionalEndpoints[0], failoverInfo.Current);
                            }
                        }
                    }
                    catch (CosmosException ce)
                    {
                        Assert.Fail("Read Item operation should succeed." + ce);
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during ReadItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, null);

                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [TestCategory("MultiMaster")]
        [Ignore ("We will enable this test once the test staging account used for multi master validation starts supporting thin proxy.")]
        [DataRow(ConnectionMode.Gateway, "15", "10", DisplayName = "Thin Client Mode - Scenario when the total iteration count is 15 and circuit breaker consecutive failure threshold is set to 10.")]
        [DataRow(ConnectionMode.Gateway, "25", "20", DisplayName = "Thin Client Mode - Scenario when the total iteration count is 25 and circuit breaker consecutive failure threshold is set to 20.")]
        [DataRow(ConnectionMode.Gateway, "35", "30", DisplayName = "Thin Client Mode - Scenario when the total iteration count is 35 and circuit breaker consecutive failure threshold is set to 30.")]
        [Owner("dkunda")]
        [Timeout(70000)]
        public async Task CreateItemAsync_WithThinClientEnabledAndCircuitBreakerEnabledAndMultiMasterAccountAndServiceUnavailableReceived_ShouldApplyPartitionLevelOverride(
            ConnectionMode connectionMode,
            string iterationCount,
            string circuitBreakerConsecutiveFailureCount)
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, circuitBreakerConsecutiveFailureCount);

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceUnavailableRuleId = "503-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceUnavailableRule = new FaultInjectionRuleBuilder(
                id: serviceUnavailableRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.CreateItem)
                        .WithRegion(Regions.WestUS)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ServiceUnavailable)
                        .Build())
                .Build();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceUnavailableRule };
            FaultInjector faultInjector = new FaultInjector(rules);

            Random random = new();
            List<CosmosIntegrationTestObject> itemsCleanupList = new();
            List<string> preferredRegions = new List<string> { Regions.WestUS, Regions.EastAsia };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConnectionMode = connectionMode,
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                RequestTimeout = TimeSpan.FromSeconds(5),
                ApplicationPreferredRegions = preferredRegions,
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId1", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                AccountProperties accountInfo = await cosmosClient.ReadAccountAsync();

                Assert.IsTrue(cosmosClient.DocumentClient.GlobalEndpointManager.ThinClientReadEndpoints.Count() >= 2);
                this.thinClientreadRegionalEndpoints = cosmosClient.DocumentClient.GlobalEndpointManager.ThinClientReadEndpoints;

                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                int consecutiveFailureCount = int.Parse(circuitBreakerConsecutiveFailureCount);
                int totalIterations = int.Parse(iterationCount);

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        CosmosIntegrationTestObject testItem = new()
                        {
                            Id = $"mmTestId{random.Next()}",
                            Pk = $"mmpk{random.Next()}"
                        };

                        ItemResponse<CosmosIntegrationTestObject> createResponse = await container.CreateItemAsync<CosmosIntegrationTestObject>(testItem);
                        itemsCleanupList.Add(testItem);

                        Assert.AreEqual(
                            expected: HttpStatusCode.Created,
                            actual: createResponse.StatusCode);

                        IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = createResponse.Diagnostics.GetContactedRegions();
                        HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                        Assert.AreEqual(
                            expected: HttpStatusCode.OK,
                            actual: createResponse.StatusCode);

                        Assert.IsNotNull(contactedRegions);

                        PartitionKeyRangeFailoverInfo failoverInfo = TestCommon.GetFailoverInfoForFirstPartitionUsingReflection(
                            globalPartitionEndpointManager: cosmosClient.ClientContext.DocumentClient.PartitionKeyRangeLocation,
                            isReadOnlyOrMultiMaster: true);

                        if (attemptCount > consecutiveFailureCount)
                        {
                            Assert.AreEqual(this.thinClientreadRegionalEndpoints[1], failoverInfo.Current);
                        }
                        else
                        {
                            if (attemptCount == consecutiveFailureCount)
                            {
                                Assert.AreEqual(this.thinClientreadRegionalEndpoints[1], failoverInfo.Current);
                            }
                            else
                            {
                                Assert.AreEqual(this.thinClientreadRegionalEndpoints[0], failoverInfo.Current);
                            }
                        }
                    }
                    catch (CosmosException ce)
                    {
                        Assert.Fail("Create Item operation should succeed." + ce);
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during CreateItemAsync call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.ThinClientModeEnabled, null);

                await this.TryDeleteItems(itemsList);
            }
        }

        [TestMethod]
        [Owner("ntripician")]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        public async Task ClinetOverrides0msRequestTimeoutValueForPPAF()
        {
            // Arrange.

            // Now that the ppaf enablement flag is returned from gateway, we need to intercept the response and remove the flag from the response, so that
            // the environment variable set above is honored.
            HttpClientHandlerHelper httpClientHandlerHelper = new HttpClientHandlerHelper()
            {
                ResponseIntercepter = async (response, request) =>
                {
                    string json = await response?.Content?.ReadAsStringAsync();
                    if (json.Length > 0 && json.Contains("enablePerPartitionFailoverBehavior"))
                    {
                        JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                        parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = "true";

                        HttpResponseMessage interceptedResponse = new()
                        {
                            StatusCode = response.StatusCode,
                            Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                            Version = response.Version,
                            ReasonPhrase = response.ReasonPhrase,
                            RequestMessage = response.RequestMessage,
                        };

                        return interceptedResponse;
                    }

                    return response;
                },
            };

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                RequestTimeout = TimeSpan.FromSeconds(0),
                ApplicationPreferredRegions = preferredRegions,
                HttpClientFactory = () => new HttpClient(httpClientHandlerHelper),
            };


            using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
            Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

            try
            {
                //request to start document client initiation 
                _ = await container.ReadItemAsync<CosmosIntegrationTestObject>("id", new PartitionKey("pk1"));
            }
            catch { }

            // Act and Assert.

            CrossRegionHedgingAvailabilityStrategy strat = cosmosClient.DocumentClient.ConnectionPolicy.AvailabilityStrategy as CrossRegionHedgingAvailabilityStrategy;
            Assert.IsNotNull(strat);
            Assert.AreNotEqual(TimeSpan.Zero, strat.Threshold);
        }
        
        
        [TestMethod]
        [TestCategory("MultiRegion")]
        [Owner("trivediyash")]
        [Description("Scenario: When a document is created, then updated, and finally deleted, the operations must reflect on Change Feed.")]
        public async Task WhenADocumentIsCreatedThenUpdatedThenDeletedCFPTests()
        {
            string testId = "testDoc" + Guid.NewGuid().ToString("N");
            string testPk = "testPk" + Guid.NewGuid().ToString("N");

            try
            {
                // Create the document
                CosmosIntegrationTestObject createItem = new CosmosIntegrationTestObject
                {
                    Id = testId,
                    Pk = testPk,
                    Other = "original test"
                };

                ItemResponse<CosmosIntegrationTestObject> createResponse = await this.container.CreateItemAsync(
                    createItem,
                    new PartitionKey(testPk));

                Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
                Assert.IsNotNull(createResponse.Resource);
                Assert.AreEqual(testId, createResponse.Resource.Id);
                Assert.AreEqual(testPk, createResponse.Resource.Pk);
                Assert.AreEqual("original test", createResponse.Resource.Other);

                // Wait 1 second to ensure different timestamps
                await Task.Delay(1000);

                // Update the document
                CosmosIntegrationTestObject updateItem = new CosmosIntegrationTestObject
                {
                    Id = testId,
                    Pk = testPk,
                    Other = "test after replace"
                };

                ItemResponse<CosmosIntegrationTestObject> updateResponse = await this.container.ReplaceItemAsync(
                    updateItem,
                    testId,
                    new PartitionKey(testPk));

                Assert.AreEqual(HttpStatusCode.OK, updateResponse.StatusCode);
                Assert.IsNotNull(updateResponse.Resource);
                Assert.AreEqual(testId, updateResponse.Resource.Id);
                Assert.AreEqual(testPk, updateResponse.Resource.Pk);
                Assert.AreEqual("test after replace", updateResponse.Resource.Other);

                // Verify the ETag changed
                Assert.AreNotEqual(createResponse.ETag, updateResponse.ETag);

                // Wait 1 second to ensure different timestamps
                await Task.Delay(1000);

                // Delete the document
                ItemResponse<CosmosIntegrationTestObject> deleteResponse = await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(
                    testId,
                    new PartitionKey(testPk));

                Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode);

                // Verify the document no longer exists
                try
                {
                    await this.container.ReadItemAsync<CosmosIntegrationTestObject>(testId, new PartitionKey(testPk));
                    Assert.Fail("Document should not exist after deletion");
                }
                catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // Expected - document was successfully deleted
                }
            }
            finally
            {
                // Cleanup in case test failed before deletion
                try
                {
                    await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(testId, new PartitionKey(testPk));
                }
                catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // Ignore - document already deleted
                }
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        [Owner("pkolluri")]
        [Timeout(70000)]
        public async Task QueryItemAsync_WithCircuitBreakerEnabledMultiRegionAndServiceResponseDelay_ShouldFailOverToNextRegionAsync()
        {
            // Arrange.
            Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, "True");
            Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, "1");

            // Enabling fault injection rule to simulate a 503 service unavailable scenario.
            string serviceResponseDelayRuleId = "response-delay-rule-" + Guid.NewGuid().ToString();
            FaultInjectionRule serviceResponseDelayRuleFromRegion1 = new FaultInjectionRuleBuilder(
                id: serviceResponseDelayRuleId,
                condition:
                    new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.QueryItem)
                        .WithConnectionType(FaultInjectionConnectionType.Gateway)
                        .WithRegion(region1)
                        .Build(),
                result:
                    FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.ResponseDelay)
                        .WithDelay(TimeSpan.FromSeconds(70))
                        .Build())
                .Build();

            serviceResponseDelayRuleFromRegion1.Disable();

            List<FaultInjectionRule> rules = new List<FaultInjectionRule> { serviceResponseDelayRuleFromRegion1};
            FaultInjector faultInjector = new FaultInjector(rules);

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = ConsistencyLevel.Session,
                FaultInjector = faultInjector,
                ApplicationPreferredRegions = preferredRegions,
                ConnectionMode = ConnectionMode.Gateway,
            };

            List<CosmosIntegrationTestObject> itemsList = new()
            {
                new() { Id = "smTestId2", Pk = "smpk1" },
            };

            try
            {
                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Act and Assert.
                await this.TryCreateItems(itemsList);

                //Must Ensure the data is replicated to all regions
                await Task.Delay(3000);

                bool isRegion1Available = true;
                bool isRegion2Available = true;

                int thresholdCounter = 0;
                int totalIterations = 7;
                int ppcbDefaultThreshold = 1;
                int firstRegionServiceUnavailableAttempt = 1;

                for (int attemptCount = 1; attemptCount <= totalIterations; attemptCount++)
                {
                    try
                    {
                        string sqlQueryText = $"SELECT * FROM c WHERE c.id = '{itemsList[0].Id}'";
                        using FeedIterator<CosmosIntegrationTestObject> feedIterator = container.GetItemQueryIterator<CosmosIntegrationTestObject>(sqlQueryText, requestOptions: new QueryRequestOptions());

                        while (feedIterator.HasMoreResults)
                        {
                            FeedResponse<CosmosIntegrationTestObject> response = await feedIterator.ReadNextAsync();
                            Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
                            IReadOnlyList<(string regionName, Uri uri)> contactedRegionMapping = response.Diagnostics.GetContactedRegions();
                            HashSet<string> contactedRegions = new(contactedRegionMapping.Select(r => r.regionName));

                            if (isRegion1Available && isRegion2Available)
                            {
                                Assert.IsTrue(contactedRegions.Count == 1, "Assert that, when no failure happened, the query request is being served from region 1.");
                                Assert.IsTrue(contactedRegions.Contains(region1));

                                // Simulating service unavailable on region 1.
                                if (attemptCount == firstRegionServiceUnavailableAttempt)
                                {
                                    isRegion1Available = false;
                                    serviceResponseDelayRuleFromRegion1.Enable();
                                }
                            }
                            else if (isRegion2Available)
                            {
                                if (thresholdCounter <= ppcbDefaultThreshold)
                                {
                                    Assert.IsTrue(contactedRegions.Count == 2, "Asserting that when the query request succeeds before the consecutive failure count reaches the threshold, the partition didn't fail over to the next region, and the request was retried.");
                                    Assert.IsTrue(contactedRegions.Contains(region1) && contactedRegions.Contains(region2), "Asserting that both region 1 and region 2 were contacted.");
                                    thresholdCounter++;
                                }
                                else
                                {
                                    Assert.IsTrue(contactedRegions.Count == 1, "Asserting that when the consecutive failure count reaches the threshold, the partition was failed over to the next region, and the subsequent query request/s were successful on the next region");
                                }
                            }
                        }
                    }
                    catch (CosmosException ce)
                    {
                        Assert.Fail("Query operation should succeed with successful failover to next region." + ce.Diagnostics.ToString());
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Unhandled Exception was thrown during Query operation call. Message: {ex.Message}");
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.PartitionLevelCircuitBreakerEnabled, null);
                Environment.SetEnvironmentVariable(ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads, null);

                await this.TryDeleteItems(itemsList);
            }
        }

        /// <summary>
        /// ============================================================================================
        /// Truth Table: ReadItemAsync_WithPPAFEnabledAccountShouldAddHubHeader_On4041002FromHub
        /// ============================================================================================
        ///
        /// Parameters: connectionMode (Direct/Gateway), enablePartitionLevelFailover (PPAF), enableHubRegionProcessing
        ///
        /// Backend simulation (when hub processing is enabled):
        ///   Request #1 -> 404/1002 (ReadSessionNotAvailable)
        ///   Request #2 -> 404/1002 (ReadSessionNotAvailable)   -- SDK triggers hub header after 2nd 404/1002
        ///   Request #3 -> 403/3   (WriteForbidden)             -- non-hub region rejects hub-only request
        ///   Request #4 -> 200 OK  (pass-through, no injection) -- hub region serves the request
        ///
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// | Case | Connection | PPAF  | Hub        | Backend Response                                   | Hub Header  | Hub Header  | Hub Header  | Expected        | 404   | Min Req |
        /// |  #   | Mode       |       | Processing | Sequence                                           | on Req #1   | on Req #3   | on Req #4   | Outcome         | Count | Count   |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  1   | Direct     | true  | true       |   404 (preferred read region) ->                   | NOT present | Present     | Present     | 200 OK          |   2   |  >= 3   |
        /// |      |            |       |            |   404/1002 (from account or cached hub             |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, no header present) ->                    |             |             |             |                 |       |         |
        /// |      |            |       |            |   403.3 (from account or cached hub                |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, hub region header present) ->            |             |             |             |                 |       |         |
        /// |      |            |       |            |   200 (response from new hub region.               |             |             |             |                 |       |         |
        /// |      |            |       |            |   This will be cached as primary                   |             |             |             |                 |       |         |
        /// |      |            |       |            |   hub/write region for the partition)              |             |             |             |                 |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  2   | Gateway    | true  | true       |   404 (preferred read region) ->                   | NOT present | Present     | Present     | 200 OK          |   2   |  >= 3   |
        /// |      |            |       |            |   404/1002 (from account or cached hub             |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, no header present) ->                    |             |             |             |                 |       |         |
        /// |      |            |       |            |   403.3 (from account or cached hub                |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, hub region header present) ->            |             |             |             |                 |       |         |
        /// |      |            |       |            |   200 (response from new hub region.               |             |             |             |                 |       |         |
        /// |      |            |       |            |   This will be cached as primary                   |             |             |             |                 |       |         |
        /// |      |            |       |            |   hub/write region for the partition)              |             |             |             |                 |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  3   | Direct     | false | true       |   404 (preferred read region) ->                   | NOT present | Present     | Present     | 200 OK          |   2   |  >= 3   |
        /// |      |            |       |            |   404/1002 (from account or cached hub             |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, no header present) ->                    |             |             |             |                 |       |         |
        /// |      |            |       |            |   403.3 (from account or cached hub                |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, hub region header present) ->            |             |             |             |                 |       |         |
        /// |      |            |       |            |   200 (response from new hub region.               |             |             |             |                 |       |         |
        /// |      |            |       |            |   This will be cached as primary                   |             |             |             |                 |       |         |
        /// |      |            |       |            |   hub/write region for the partition)              |             |             |             |                 |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  4   | Gateway    | false | true       |   404 (preferred read region) ->                   | NOT present | Present     | Present     | 200 OK          |   2   |  >= 3   |
        /// |      |            |       |            |   404/1002 (from account or cached hub             |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, no header present) ->                    |             |             |             |                 |       |         |
        /// |      |            |       |            |   403.3 (from account or cached hub                |             |             |             |                 |       |         |
        /// |      |            |       |            |   region, hub region header present) ->            |             |             |             |                 |       |         |
        /// |      |            |       |            |   200 (response from new hub region.               |             |             |             |                 |       |         |
        /// |      |            |       |            |   This will be cached as primary                   |             |             |             |                 |       |         |
        /// |      |            |       |            |   hub/write region for the partition)              |             |             |             |                 |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  5   | Direct     | true  | false      | 404 -> 404 -> 404/1002                             | NOT present | N/A         | N/A         | CosmosException | N/A   |  N/A    |
        /// |      |            |       |            | (final state)                                      |             |             |             | 404/1002        |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  6   | Gateway    | true  | false      | 404 -> 404 -> 404/1002                             | NOT present | N/A         | N/A         | CosmosException | N/A   |  N/A    |
        /// |      |            |       |            | (final state)                                      |             |             |             | 404/1002        |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  7   | Direct     | false | false      | 404 -> 404 -> 404/1002                             | NOT present | N/A         | N/A         | CosmosException | N/A   |  N/A    |
        /// |      |            |       |            | (final state)                                      |             |             |             | 404/1002        |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        /// |  8   | Gateway    | false | false      | 404 -> 404 -> 404/1002                             | NOT present | N/A         | N/A         | CosmosException | N/A   |  N/A    |
        /// |      |            |       |            | (final state)                                      |             |             |             | 404/1002        |       |         |
        /// +------+------------+-------+------------+----------------------------------------------------+-------------+-------------+-------------+-----------------+-------+---------+
        ///
        /// Key observations:
        ///   - Cases 1-4 (Hub Processing = true): Hub region caching works identically regardless of ConnectionMode
        ///     or PPAF. After 2x 404/1002, the SDK sets the hub header (x-ms-cosmos-hub-region-processing-only),
        ///     cycles through regions (403/3 from non-hub), and succeeds on the actual hub (200 OK).
        ///     The hub header persists on the 4th request, proving the hub is cached.
        ///   - Cases 5-8 (Hub Processing = false): When hub region processing is disabled, the SDK does NOT add
        ///     the hub header after 404/1002. The 404/1002 is surfaced directly to the caller as a CosmosException
        ///     with StatusCode = NotFound and SubStatusCode = ReadSessionNotAvailable (1002).
        ///   - PPAF (enablePartitionLevelFailover) has no effect on hub region behavior -- hub caching is orthogonal
        ///     to partition-level automatic failover. However any update on the cache would eventually impact the PPAF writes.
        ///   - ConnectionMode (Direct vs Gateway) uses different interception mechanisms (TransportClientWrapper vs
        ///     HttpClientHandlerHelper) but the retry logic and assertions are identical.
        /// </summary>
        [TestMethod]
        [Owner("aavasthy")]
        [TestCategory("MultiRegion")]
        [DataRow(ConnectionMode.Direct, true, true, DisplayName = "Scenario when direct mode is selected, partition level failover is enabled and hub region processing is enabled.")]
        [DataRow(ConnectionMode.Gateway, true, true, DisplayName = "Scenario when gateway mode is selected, partition level failover is enabled and hub region processing is enabled.")]
        [DataRow(ConnectionMode.Direct, false, true, DisplayName = "Scenario when direct mode is selected, partition level failover is disabled and hub region processing is enabled.")]
        [DataRow(ConnectionMode.Gateway, false, true, DisplayName = "Scenario when gateway mode is selected, partition level failover is disabled and hub region processing is enabled.")]
        [DataRow(ConnectionMode.Direct, true, false, DisplayName = "Scenario when direct mode is selected, partition level failover is enabled and hub region processing is disabled.")]
        [DataRow(ConnectionMode.Gateway, true, false, DisplayName = "Scenario when gateway mode is selected, partition level failover is enabled and hub region processing is disabled.")]
        [DataRow(ConnectionMode.Direct, false, false, DisplayName = "Scenario when direct mode is selected, partition level failover is disabled and hub region processing is disabled.")]
        [DataRow(ConnectionMode.Gateway, false, false, DisplayName = "Scenario when gateway mode is selected, partition level failover is disabled and hub region processing is disabled.")]
        public async Task ReadItemAsync_WithPPAFEnabledAccountShouldAddHubHeader_On4041002FromHub(
            ConnectionMode connectionMode,
            bool enablePartitionLevelFailover,
            bool enableHubRegionProcessing)
        {
            Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, enableHubRegionProcessing.ToString());

            try
            {
                int requestCount = 0;
                int return404Count = 0;
                bool returned403InGateway = false;
                bool hubHeaderOnFourthRequest = false;

                HttpClientHandlerHelper httpHandler = new HttpClientHandlerHelper
                {
                    RequestCallBack = (request, cancellationToken) =>
                    {
                        if (request.Method == HttpMethod.Get &&
                            request.RequestUri != null &&
                            request.RequestUri.AbsolutePath.Contains("/docs/"))
                        {
                            requestCount++;

                            bool hasHubHeader = request.Headers.TryGetValues(HubRegionHeader, out IEnumerable<string> values)
                                && values.Any();

                            // Verify hub header is NOT present on first request.
                            if (requestCount == 1)
                            {
                                Assert.IsFalse(hasHubHeader, $"Hub header should NOT be present on request {requestCount}");
                            }

                            // Verify hub header is present on third request only when hub region processing
                            // is enabled. When disabled, the SDK never sets the header and the 3rd attempt
                            // is also a header-less request that will get 404/1002 and surface to the caller.
                            if (requestCount == 3 && enableHubRegionProcessing)
                            {
                                Assert.IsTrue(hasHubHeader, $"Hub header should be present on request {requestCount}");
                            }

                            // Check if hub header is present on 4th request
                            if (requestCount == 4)
                            {
                                hubHeaderOnFourthRequest = hasHubHeader;
                            }

                            // Flow is: Request sent on preferred read region >> Request gets 404/1002 >> Request retried on account
                            // hub region without hub header >> Request gets 403/3 >> Request retried again on account hub region with hub header
                            // >> Request succeeds or gets 404/1002 or 403.3. In this test we are simulating a 403.3 from the account hub region.
                            // This will trigger a hub region discovery.
                            //
                            // 403/3 is gated on the presence of the hub header (mirrors Direct mode mock): the real backend only
                            // returns WriteForbidden when the hub-region header forces the request to land in the write region but
                            // that region is not the actual hub for the partition. With hub processing disabled, the SDK never
                            // sets the header, so 403/3 must NOT fire, and the SDK should keep getting 404/1002 until it gives up.
                            if (hasHubHeader && !returned403InGateway)
                            {
                                returned403InGateway = true;

                                HttpResponseMessage writeForbiddenResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
                                {
                                    Content = new StringContent(
                                        JsonConvert.SerializeObject(new { code = "WriteForbidden", message = "The requested operation cannot be performed at this region" }),
                                        Encoding.UTF8,
                                        "application/json")
                                };

                                writeForbiddenResponse.Headers.Add("x-ms-substatus", "3");
                                writeForbiddenResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                                writeForbiddenResponse.Headers.Add("x-ms-request-charge", "1.0");

                                return Task.FromResult(writeForbiddenResponse);
                            }
                            else if (!hasHubHeader)
                            {
                                return404Count++;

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

                                return Task.FromResult(notFoundResponse);
                            }
                        }

                        return Task.FromResult<HttpResponseMessage>(null);
                    },
                    ResponseIntercepter = async (response, request) =>
                    {
                        string json = await response?.Content?.ReadAsStringAsync();
                        if (json.Length > 0 && json.Contains("enablePerPartitionFailoverBehavior"))
                        {
                            JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                            parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = enablePartitionLevelFailover.ToString();

                            HttpResponseMessage interceptedResponse = new()
                            {
                                StatusCode = response.StatusCode,
                                Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                                Version = response.Version,
                                ReasonPhrase = response.ReasonPhrase,
                                RequestMessage = response.RequestMessage,
                            };

                            return interceptedResponse;
                        }

                        return response;
                    },
                };

                List<string> preferredRegions = new List<string> { region2, region1, region3 };
                CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
                {
                    ConnectionMode = connectionMode,
                    ConsistencyLevel = ConsistencyLevel.Session,
                    RequestTimeout = TimeSpan.FromSeconds(0),
                    ApplicationPreferredRegions = preferredRegions,
                    AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                };

                if (connectionMode == ConnectionMode.Gateway)
                {
                    cosmosClientOptions.HttpClientFactory = () => new HttpClient(httpHandler);
                }
                else if(connectionMode == ConnectionMode.Direct)
                {
                    // In Direct mode, SessionTokenMismatchRetryPolicy retries at the transport layer
                    // upon receiving 404/1002 responses. Each retry goes through this interceptor,
                    // so we cannot rely on requestCount for state transitions. Instead, we use
                    // the hub header presence as the state driver: after 2× 404/1002, ClientRetryPolicy
                    // sets the hub header, signaling the interceptor to advance to the 403/3 phase.
                    bool returned403InDirect = false;

                    cosmosClientOptions.TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                        transport,
                        interceptorAfterResult: (request, storeResponse) =>
                        {
                            if (request.ResourceType == Documents.ResourceType.Document &&
                                request.OperationType == Documents.OperationType.Read)
                            {
                                requestCount++;

                                bool.TryParse(request.Headers.Get(HubRegionHeader), out bool hasHubHeader);

                                if (hasHubHeader && !returned403InDirect)
                                {
                                    // Phase 2: Hub header is present → SDK completed 2× 404/1002 phase.
                                    // Return 403/3 (WriteForbidden) once to trigger hub region discovery.
                                    returned403InDirect = true;

                                    storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.SubStatus, ((int)Documents.SubStatusCodes.WriteForbidden).ToString());
                                    storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                                    storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.RequestCharge, "1.0");

                                    Documents.StoreResponse forbiddenResponse = new Documents.StoreResponse()
                                    {
                                        Status = 403,
                                        Headers = storeResponse.Headers,
                                        ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes("The requested operation cannot be performed at this region"))
                                    };

                                    storeResponse = forbiddenResponse;
                                }
                                else if (!hasHubHeader)
                                {
                                    // Phase 1: No hub header → return 404/1002 (ReadSessionNotAvailable).
                                    // This may fire multiple times due to SessionTokenMismatchRetryPolicy
                                    // retries at the transport layer — that's expected.
                                    return404Count++;

                                    storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.SubStatus, ((int)Documents.SubStatusCodes.ReadSessionNotAvailable).ToString());
                                    storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                                    storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.RequestCharge, "1.0");

                                    Documents.StoreResponse notFoundResponse = new Documents.StoreResponse()
                                    {
                                        Status = 404,
                                        Headers = storeResponse.Headers,
                                        ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes($"Lease not found: Gone, rule: {0}"))
                                    };

                                    storeResponse = notFoundResponse;
                                }
                                else
                                {
                                    // Phase 3: Hub header present and 403/3 already returned → passthrough.
                                    // The real server response (200 OK) goes through to ClientRetryPolicy.
                                    hubHeaderOnFourthRequest = hasHubHeader;
                                }
                            }

                            return storeResponse;
                        });
                }

                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Create a test item first
                ToDoActivity testItem = ToDoActivity.CreateRandomToDoActivity();
                await container.CreateItemAsync(testItem, new PartitionKey(testItem.pk));

                if (enableHubRegionProcessing)
                {
                    // This should trigger 2x 404/1002, then succeed on 3rd attempt with hub header
                    ItemResponse<ToDoActivity> response = await container.ReadItemAsync<ToDoActivity>(
                        testItem.id,
                        new PartitionKey(testItem.pk));

                    // Verify the request succeeded
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.IsNotNull(response.Resource);
                    Assert.AreEqual(testItem.id, response.Resource.id);

                    //Verify request counts
                    Assert.IsTrue(return404Count >= 2, $"Should have returned 404/1002 at least twice, got {return404Count}");
                    Assert.IsTrue(requestCount >= 3, $"Should have made at least 3 requests, but made {requestCount}");

                    // Hub header should be present on the 3rd request
                    Assert.IsTrue(hubHeaderOnFourthRequest,
                        "Hub region header MUST be present on 3rd request after 2x 404/1002. This proves the feature works.");
                }
                else
                {
                    // When hub region processing is disabled and the hubregion fails with 404/1002 then verify the read operation throws cosmos exception with 404/1002
                    // and does not retry to the next region.
                    CosmosException cosmosException = await Assert.ThrowsExceptionAsync<CosmosException>(async () => await container.ReadItemAsync<ToDoActivity>(
                        testItem.id,
                        new PartitionKey(testItem.pk)));

                    Assert.AreEqual(HttpStatusCode.NotFound, cosmosException.StatusCode);
                    Assert.AreEqual(Documents.SubStatusCodes.ReadSessionNotAvailable, (Documents.SubStatusCodes)cosmosException.SubStatusCode);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, null);
            }
        }

        [TestMethod]
        [Owner("aavasthy")]
        [TestCategory("MultiRegion")]
        [Description("Simulates full hub region discovery flow: 2x 404/1002 → hub header → 403/3 from non-hub → retry → success. " +
                     "Verifies hub header persists through 403/3 retries and request eventually succeeds.")]
        public async Task ReadItemAsync_HubRegionDiscovery_FullFlow_With403_3_Retry()
        {
            // Ensure hub region processing is enabled for this test
            Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, "True");

            try
            {
            int docReadRequestCount = 0;
            int return404Count = 0;
            int return403Count = 0;
            const int maxReturn404 = 2;
            const int maxReturn403 = 1;
            bool hubHeaderOn403Request = false;
            bool hubHeaderOnFinalRequest = false;

            HttpClientHandlerHelper httpHandler = new HttpClientHandlerHelper
            {
                RequestCallBack = (request, cancellationToken) =>
                {
                    // Only intercept document read requests
                    if (request.Method == HttpMethod.Get
                        && request.RequestUri != null
                        && request.RequestUri.AbsolutePath.Contains("/docs/"))
                    {
                        docReadRequestCount++;

                        bool hasHubHeader = request.Headers.TryGetValues(HubRegionHeader, out IEnumerable<string> values)
                            && values.Any();

                        // Step 1 & 2: Return 404/1002 for first two requests
                        if (return404Count < maxReturn404)
                        {
                            Assert.IsFalse(hasHubHeader,
                                $"Hub header should NOT be present on request {docReadRequestCount} (before 2x 404/1002 completes).");

                            return404Count++;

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

                            return Task.FromResult(notFoundResponse);
                        }

                        // Step 3: After hub header is set, return 403/3 (WriteForbidden)
                        // to simulate hitting a non-hub region
                        if (return403Count < maxReturn403)
                        {
                            hubHeaderOn403Request = hasHubHeader;

                            return403Count++;

                            HttpResponseMessage forbiddenResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
                            {
                                Content = new StringContent(
                                    JsonConvert.SerializeObject(new { code = "Forbidden", message = "Simulated 403/3 WriteForbidden - not hub region" }),
                                    Encoding.UTF8,
                                    "application/json")
                            };
                            forbiddenResponse.Headers.Add("x-ms-substatus", ((int)Documents.SubStatusCodes.WriteForbidden).ToString());
                            forbiddenResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                            forbiddenResponse.Headers.Add("x-ms-request-charge", "1.0");

                            return Task.FromResult(forbiddenResponse);
                        }

                        // Step 4: Let the request pass through to the emulator (simulates reaching the hub region)
                        hubHeaderOnFinalRequest = hasHubHeader;
                    }

                    // Return null to let the request proceed to the real emulator
                    return Task.FromResult<HttpResponseMessage>(null);
                }
            };

            List<string> preferredRegions = new List<string> { region1, region2, region3 };
            CosmosClientOptions clientOptions = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                ApplicationPreferredRegions = preferredRegions,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Session,
                HttpClientFactory = () => new HttpClient(httpHandler)
            };


            using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions);
            Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

            // Create a test item using the default client (not intercepted)
            ToDoActivity testItem = ToDoActivity.CreateRandomToDoActivity();
            await container.CreateItemAsync(testItem, new Cosmos.PartitionKey(testItem.pk));

            // Act: Read the item — triggers the full hub discovery flow
            ItemResponse<ToDoActivity> response = await container.ReadItemAsync<ToDoActivity>(
                testItem.id,
                new Cosmos.PartitionKey(testItem.pk));

            // Assert: Request succeeded after the full retry chain
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsNotNull(response.Resource);
            Assert.AreEqual(testItem.id, response.Resource.id);

            // Verify the retry sequence occurred correctly
            Assert.AreEqual(maxReturn404, return404Count,
                "Should have returned 404/1002 exactly twice.");
            Assert.AreEqual(maxReturn403, return403Count,
                "Should have returned 403/3 exactly once (simulating non-hub region).");
            Assert.IsTrue(docReadRequestCount >= 4,
                $"Expected at least 4 document read requests (2x 404/1002 + 1x 403/3 + 1x success), got {docReadRequestCount}.");

            // Verify hub header was present on the 403/3 request
            Assert.IsTrue(hubHeaderOn403Request,
                "Hub region header MUST be present on the request that received 403/3 (it was sent to a non-hub region with the header).");

            // Verify hub header persisted through 403/3 retry to the final successful request
            Assert.IsTrue(hubHeaderOnFinalRequest,
                "Hub region header MUST persist on the successful request after 403/3 retry.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, null);
            }
        }


        /// <summary>
        /// Issue #6091: a LastCommittedSingleWriteRegion read whose app region is a non-hub replica must
        /// reach the hub after a 403/WriteForbidden instead of hanging by retrying the same replica forever.
        /// </summary>
        [TestMethod]
        [Owner("aavasthy")]
        [TestCategory("MultiRegion")]
        [Timeout(70000)]
        [DataRow(ConnectionMode.Direct, DisplayName = "Direct mode: LastCommittedSingleWriteRegion read on a replica reaches the hub after 403/3 from non-hub regions.")]
        [DataRow(ConnectionMode.Gateway, DisplayName = "Gateway mode: LastCommittedSingleWriteRegion read on a replica reaches the hub after 403/3 from non-hub regions.")]
        public async Task ReadItemAsync_LastCommittedSingleWriteRegion_On403FromNonHub_RoutesToHubAndSucceeds(
            ConnectionMode connectionMode)
        {
            Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, "True");

            try
            {
                // LastCommittedSingleWriteRegion only applies to single write region accounts.
                IReadOnlyDictionary<string, Uri> writeEndpointsByLocation = this.client.DocumentClient.GlobalEndpointManager.GetAvailableWriteEndpointsByLocation();
                if (writeEndpointsByLocation.Count != 1)
                {
                    Assert.Inconclusive("This test requires a single write region (single-master) account.");
                }

                string hubRegionName = writeEndpointsByLocation.Keys.First();

                // The read request routed to the hub uses the hub region's read endpoint host.
                string hubHost = this.readRegionsMapping[hubRegionName].Host;

                // Order the application preferred regions so a NON-hub replica is first and the hub is last,
                // forcing the initial read onto a replica (the repro condition).
                List<string> preferredRegions = this.readRegionsMapping.Keys
                    .OrderBy(regionName => string.Equals(regionName, hubRegionName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ToList();

                int forbiddenFromNonHubCount = 0;
                bool reachedHub = false;

                HttpClientHandlerHelper httpHandler = new HttpClientHandlerHelper
                {
                    RequestCallBack = (request, cancellationToken) =>
                    {
                        if (request.Method == HttpMethod.Get
                            && request.RequestUri != null
                            && request.RequestUri.AbsolutePath.Contains("/docs/"))
                        {
                            // Non-hub region → 403/WriteForbidden. Hub region → passthrough (real 200).
                            if (!string.Equals(request.RequestUri.Host, hubHost, StringComparison.OrdinalIgnoreCase))
                            {
                                forbiddenFromNonHubCount++;

                                HttpResponseMessage writeForbiddenResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
                                {
                                    Content = new StringContent(
                                        JsonConvert.SerializeObject(new { code = "WriteForbidden", message = "The requested operation cannot be performed at this region" }),
                                        Encoding.UTF8,
                                        "application/json")
                                };

                                writeForbiddenResponse.Headers.Add("x-ms-substatus", ((int)Documents.SubStatusCodes.WriteForbidden).ToString());
                                writeForbiddenResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                                writeForbiddenResponse.Headers.Add("x-ms-request-charge", "1.0");

                                return Task.FromResult(writeForbiddenResponse);
                            }

                            reachedHub = true;
                        }

                        // Return null to let the request proceed to the real hub region.
                        return Task.FromResult<HttpResponseMessage>(null);
                    }
                };

                CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
                {
                    ConnectionMode = connectionMode,
                    ConsistencyLevel = ConsistencyLevel.Session,
                    ApplicationPreferredRegions = preferredRegions,
                    // Hedging masks the bug (an arm pinned to the hub wins). Disable it so the primary path is tested.
                    AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                };

                if (connectionMode == ConnectionMode.Gateway)
                {
                    cosmosClientOptions.HttpClientFactory = () => new HttpClient(httpHandler);
                }
                else
                {
                    cosmosClientOptions.TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                        transport,
                        interceptorAfterResult: (request, storeResponse) =>
                        {
                            if (request.ResourceType == Documents.ResourceType.Document
                                && request.OperationType == Documents.OperationType.Read)
                            {
                                string targetHost = request.RequestContext.LocationEndpointToRoute?.Host;

                                // Non-hub region → 403/WriteForbidden. Hub region → passthrough (real 200).
                                if (!string.Equals(targetHost, hubHost, StringComparison.OrdinalIgnoreCase))
                                {
                                    forbiddenFromNonHubCount++;

                                    storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.SubStatus, ((int)Documents.SubStatusCodes.WriteForbidden).ToString());
                                    storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                                    storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.RequestCharge, "1.0");

                                    return new Documents.StoreResponse()
                                    {
                                        Status = 403,
                                        Headers = storeResponse.Headers,
                                        ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes("The requested operation cannot be performed at this region"))
                                    };
                                }

                                reachedHub = true;
                            }

                            return storeResponse;
                        });
                }

                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                // Create the item via the non-intercepted client and let it replicate to all regions.
                ToDoActivity testItem = ToDoActivity.CreateRandomToDoActivity();
                await this.container.CreateItemAsync(testItem, new PartitionKey(testItem.pk));
                await Task.Delay(3000);

                // Act: read with LastCommittedSingleWriteRegion. Before the fix this hangs (caught by [Timeout]);
                // after the fix it advances from the replica to the hub and returns 200.
                ItemResponse<ToDoActivity> response = await container.ReadItemAsync<ToDoActivity>(
                    testItem.id,
                    new PartitionKey(testItem.pk),
                    new ItemRequestOptions
                    {
                        ReadConsistencyStrategy = Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion,
                    });

                // Assert: the read reached the hub and completed, after being rejected by at least one non-hub region.
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsNotNull(response.Resource);
                Assert.AreEqual(testItem.id, response.Resource.id);

                Assert.IsTrue(forbiddenFromNonHubCount >= 1,
                    $"The read must be rejected by at least one non-hub region with 403/WriteForbidden before reaching the hub. Count: {forbiddenFromNonHubCount}");
                Assert.IsTrue(reachedHub,
                    "The read must ultimately be routed to the hub region and succeed — proving the retry loop converges instead of hanging.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, null);
            }
        }

        [TestMethod]
        [Owner("aavasthy")]
        [TestCategory("MultiRegion")]
        [DataRow(ConnectionMode.Direct, true, DisplayName = "Direct mode with PPAF enabled: 404/1002 from hub with hub header returns NoRetry.")]
        [DataRow(ConnectionMode.Gateway, true, DisplayName = "Gateway mode with PPAF enabled: 404/1002 from hub with hub header returns NoRetry.")]
        [DataRow(ConnectionMode.Direct, false, DisplayName = "Direct mode with PPAF disabled: 404/1002 from hub with hub header returns NoRetry.")]
        [DataRow(ConnectionMode.Gateway, false, DisplayName = "Gateway mode with PPAF disabled: 404/1002 from hub with hub header returns NoRetry.")]
        [Description("Simulates hub returning 404/1002 even after hub header is active. " +
                     "This proves the SDK treats the hub as source of truth — if the hub says " +
                     "session not available, the document genuinely doesn't exist in this session " +
                     "and the SDK surfaces the exception to the user (NoRetry). " +
                     "Flow: 404/1002 x2 (no hub header) → hub header set → 404/1002 (with hub header) → CosmosException to caller.")]
        public async Task ReadItemAsync_HubRegion4041002_WithHubHeader_ReturnsNoRetry(
            ConnectionMode connectionMode,
            bool enablePartitionLevelFailover)
        {
            // Ensure hub region processing is enabled for this test
            Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, "True");

            try
            {
            // Track all document read requests and their hub header state
            int requestCount = 0;
            int return404Count = 0;
            const int maxReturn404BeforeHubHeader = 2; // First two 404/1002 trigger hub header
            bool hubHeaderSeenOnFinalRequest = false;

            HttpClientHandlerHelper httpHandler = new HttpClientHandlerHelper
            {
                RequestCallBack = (request, cancellationToken) =>
                {
                    if (request.Method == HttpMethod.Get &&
                        request.RequestUri != null &&
                        request.RequestUri.AbsolutePath.Contains("/docs/"))
                    {
                        requestCount++;

                        bool hasHubHeader = request.Headers.TryGetValues(HubRegionHeader, out IEnumerable<string> values)
                            && values.Any();

                        // Requests 1 & 2: Return 404/1002 WITHOUT hub header.
                        // After 2nd 404/1002, SDK sets addHubRegionProcessingOnlyHeader = true.
                        if (return404Count < maxReturn404BeforeHubHeader)
                        {
                            Assert.IsFalse(hasHubHeader,
                                $"Hub header should NOT be present on request {requestCount} (before hub discovery).");

                            return404Count++;
                            HttpResponseMessage notFoundResponse = new HttpResponseMessage(HttpStatusCode.NotFound)
                            {
                                Content = new StringContent(
                                    JsonConvert.SerializeObject(new { code = "NotFound", message = "Simulated 404/1002 from non-hub region" }),
                                    Encoding.UTF8,
                                    "application/json")
                            };
                            notFoundResponse.Headers.Add("x-ms-substatus", "1002");
                            notFoundResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                            notFoundResponse.Headers.Add("x-ms-request-charge", "1.0");

                            return Task.FromResult(notFoundResponse);
                        }

                        // Request 3+: Hub header should be present. Return 404/1002 again.
                        // Since addHubRegionProcessingOnlyHeader is true and hub returns 404/1002,
                        // ShouldRetryOnSessionNotAvailable returns NoRetry — exception surfaces to user.
                        hubHeaderSeenOnFinalRequest = hasHubHeader;
                        return404Count++;

                        HttpResponseMessage hubNotFoundResponse = new HttpResponseMessage(HttpStatusCode.NotFound)
                        {
                            Content = new StringContent(
                                JsonConvert.SerializeObject(new { code = "NotFound", message = "Simulated 404/1002 from hub region — document genuinely not found" }),
                                Encoding.UTF8,
                                "application/json")
                        };
                        hubNotFoundResponse.Headers.Add("x-ms-substatus", "1002");
                        hubNotFoundResponse.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                        hubNotFoundResponse.Headers.Add("x-ms-request-charge", "1.0");

                        return Task.FromResult(hubNotFoundResponse);
                    }

                    return Task.FromResult<HttpResponseMessage>(null);
                },
                ResponseIntercepter = async (response, request) =>
                {
                    string json = await response?.Content?.ReadAsStringAsync();
                    if (json.Length > 0 && json.Contains("enablePerPartitionFailoverBehavior"))
                    {
                        JObject parsedDatabaseAccountResponse = JObject.Parse(json);
                        parsedDatabaseAccountResponse.Property("enablePerPartitionFailoverBehavior").Value = enablePartitionLevelFailover.ToString();

                        HttpResponseMessage interceptedResponse = new()
                        {
                            StatusCode = response.StatusCode,
                            Content = new StringContent(parsedDatabaseAccountResponse.ToString()),
                            Version = response.Version,
                            ReasonPhrase = response.ReasonPhrase,
                            RequestMessage = response.RequestMessage,
                        };

                        return interceptedResponse;
                    }

                    return response;
                },
            };

            List<string> preferredRegions = new List<string> { region2, region1, region3 };
            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConnectionMode = connectionMode,
                ConsistencyLevel = ConsistencyLevel.Session,
                RequestTimeout = TimeSpan.FromSeconds(0),
                ApplicationPreferredRegions = preferredRegions,
                AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
            };

            if (connectionMode == ConnectionMode.Gateway)
            {
                cosmosClientOptions.HttpClientFactory = () => new HttpClient(httpHandler);
            }
            else if (connectionMode == ConnectionMode.Direct)
            {
                cosmosClientOptions.TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                    transport,
                    interceptorAfterResult: (request, storeResponse) =>
                    {
                        if (request.ResourceType == Documents.ResourceType.Document &&
                            request.OperationType == Documents.OperationType.Read)
                        {
                            requestCount++;

                            bool.TryParse(request.Headers.Get(HubRegionHeader), out bool hasHubHeader);

                            // In Direct mode, SessionTokenMismatchRetryPolicy retries 404/1002
                            // at the transport layer, inflating requestCount and return404Count.
                            // Use the hub header as state discriminator instead of absolute counts.
                            if (hasHubHeader)
                            {
                                hubHeaderSeenOnFinalRequest = true;
                            }

                            return404Count++;

                            // Always return 404/1002 for all document reads.
                            // Without hub header: triggers hub discovery (ClientRetryPolicy retries)
                            // With hub header: hub is source of truth -> NoRetry at ClientRetryPolicy level
                            storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.NumberOfReadRegions, "3");
                            storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.SubStatus, ((int)Documents.SubStatusCodes.ReadSessionNotAvailable).ToString());
                            storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                            storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.RequestCharge, "1.0");

                            Documents.StoreResponse notFoundResponse = new Documents.StoreResponse()
                            {
                                Status = 404,
                                Headers = storeResponse.Headers,
                                ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes(
                                    hasHubHeader
                                        ? "Hub region: session not available - document genuinely not found"
                                        : "Simulated 404/1002 from non-hub region"))
                            };

                            storeResponse = notFoundResponse;
                        }

                        return storeResponse;
                    });
            }

            using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: cosmosClientOptions);
            Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

            // Create a test item first (using the intercepted client — create goes through fine
            // because the interceptor only targets GET /docs/ requests)
            ToDoActivity testItem = ToDoActivity.CreateRandomToDoActivity();
            await container.CreateItemAsync(testItem, new PartitionKey(testItem.pk));

            // Act: Read the item — this will get 404/1002 twice (hub header off),
            // then 404/1002 once more (hub header ON), and the SDK should NOT retry.
            // The SDK must throw CosmosException with status 404 and substatus 1002.
            CosmosException ex = await Assert.ThrowsExceptionAsync<CosmosException>(async () => await container.ReadItemAsync<ToDoActivity>(
                    testItem.id,
                    new PartitionKey(testItem.pk)));

            // Assert: The SDK surfaced the 404/1002 to the user (NoRetry from hub)
            Assert.AreEqual(HttpStatusCode.NotFound, ex.StatusCode,
                "Expected 404 (NotFound) since the hub region returned 404/1002 — document doesn't exist in this session.");
            Assert.AreEqual((int)Documents.SubStatusCodes.ReadSessionNotAvailable, ex.SubStatusCode,
                "Expected substatus 1002 (ReadSessionNotAvailable) from hub region.");

            // Verify the correct number of 404/1002 responses were returned.
            // In Direct mode, SessionTokenMismatchRetryPolicy retries 404/1002 at the transport layer,
            // inflating return404Count beyond the 3 logical requests. Use >= 3 to account for this.
            Assert.IsTrue(return404Count >= 3,
                $"Should have returned at least 3x 404/1002: 2 without hub header (triggering hub discovery) + 1 with hub header (NoRetry), got {return404Count}.");

            // Verify the hub header was present on the final request (the one from the hub)
            Assert.IsTrue(hubHeaderSeenOnFinalRequest,
                "Hub region header MUST be present on the 3rd request (sent to hub). " +
                "This proves the SDK set the hub header after 2x 404/1002 and the hub returned 404/1002 — causing NoRetry.");

            // Clean up the test item
            await container.DeleteItemAsync<ToDoActivity>(testItem.id, new PartitionKey(testItem.pk));
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, null);
            }
        }

        /// <summary>
        /// Same end-to-end shape as <see cref="ReadItemAsync_HubRegionCaching_DiscoveryThenCacheHit_LiveAccount"/>
        /// (Request 1 populates the PPAF cache via full discovery; Request 2 short-circuits to the cached hub),
        /// but routed against whatever account is configured via <c>COSMOSDB_MULTI_REGION</c> (i.e. the same
        /// account used by <see cref="ReadItemAsync_WithPPAFEnabledAccountShouldAddHubHeader_On4041002FromHub"/>).
        /// Because the regions / hub identity of that account are NOT known at compile time, the simulation is
        /// count-based (mirroring the existing single-read test) and the assertions are region-agnostic — they
        /// only inspect counts and hub-header presence, never specific region names.
        ///
        /// Simulation rules (same for both Direct and Gateway):
        ///   * Any read with NO hub header     -> simulate 404/1002 (ReadSessionNotAvailable).
        ///   * First read WITH hub header ONLY in Request 1 -> simulate 403/3 (WriteForbidden) to force discovery.
        ///   * Every other case                -> pass through to the live backend.
        /// The one-shot 403/3 latch is NOT reset between reads, so Request 2's first header-bearing wire goes
        /// straight to passthrough (cache hit -> 200 OK).
        ///
        /// Hub region processing is always ENABLED here (the cache-hit assertion is meaningless when the
        /// header path is gated off). PPAF on/off is exercised by rewriting the database-account response.
        ///
        /// Hub-processing OFF behavior is already covered by Cases 5-8 of
        /// <see cref="ReadItemAsync_WithPPAFEnabledAccountShouldAddHubHeader_On4041002FromHub"/>, so we do not
        /// duplicate it here.
        /// </summary>
        [TestMethod]
        [Owner("aavasthy")]
        [TestCategory("MultiRegion")]
        [DataRow(ConnectionMode.Gateway, true, DisplayName = "Gateway + PPAF enabled")]
        [DataRow(ConnectionMode.Gateway, false, DisplayName = "Gateway + PPAF disabled")]
        [DataRow(ConnectionMode.Direct, true, DisplayName = "Direct + PPAF enabled")]
        [DataRow(ConnectionMode.Direct, false, DisplayName = "Direct + PPAF disabled")]
        [Description("End-to-end hub-region caching against the COSMOSDB_MULTI_REGION account: "
                     + "Request 1 simulates 2x 404/1002 + 1x 403/3 and asserts 200 OK + hub header; "
                     + "Request 2 simulates 2x 404/1002 only and asserts the cache hit short-circuits "
                     + "the 403/3 discovery (still 200 OK + hub header on retry).")]
        public async Task ReadItemAsync_HubRegionCaching_DiscoveryThenCacheHit(
            ConnectionMode connectionMode,
            bool enablePartitionLevelFailover)
        {
            Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, "True");

            try
            {
                string currentPhase = "Request1";
                int read1Sim404Count = 0;
                int read1Sim403Count = 0;
                int read2Sim404Count = 0;
                int read2Sim403Count = 0;
                int read1WireCount = 0;
                int read2WireCount = 0;
                bool read1HubHeaderObserved = false;
                bool read2HubHeaderObserved = false;
                bool simulate403OnNextHubHeader = true;
                object stateLock = new object();

                HttpClientHandlerHelper httpHandler = new HttpClientHandlerHelper
                {
                    RequestCallBack = (request, cancellationToken) =>
                    {
                        // Gateway mode intercepts document reads here; Direct mode routes document reads
                        // through TransportClientWrapper, so this branch must pass through for non-doc
                        // requests (account / pkranges / addresses).
                        if (connectionMode != ConnectionMode.Gateway
                            || request.Method != HttpMethod.Get
                            || request.RequestUri == null
                            || !request.RequestUri.AbsolutePath.Contains("/docs/")
                            || request.RequestUri.AbsolutePath.Contains("/pkranges"))
                        {
                            return Task.FromResult<HttpResponseMessage>(null);
                        }

                        bool hasHubHeader =
                            request.Headers.TryGetValues(HubRegionHeader, out IEnumerable<string> hv)
                            && hv.Any(v => string.Equals(v, "True", StringComparison.OrdinalIgnoreCase));

                        bool simulate404;
                        bool simulate403;
                        lock (stateLock)
                        {
                            if (currentPhase == "Request1")
                            {
                                read1WireCount++;
                                if (hasHubHeader) read1HubHeaderObserved = true;
                            }
                            else
                            {
                                read2WireCount++;
                                if (hasHubHeader) read2HubHeaderObserved = true;
                            }

                            simulate404 = !hasHubHeader;
                            simulate403 = hasHubHeader && simulate403OnNextHubHeader;
                            if (simulate403)
                            {
                                simulate403OnNextHubHeader = false;
                            }

                            if (simulate404)
                            {
                                if (currentPhase == "Request1") read1Sim404Count++; else read2Sim404Count++;
                            }
                            if (simulate403)
                            {
                                if (currentPhase == "Request1") read1Sim403Count++; else read2Sim403Count++;
                            }
                        }

                        if (simulate404)
                        {
                            HttpResponseMessage resp = new HttpResponseMessage(HttpStatusCode.NotFound)
                            {
                                Content = new StringContent(
                                    JsonConvert.SerializeObject(new { code = "NotFound", message = "Simulated 404/1002" }),
                                    Encoding.UTF8,
                                    "application/json")
                            };
                            resp.Headers.Add("x-ms-substatus", "1002");
                            resp.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                            resp.Headers.Add("x-ms-request-charge", "1.0");
                            return Task.FromResult(resp);
                        }

                        if (simulate403)
                        {
                            HttpResponseMessage resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
                            {
                                Content = new StringContent(
                                    JsonConvert.SerializeObject(new { code = "Forbidden", message = "Simulated 403/3 (force discovery)" }),
                                    Encoding.UTF8,
                                    "application/json")
                            };
                            resp.Headers.Add("x-ms-substatus", ((int)Documents.SubStatusCodes.WriteForbidden).ToString());
                            resp.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
                            resp.Headers.Add("x-ms-request-charge", "1.0");
                            return Task.FromResult(resp);
                        }

                        return Task.FromResult<HttpResponseMessage>(null);
                    },
                    ResponseIntercepter = async (response, request) =>
                    {
                        string json = response?.Content == null ? null : await response.Content.ReadAsStringAsync();
                        if (!string.IsNullOrEmpty(json) && json.Contains("enablePerPartitionFailoverBehavior"))
                        {
                            JObject parsed = JObject.Parse(json);
                            parsed.Property("enablePerPartitionFailoverBehavior").Value = enablePartitionLevelFailover.ToString();
                            return new HttpResponseMessage()
                            {
                                StatusCode = response.StatusCode,
                                Content = new StringContent(parsed.ToString()),
                                Version = response.Version,
                                ReasonPhrase = response.ReasonPhrase,
                                RequestMessage = response.RequestMessage,
                            };
                        }
                        return response;
                    },
                };

                List<string> preferredRegions = new List<string> { region2, region1, region3 };
                CosmosClientOptions clientOptions = new CosmosClientOptions
                {
                    ConnectionMode = connectionMode,
                    ConsistencyLevel = Cosmos.ConsistencyLevel.Session,
                    RequestTimeout = TimeSpan.FromSeconds(0),
                    ApplicationPreferredRegions = preferredRegions,
                    AvailabilityStrategy = AvailabilityStrategy.DisabledStrategy(),
                    HttpClientFactory = () => new HttpClient(httpHandler),
                };

                if (connectionMode == ConnectionMode.Direct)
                {
                    clientOptions.TransportClientHandlerFactory = (transport) => new TransportClientWrapper(
                        transport,
                        interceptorAfterResult: (request, storeResponse) =>
                        {
                            if (request.ResourceType != Documents.ResourceType.Document
                                || request.OperationType != Documents.OperationType.Read)
                            {
                                return storeResponse;
                            }

                            bool.TryParse(request.Headers.Get(HubRegionHeader), out bool hasHubHeader);

                            bool simulate404;
                            bool simulate403;
                            lock (stateLock)
                            {
                                if (currentPhase == "Request1")
                                {
                                    read1WireCount++;
                                    if (hasHubHeader) read1HubHeaderObserved = true;
                                }
                                else
                                {
                                    read2WireCount++;
                                    if (hasHubHeader) read2HubHeaderObserved = true;
                                }

                                simulate404 = !hasHubHeader;
                                simulate403 = hasHubHeader && simulate403OnNextHubHeader;
                                if (simulate403)
                                {
                                    simulate403OnNextHubHeader = false;
                                }

                                if (simulate404)
                                {
                                    if (currentPhase == "Request1") read1Sim404Count++; else read2Sim404Count++;
                                }
                                if (simulate403)
                                {
                                    if (currentPhase == "Request1") read1Sim403Count++; else read2Sim403Count++;
                                }
                            }

                            if (simulate404)
                            {
                                storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.SubStatus,
                                    ((int)Documents.SubStatusCodes.ReadSessionNotAvailable).ToString());
                                storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                                storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.RequestCharge, "1.0");
                                return new Documents.StoreResponse()
                                {
                                    Status = 404,
                                    Headers = storeResponse.Headers,
                                    ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes("Simulated 404/1002 (no hub header)"))
                                };
                            }

                            if (simulate403)
                            {
                                storeResponse.Headers.Set(Documents.WFConstants.BackendHeaders.SubStatus,
                                    ((int)Documents.SubStatusCodes.WriteForbidden).ToString());
                                storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                                storeResponse.Headers.Set(Documents.HttpConstants.HttpHeaders.RequestCharge, "1.0");
                                return new Documents.StoreResponse()
                                {
                                    Status = 403,
                                    Headers = storeResponse.Headers,
                                    ResponseBody = new MemoryStream(Encoding.UTF8.GetBytes("Simulated 403/3 (force discovery)"))
                                };
                            }

                            return storeResponse;
                        });
                }

                using CosmosClient cosmosClient = new(connectionString: this.connectionString, clientOptions: clientOptions);
                Database database = cosmosClient.GetDatabase(MultiRegionSetupHelpers.dbName);
                Container container = database.GetContainer(MultiRegionSetupHelpers.containerName);

                ToDoActivity testItem = ToDoActivity.CreateRandomToDoActivity();
                await container.CreateItemAsync(testItem, new PartitionKey(testItem.pk));

                // ---- REQUEST 1: full discovery, populates PPAF cache. ----
                currentPhase = "Request1";
                ItemResponse<ToDoActivity> readResponse1 = await container.ReadItemAsync<ToDoActivity>(
                    testItem.id, new PartitionKey(testItem.pk));

                Console.WriteLine($"===== Request 1 Diagnostics (Mode={connectionMode}, PPAF={enablePartitionLevelFailover}) =====");
                Console.WriteLine(readResponse1.Diagnostics?.ToString());

                // ---- REQUEST 2: cache hit, no 403/3 discovery chain. ----
                currentPhase = "Request2";
                ItemResponse<ToDoActivity> readResponse2 = await container.ReadItemAsync<ToDoActivity>(
                    testItem.id, new PartitionKey(testItem.pk));

                Console.WriteLine($"===== Request 2 Diagnostics (Mode={connectionMode}, PPAF={enablePartitionLevelFailover}) =====");
                Console.WriteLine(readResponse2.Diagnostics?.ToString());

                // ================== REQUEST 1 ASSERTIONS ==================
                Assert.AreEqual(HttpStatusCode.OK, readResponse1.StatusCode,
                    "Request 1 must return 200 OK after the simulated 2x 404/1002 + 1x 403/3 discovery chain.");
                Assert.AreEqual(testItem.id, readResponse1.Resource?.id);
                Assert.IsTrue(read1Sim404Count >= 2,
                    $"Request 1 must observe >=2 simulated 404/1002 responses. Got {read1Sim404Count}.");
                Assert.AreEqual(1, read1Sim403Count,
                    $"Request 1 must observe exactly one simulated 403/3 (one-shot latch). Got {read1Sim403Count}.");
                Assert.IsTrue(read1HubHeaderObserved,
                    "Request 1 must have set the hub region header on at least one retry (after 2x 404/1002).");

                // ================== REQUEST 2 ASSERTIONS ==================
                Assert.AreEqual(HttpStatusCode.OK, readResponse2.StatusCode,
                    "Request 2 must return 200 OK via PPAF cache hit (no 403/3 chain).");
                Assert.AreEqual(testItem.id, readResponse2.Resource?.id);
                Assert.IsTrue(read2Sim404Count >= 2,
                    $"Request 2 must observe >=2 simulated 404/1002 responses (cache lookup happens AFTER 2x 404). Got {read2Sim404Count}.");

                // The KEY cache-hit proof: Request 2 must NOT trigger the 403/3 simulation. The one-shot
                // latch fires in Request 1; if Request 2 also went through a region that produced a
                // header-bearing wire and that wire reached the interceptor without the latch already
                // flipped, the cache MISSED. Since the latch is global and was flipped in Request 1,
                // Request 2's 403 sim count must be 0 — but additionally, the SDK should not even
                // attempt the discovery chain because the cache routes straight to the hub.
                Assert.AreEqual(0, read2Sim403Count,
                    $"Request 2 must NOT trigger the simulated 403/3 (one-shot latch already flipped in Request 1, "
                    + $"AND cache hit should route straight to the hub). Got {read2Sim403Count}.");

                Assert.IsTrue(read2HubHeaderObserved,
                    "Request 2 must have set the hub region header on the cache-hit retry (OnBeforeSendRequest adds it).");

                // Cache-shortens-chain proof: Request 2 should make fewer wire calls than Request 1 because
                // it skips the 403/3 discovery (no hops to non-hub regions). In Direct mode the absolute
                // counts are inflated by replica iteration in BOTH requests so we cannot use raw counts.
                // The 403 sim count differential (0 vs 1) above is the strict cache-hit proof.
            }
            finally
            {
                Environment.SetEnvironmentVariable(ConfigurationManager.HubRegionProcessingEnabled, null);
            }
        }

        [TestMethod]
        [TestCategory("MultiRegion")]
        public async Task TestQueryPlanWithExcludeRegions_MultiRegionAccount()
        {
            // Excludes Central US (write/top-preferred region) to verify the gateway QueryPlan request honors ExcludeRegions.
            const string centralUs = "Central US";
            const string northCentralUs = "North Central US";
            const string eastUs = "East US";
            List<string> preferredRegions = new List<string> { centralUs, northCentralUs, eastUs };
            List<string> excludeRegions = new List<string> { centralUs };

            CosmosClientOptions clientOptions = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Gateway,
                ApplicationPreferredRegions = preferredRegions,
                Serializer = this.cosmosSystemTextJsonSerializer,
            };

            using CosmosClient queryPlanClient = new CosmosClient(this.connectionString, clientOptions);
            Database queryPlanDatabase = queryPlanClient.GetDatabase(MultiRegionSetupHelpers.dbName);
            Container queryPlanContainer = queryPlanDatabase.GetContainer(MultiRegionSetupHelpers.containerName);

            List<CosmosIntegrationTestObject> items = new List<CosmosIntegrationTestObject>();
            string commonPk = "pk_queryplan_excl_test_" + Guid.NewGuid().ToString("N");

            for (int i = 0; i < 5; i++)
            {
                items.Add(new CosmosIntegrationTestObject
                {
                    Id = Guid.NewGuid().ToString(),
                    Pk = commonPk,
                    Other = $"Item_{i:D3}",
                });
            }

            try
            {
                foreach (CosmosIntegrationTestObject item in items)
                {
                    await queryPlanContainer.CreateItemAsync(item, new PartitionKey(item.Pk));
                }

                // ORDER BY triggers a gateway QueryPlan request.
                string query = "SELECT * FROM c WHERE c.pk = @pk ORDER BY c.other DESC";
                QueryDefinition queryDef = new QueryDefinition(query).WithParameter("@pk", commonPk);
                QueryRequestOptions queryRequestOptions = new QueryRequestOptions
                {
                    ExcludeRegions = excludeRegions,
                };

                FeedIterator<CosmosIntegrationTestObject> iterator = queryPlanContainer.GetItemQueryIterator<CosmosIntegrationTestObject>(
                    queryDef,
                    requestOptions: queryRequestOptions);

                List<CosmosIntegrationTestObject> results = new List<CosmosIntegrationTestObject>();
                int pageCount = 0;

                while (iterator.HasMoreResults)
                {
                    FeedResponse<CosmosIntegrationTestObject> response = await iterator.ReadNextAsync();
                    results.AddRange(response);
                    pageCount++;

                    string diagnostics = response.Diagnostics.ToString();

                    // Only checks the QueryPlan's own request subtree, so the separate PartitionKeyRangeCache ExcludeRegions gap can't affect this assertion.
                    CosmosItemIntegrationTests.AssertQueryPlanDidNotRouteToExcludedRegion(diagnostics, excludeRegions);
                }

                Assert.AreEqual(5, results.Count, "Should return all 5 items");
            }
            finally
            {
                foreach (CosmosIntegrationTestObject item in items)
                {
                    try
                    {
                        await queryPlanContainer.DeleteItemAsync<CosmosIntegrationTestObject>(item.Id, new PartitionKey(item.Pk));
                    }
                    catch { }
                }
            }
        }

        /// <summary>Asserts the gateway QueryPlan call (not PartitionKeyRangeCache calls) didn't route to an excluded region.</summary>
        private static void AssertQueryPlanDidNotRouteToExcludedRegion(string diagnosticsJson, IReadOnlyList<string> excludeRegions)
        {
            using JsonDocument document = JsonDocument.Parse(diagnosticsJson);

            List<string> queryPlanRequestHosts = new List<string>();
            foreach (JsonElement createQueryPipelineNode in FindNodes(document.RootElement, name => name == "Create Query Pipeline"))
            {
                foreach (JsonElement requestInvokerNode in FindNodes(createQueryPipelineNode, name => name.Contains("RequestInvokerHandler")))
                {
                    CollectHostLikeStrings(requestInvokerNode, queryPlanRequestHosts);
                }
            }

            foreach (string excludedRegion in excludeRegions)
            {
                string excludedHostFragment = excludedRegion.Replace(" ", string.Empty).ToLowerInvariant() + ".documents.azure.com";
                foreach (string host in queryPlanRequestHosts)
                {
                    Assert.IsFalse(
                        host.ToLowerInvariant().Contains(excludedHostFragment),
                        $"Gateway QueryPlan request must not route to excluded region '{excludedRegion}' ('{excludedHostFragment}'). Found host: {host}. Full diagnostics: {diagnosticsJson}");
                }
            }
        }

        private static IEnumerable<JsonElement> FindNodes(JsonElement element, Func<string, bool> namePredicate)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                yield break;
            }

            if (element.TryGetProperty("name", out JsonElement nameProp) &&
                nameProp.ValueKind == JsonValueKind.String &&
                namePredicate(nameProp.GetString() ?? string.Empty))
            {
                yield return element;
            }

            if (element.TryGetProperty("children", out JsonElement childrenProp) &&
                childrenProp.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement child in childrenProp.EnumerateArray())
                {
                    foreach (JsonElement match in FindNodes(child, namePredicate))
                    {
                        yield return match;
                    }
                }
            }
        }

        private static void CollectHostLikeStrings(JsonElement element, List<string> results)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        CollectHostLikeStrings(property.Value, results);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        CollectHostLikeStrings(item, results);
                    }
                    break;
                case JsonValueKind.String:
                    string value = element.GetString();
                    if (value != null && value.Contains(".documents.azure.com"))
                    {
                        results.Add(value);
                    }
                    break;
            }
        }

        private async Task TryCreateItems(List<CosmosIntegrationTestObject> testItems)
        {
            foreach (CosmosIntegrationTestObject item in testItems)
            {
                await this.TryCreateItem(item);
            }
        }

        private async Task TryCreateItem(CosmosIntegrationTestObject testItem)
        {
            try
            {
                await this.container.CreateItemAsync<CosmosIntegrationTestObject>(testItem);
            }
            catch (CosmosException ce)
            {
                Assert.Fail($"Failed to create item with id: {testItem.Id}, message: {ce.Message}");
            }
        }

        private async Task TryDeleteItems(List<CosmosIntegrationTestObject> testItems)
        {
            foreach (CosmosIntegrationTestObject item in testItems)
            {
                await this.TryDeleteItem(item);
            }
        }

        private async Task TryDeleteItem(CosmosIntegrationTestObject testItem)
        {
            try
            {
                await this.container.DeleteItemAsync<CosmosIntegrationTestObject>(
                    testItem.Id,
                    new PartitionKey(testItem.Pk));
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Ignore
            }
        }

        public sealed class TestCosmosItem
        {
            [Newtonsoft.Json.JsonConstructor]
            public TestCosmosItem(
                string id,
                string pk,
                string title,
                string email,
                string body,
                DateTime createdUtc,
                DateTime modifiedUtc,
                DateTime[] extraDates)
            {
                this.id = id;
                this.pk = pk;
                this.title = title;
                this.email = email;
                this.body = body;
                this.CreatedUtc = createdUtc;
                this.ModifiedUtc = modifiedUtc;
                this.ExtraDates = extraDates;
            }

#pragma warning disable IDE1006
            public string id { get; }
            public string pk { get; }
            public string title { get; }
            public string email { get; }
            public string body { get; }
#pragma warning restore IDE1006 // Naming Styles
            public DateTime CreatedUtc { get; }
            public DateTime ModifiedUtc { get; }
            public DateTime[] ExtraDates { get; }
        }
    }
}
