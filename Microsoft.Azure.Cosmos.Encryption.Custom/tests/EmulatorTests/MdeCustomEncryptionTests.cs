//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Security.Cryptography;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Data.Encryption.Cryptography;
    using Microsoft.Extensions.Caching.Distributed;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;
    using static Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.LegacyEncryptionTests;
    using EncryptionKeyWrapMetadata = EncryptionKeyWrapMetadata;
    using DataEncryptionKey = DataEncryptionKey;
    using Newtonsoft.Json.Linq;
    using Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.Utils;

    [TestClass]
    public class MdeCustomEncryptionTests
    {
        private static readonly Uri masterKeyUri1 = new("https://demo.keyvault.net/keys/samplekey1/03ded886623sss09bzc60351e536a111");
        private static readonly Uri masterKeyUri2 = new("https://demo.keyvault.net/keys/samplekey2/47d306aeaaeyyyaabs9467235460dc22");
        private static readonly EncryptionKeyWrapMetadata metadata1 = new(name: "metadata1", value: masterKeyUri1.ToString());
        private static readonly EncryptionKeyWrapMetadata metadata2 = new(name: "metadata2", value: masterKeyUri2.ToString());
        private const string dekId = "mydek";
        private const string legacydekId = "mylegacydek";
        private const int ExpectedLegacyFormatVersion = 2;
        private const int ExpectedMdeFormatVersion = 3;
        private const string LegacyPreview07Algorithm = "AEAes256CbcHmacSha256Randomized";
        private const string ExpectedMdeAlgorithm = "MdeAeadAes256CbcHmac256Randomized";
        private const string LegacyPreview07PackageSha256 = "121AA0ED2A518D1F791992AC4E6A90B8E3A16A9BEDE4CB719F6156CF384398F8";
        private const string LegacyPreview07AssemblySha256 = "064FE92B0CC610B3F6CB5E290DA3DFA231643FADB7DC974D01FFDE8D9AEBA3AC";
        private const string LegacyPreview07FixtureSha256 = "62B7F88E998A77A19D2A9F86094376D0BBA059DAB27C511659CA437B91B50E14";
        private static CosmosClient client;
        private static Database database;
        private static DataEncryptionKeyProperties dekProperties;
        private static Container itemContainer;
        private static Container encryptionContainer;
        private static Container itemContainerForChangeFeed;
        private static Container encryptionContainerForChangeFeed;
        private static Container keyContainer;
        private static TestEncryptionKeyStoreProvider testKeyStoreProvider;
        private static CosmosDataEncryptionKeyProvider dekProvider;
        private static TestEncryptor encryptor;
        private static GatewayMigrationTestFixture MigrationFixture => MdeGatewayMigrationTests.Fixture;
        private static Database migrationDatabase => MigrationFixture.Database;
        private static DataEncryptionKeyProperties migrationDekProperties => MigrationFixture.DekProperties;
        private static Container migrationItemContainer => MigrationFixture.ItemContainer;
        private static Container migrationEncryptionContainer => MigrationFixture.EncryptionContainer;
        private static Container migrationKeyContainer => MigrationFixture.KeyContainer;
        private static EncryptionKeyStoreProvider migrationKeyStoreProvider => MigrationFixture.KeyStoreProvider;
        private static Encryptor migrationEncryptor => MigrationFixture.Encryptor;


        private static TestKeyWrapProvider legacytestKeyWrapProvider;
        private static CosmosDataEncryptionKeyProvider dualDekProvider;
        private const string metadataUpdateSuffix = "updated";
        private static readonly TimeSpan cacheTTL = TimeSpan.FromDays(1);
        private static TestEncryptor encryptorWithDualWrapProvider;


        [ClassInitialize]
        public static async Task ClassInitialize(TestContext context)
        {
            _ = context;

            client = CreateSharedClient();
            database = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            keyContainer = await database.CreateContainerAsync(Guid.NewGuid().ToString(), "/id", 400);
            itemContainer = await database.CreateContainerAsync(Guid.NewGuid().ToString(), "/PK", 400);
            itemContainerForChangeFeed = await database.CreateContainerAsync(Guid.NewGuid().ToString(), "/PK", 400);

            testKeyStoreProvider = new TestEncryptionKeyStoreProvider();
            await LegacyClassInitializeAsync();

            MdeCustomEncryptionTests.encryptor = new TestEncryptor(MdeCustomEncryptionTests.dekProvider);
            MdeCustomEncryptionTests.encryptionContainer = MdeCustomEncryptionTests.itemContainer.WithEncryptor(encryptor);
            MdeCustomEncryptionTests.encryptionContainerForChangeFeed = MdeCustomEncryptionTests.itemContainerForChangeFeed.WithEncryptor(encryptor);
            
            await MdeCustomEncryptionTests.dekProvider.InitializeAsync(MdeCustomEncryptionTests.database, MdeCustomEncryptionTests.keyContainer.Id);
            MdeCustomEncryptionTests.dekProperties = await MdeCustomEncryptionTests.CreateDekAsync(MdeCustomEncryptionTests.dekProvider, MdeCustomEncryptionTests.dekId);
        }

        [ClassCleanup]
        public static async Task ClassCleanup()
        {
            if (database != null)
            {
                using (await database.DeleteStreamAsync()) { }
            }

            client?.Dispose();
        }

        internal static CosmosClient CreateSharedClient()
        {
            return TestCommon.CreateCosmosClient();
        }

        internal static async Task InitializeGatewayMigrationFixtureAsync(
            GatewayMigrationTestFixture fixture)
        {
            fixture.Client = MdeGatewayMigrationTests.CreateMigrationClient();
            fixture.Database = await fixture.Client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            fixture.KeyContainer = await CreateGatewayMigrationContainerAsync(fixture.Database, Guid.NewGuid().ToString(), "/id", Task.Delay);
            fixture.ItemContainer = await CreateGatewayMigrationContainerAsync(fixture.Database, Guid.NewGuid().ToString(), "/PK", Task.Delay);
            fixture.KeyStoreProvider = new TestEncryptionKeyStoreProvider();
#pragma warning disable CS0618
            CosmosDataEncryptionKeyProvider migrationDekProvider = new (
                new TestKeyWrapProvider(),
                fixture.KeyStoreProvider);
#pragma warning restore CS0618
            await migrationDekProvider.InitializeAsync(fixture.Database, fixture.KeyContainer.Id);
            fixture.DekProperties = await CreateDekAsync(migrationDekProvider, dekId);
            fixture.Encryptor = new TestEncryptor(migrationDekProvider);
            fixture.EncryptionContainer = fixture.ItemContainer.WithEncryptor(fixture.Encryptor);
        }

        internal static async Task<Container> CreateGatewayMigrationContainerAsync(
            Database database,
            string id,
            string partitionKeyPath,
            Func<TimeSpan, CancellationToken, Task> delayAsync)
        {
            const int throughput = 400;
            const int capacitySubstatusCode = 1007;
            try
            {
                return await database.CreateContainerAsync(id, partitionKeyPath, throughput);
            }
            catch (CosmosException exception) when (
                exception.StatusCode == HttpStatusCode.ServiceUnavailable &&
                exception.SubStatusCode == capacitySubstatusCode)
            {
                using CancellationTokenSource recoveryBudget = new (TimeSpan.FromSeconds(30));
                await delayAsync(TimeSpan.FromMilliseconds(500), recoveryBudget.Token);

                // The first request may have created the container before returning an error.
                return await database.CreateContainerIfNotExistsAsync(
                    id, partitionKeyPath, throughput, cancellationToken: recoveryBudget.Token);
            }
        }

        internal static async Task CleanupGatewayMigrationFixtureAsync(
            GatewayMigrationTestFixture fixture)
        {
            if (fixture.Database != null)
            {
                using (await fixture.Database.DeleteStreamAsync()) { }
            }

            fixture.Client?.Dispose();
            fixture.Reset();
        }

        [DataTestMethod]
        [DataRow(true, false)]
        [DataRow(true, true)]
        [DataRow(false, false)]
        [DataRow(false, true)]
        public async Task EncryptionDistributedCacheReadFailureFallsBack(bool useGateway, bool internalCancellation)
        {
            string keyId = Guid.NewGuid().ToString();
            await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, keyId);
            Mock<IDistributedCache> cache = CreateDistributedCache();
            cache.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((key, token) => Task.FromException<byte[]>(
                    internalCancellation
                        ? new OperationCanceledException("simulated internal cache cancellation")
                        : new TimeoutException("simulated cache timeout")));

            KeyReadObserver observer = new KeyReadObserver(keyId);
            using CosmosClient testClient = CreateCacheTestClient(useGateway, observer);
            Container plainContainer = testClient.GetContainer(database.Id, itemContainer.Id);
            LegacyEncryptionTests.TestDoc document = LegacyEncryptionTests.TestDoc.Create();

            await using (CosmosDataEncryptionKeyProvider provider = CreateCacheTestProvider(testClient, cache.Object, keyId))
            {
                Container encryptedContainer = plainContainer.WithEncryptor(new CosmosEncryptor(provider));
                ItemResponse<LegacyEncryptionTests.TestDoc> created = await encryptedContainer.CreateItemAsync(
                    document,
                    new PartitionKey(document.PK),
                    GetRequestOptions(keyId, LegacyEncryptionTests.TestDoc.PathsToEncrypt));

                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                Assert.AreEqual(document, created.Resource);
                Assert.AreEqual(1, observer.KeyReadCount, "The cold provider must read the real key item.");
            }

            ItemResponse<JObject> stored = await plainContainer.ReadItemAsync<JObject>(document.Id, new PartitionKey(document.PK));
            Assert.AreEqual(HttpStatusCode.OK, stored.StatusCode);
            Assert.AreEqual(document.Id, stored.Resource.Value<string>("id"));
            Assert.AreEqual(document.PK, stored.Resource.Value<string>(nameof(document.PK)));
            Assert.AreEqual(document.NonSensitive, stored.Resource.Value<string>(nameof(document.NonSensitive)));
            JToken encryptedSensitive = stored.Resource[nameof(document.Sensitive)];
            Assert.IsNotNull(encryptedSensitive, "MDE must preserve the encrypted property.");
            Assert.AreEqual(JTokenType.String, encryptedSensitive.Type);
            string encryptedValue = encryptedSensitive.Value<string>();
            Assert.AreNotEqual(document.Sensitive, encryptedValue, "The independent stored-item read must not expose plaintext.");
            Assert.IsTrue(Convert.FromBase64String(encryptedValue).Length > 0, "The stored property must contain encrypted bytes.");
            Assert.IsNotNull(stored.Resource["_ei"], "The stored item must contain encryption metadata.");

            await using (CosmosDataEncryptionKeyProvider provider = CreateCacheTestProvider(testClient, cache.Object, keyId))
            {
                Container encryptedContainer = plainContainer.WithEncryptor(new CosmosEncryptor(provider));
                ItemResponse<LegacyEncryptionTests.TestDoc> read = await encryptedContainer.ReadItemAsync<LegacyEncryptionTests.TestDoc>(
                    document.Id,
                    new PartitionKey(document.PK));

                Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
                Assert.AreEqual(document, read.Resource);
                Assert.AreEqual(2, observer.KeyReadCount, "A second cold provider must independently fetch the real key to decrypt.");
            }

            cache.Verify(value => value.GetAsync(It.IsAny<string>(), CancellationToken.None), Times.Exactly(2));
            cache.Verify(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task EncryptionDistributedCacheCallerCancellation(bool useGateway)
        {
            string keyId = Guid.NewGuid().ToString();
            await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, keyId);
            Mock<IDistributedCache> cache = CreateDistributedCache();
            KeyReadObserver observer = new KeyReadObserver(keyId);
            using CosmosClient testClient = CreateCacheTestClient(useGateway, observer);
            Container plainContainer = testClient.GetContainer(database.Id, itemContainer.Id);
            await using CosmosDataEncryptionKeyProvider provider = CreateCacheTestProvider(testClient, cache.Object, keyId);
            Container encryptedContainer = plainContainer.WithEncryptor(new CosmosEncryptor(provider));
            LegacyEncryptionTests.TestDoc document = LegacyEncryptionTests.TestDoc.Create();
            EncryptionItemRequestOptions options = GetRequestOptions(keyId, LegacyEncryptionTests.TestDoc.PathsToEncrypt);
            using CancellationTokenSource caller = new CancellationTokenSource();
            caller.Cancel();

            try
            {
                await encryptedContainer.CreateItemAsync(document, new PartitionKey(document.PK), options, caller.Token);
                Assert.Fail("A pre-cancelled caller must not create the encrypted item.");
            }
            catch (OperationCanceledException)
            {
                Assert.IsTrue(caller.IsCancellationRequested);
            }

            cache.Verify(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.AreEqual(0, observer.KeyReadCount);
            using (ResponseMessage absent = await plainContainer.ReadItemStreamAsync(document.Id, new PartitionKey(document.PK)))
            {
                Assert.AreEqual(HttpStatusCode.NotFound, absent.StatusCode);
            }

            ItemResponse<LegacyEncryptionTests.TestDoc> created = await encryptedContainer.CreateItemAsync(document, new PartitionKey(document.PK), options);
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            Assert.AreEqual(document, created.Resource);
            ItemResponse<LegacyEncryptionTests.TestDoc> read = await encryptedContainer.ReadItemAsync<LegacyEncryptionTests.TestDoc>(document.Id, new PartitionKey(document.PK));
            Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
            Assert.AreEqual(document, read.Resource);
            cache.Verify(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.AreEqual(1, observer.KeyReadCount, "The uncancelled control must activate the real key-read observer.");
        }

        [TestMethod]
        public async Task EncryptionCreateDek()
        {
            string dekId = "anotherDek";
            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, dekId);
            Assert.AreEqual(
                new EncryptionKeyWrapMetadata(name: "metadata1", value: metadata1.Value),
                dekProperties.EncryptionKeyWrapMetadata);

            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKeyProperties readProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);
        }

        [TestMethod]
        public async Task FetchDataEncryptionKeyWithRawKey()
        {
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKey k = await dekProvider.FetchDataEncryptionKeyAsync(dekProperties.Id, dekProperties.EncryptionAlgorithm, CancellationToken.None);
            Assert.IsNotNull(k.RawKey);
        }

        [TestMethod]
        public async Task FetchDataEncryptionKeyWithoutRawKey()
        {
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKey k = await dekProvider.FetchDataEncryptionKeyWithoutRawKeyAsync(dekProperties.Id, dekProperties.EncryptionAlgorithm, CancellationToken.None);
            Assert.IsNull(k.RawKey);
        }

        [TestMethod]
        [Obsolete("Obsoleted algorithm")]
        public async Task FetchDataEncryptionKeyMdeDEKAndLegacyBasedAlgorithm()
        {
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKey k = await dekProvider.FetchDataEncryptionKeyAsync(dekProperties.Id, CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized, CancellationToken.None);
            Assert.IsNotNull(k.RawKey);
        }

        [TestMethod]
        [Obsolete("Obsoleted algorithm")]
        public async Task FetchDataEncryptionKeyLegacyDEKAndMdeBasedAlgorithm()
        {
            string dekId = "legacyDEK";
            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, dekId, CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized);
            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestKeyWrapProvider(), new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKey k = await dekProvider.FetchDataEncryptionKeyAsync(dekProperties.Id, CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized, CancellationToken.None);
            Assert.IsNotNull(k.RawKey);
        }

        [TestMethod]
        public async Task EncryptionRewrapDek()
        {
            string dekId = "randomDek";

            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, dekId);
            Assert.AreEqual(
                metadata1,
                dekProperties.EncryptionKeyWrapMetadata);

            ItemResponse<DataEncryptionKeyProperties> dekResponse = await MdeCustomEncryptionTests.dekProvider.DataEncryptionKeyContainer.RewrapDataEncryptionKeyAsync(
                dekId,
                metadata2);

            Assert.AreEqual(HttpStatusCode.OK, dekResponse.StatusCode);
            dekProperties = VerifyDekResponse(
                dekResponse,
                dekId);
            Assert.AreEqual(
                metadata2,
                dekProperties.EncryptionKeyWrapMetadata);

            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKeyProperties readProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);
        }

        [TestMethod]
        public async Task EncryptionRewrapDekEtagMismatch()
        {
            string dekId = "dummyDek";
            EncryptionKeyWrapMetadata newMetadata = new(name: "newMetadata", value: "newMetadataValue");

            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, dekId);
            Assert.AreEqual(
                metadata1,
                dekProperties.EncryptionKeyWrapMetadata);

            // modify dekProperties directly, which would lead to etag change
            DataEncryptionKeyProperties updatedDekProperties = new(
                dekProperties.Id,
                dekProperties.EncryptionAlgorithm,
                dekProperties.WrappedDataEncryptionKey,
                dekProperties.EncryptionKeyWrapMetadata,
                DateTime.UtcNow);
            await keyContainer.ReplaceItemAsync(
                updatedDekProperties,
                dekProperties.Id,
                new PartitionKey(dekProperties.Id));

            // rewrap should succeed, despite difference in cached value
            ItemResponse<DataEncryptionKeyProperties> dekResponse = await MdeCustomEncryptionTests.dekProvider.DataEncryptionKeyContainer.RewrapDataEncryptionKeyAsync(
                dekId,
                newMetadata);

            Assert.AreEqual(HttpStatusCode.OK, dekResponse.StatusCode);
            dekProperties = VerifyDekResponse(
                dekResponse,
                dekId);
            Assert.AreEqual(
                newMetadata,
                dekProperties.EncryptionKeyWrapMetadata);

            Assert.AreEqual(2, testKeyStoreProvider.WrapKeyCallsCount[newMetadata.Value]);

            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKeyProperties readProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);
        }

        [TestMethod]
        public async Task EncryptionDekReadFeed()
        {
            Container newKeyContainer = await database.CreateContainerAsync(Guid.NewGuid().ToString(), "/id", 400);
            try
            {
                CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
                await dekProvider.InitializeAsync(database, newKeyContainer.Id);

                string contosoV1 = "Contoso_v001";
                string contosoV2 = "Contoso_v002";
                string fabrikamV1 = "Fabrikam_v001";
                string fabrikamV2 = "Fabrikam_v002";

                await CreateDekAsync(dekProvider, contosoV1);
                await CreateDekAsync(dekProvider, contosoV2);
                await CreateDekAsync(dekProvider, fabrikamV1);
                await CreateDekAsync(dekProvider, fabrikamV2);

                // Test getting all keys
                await IterateDekFeedAsync(
                    dekProvider,
                    new List<string> { contosoV1, contosoV2, fabrikamV1, fabrikamV2 },
                    isExpectedDeksCompleteSetForRequest: true,
                    isResultOrderExpected: false,
                    "SELECT * from c");

                // Test getting specific subset of keys
                await IterateDekFeedAsync(
                    dekProvider,
                    new List<string> { contosoV2 },
                    isExpectedDeksCompleteSetForRequest: false,
                    isResultOrderExpected: true,
                    "SELECT TOP 1 * from c where c.id >= 'Contoso_v000' and c.id <= 'Contoso_v999' ORDER BY c.id DESC");

                // Ensure only required results are returned
                await IterateDekFeedAsync(
                    dekProvider,
                    new List<string> { contosoV1, contosoV2 },
                    isExpectedDeksCompleteSetForRequest: true,
                    isResultOrderExpected: true,
                    "SELECT * from c where c.id >= 'Contoso_v000' and c.id <= 'Contoso_v999' ORDER BY c.id ASC");

                // Test pagination
                await IterateDekFeedAsync(
                    dekProvider,
                    new List<string> { contosoV1, contosoV2, fabrikamV1, fabrikamV2 },
                    isExpectedDeksCompleteSetForRequest: true,
                    isResultOrderExpected: false,
                    "SELECT * from c",
                    itemCountInPage: 3);
            }
            finally
            {
                await newKeyContainer.DeleteContainerStreamAsync();
            }
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public async Task BackCompat_RoundTrip_WithAndWithoutJsonProcessorOverride()
        {
            // Arrange: simple POCO with one encrypted path
            TestItem testItem = new TestItem
            {
                Id = Guid.NewGuid().ToString(),
                PK = Guid.NewGuid().ToString(),
                NonSensitive = "hello",
                Sensitive = "secret-value"
            };

            ItemRequestOptions baselineRequestOptions = null; // no override
            ItemRequestOptions overrideRequestOptions = new()
            {
                Properties = new Dictionary<string, object>
                {
                    { "encryption-json-processor", "Stream" }
                }
            };

            Container container = encryptionContainer; // already wrapped with encryptor

            // Act: create with baseline
            ItemResponse<TestItem> baselineCreate = await container.CreateItemAsync(
                testItem,
                new PartitionKey(testItem.PK),
                baselineRequestOptions,
                cancellationToken: CancellationToken.None);
            Assert.AreEqual(HttpStatusCode.Created, baselineCreate.StatusCode);

            // Read back with no override
            ItemResponse<TestItem> baselineRead = await container.ReadItemAsync<TestItem>(
                testItem.Id,
                new PartitionKey(testItem.PK),
                baselineRequestOptions,
                cancellationToken: CancellationToken.None);

            // Read back with stream override (should still decrypt identically)
            ItemResponse<TestItem> overrideRead = await container.ReadItemAsync<TestItem>(
                testItem.Id,
                new PartitionKey(testItem.PK),
                overrideRequestOptions,
                cancellationToken: CancellationToken.None);

            // Assert decrypted values identical
            Assert.AreEqual(testItem.NonSensitive, baselineRead.Resource.NonSensitive);
            Assert.AreEqual(testItem.Sensitive, baselineRead.Resource.Sensitive);
            Assert.AreEqual(testItem.NonSensitive, overrideRead.Resource.NonSensitive);
            Assert.AreEqual(testItem.Sensitive, overrideRead.Resource.Sensitive);

            // Replace item using stream override and confirm baseline path still works
            testItem.NonSensitive = "hello-updated";
            ItemResponse<TestItem> replaceWithOverride = await container.ReplaceItemAsync(
                testItem,
                testItem.Id,
                new PartitionKey(testItem.PK),
                overrideRequestOptions,
                cancellationToken: CancellationToken.None);
            Assert.AreEqual(HttpStatusCode.OK, replaceWithOverride.StatusCode);

            ItemResponse<TestItem> finalReadBaseline = await container.ReadItemAsync<TestItem>(
                testItem.Id,
                new PartitionKey(testItem.PK),
                baselineRequestOptions,
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(testItem.NonSensitive, finalReadBaseline.Resource.NonSensitive);
            Assert.AreEqual(testItem.Sensitive, finalReadBaseline.Resource.Sensitive);
        }

        [DataTestMethod]
        [DataRow((int)JsonProcessor.Newtonsoft)]
        [DataRow((int)JsonProcessor.Stream)]
        public async Task GradualMigration_PlaintextItem_ReadsUnchangedThenMigratesToMdeV3(int jsonProcessorValue)
        {
            JsonProcessor jsonProcessor = (JsonProcessor)jsonProcessorValue;
            TestItem expected = new ()
            {
                Id = Guid.NewGuid().ToString(),
                PK = Guid.NewGuid().ToString(),
                NonSensitive = "gradual-migration-plain",
                Sensitive = "gradual-migration-secret",
            };
            PartitionKey partitionKey = new (expected.PK);
            ItemRequestOptions readOptions = jsonProcessor == JsonProcessor.Newtonsoft
                ? null
                : new ItemRequestOptions
                {
                    Properties = new Dictionary<string, object>
                    {
                        { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, jsonProcessor },
                    },
                };

            ItemResponse<TestItem> plaintextCreate = await itemContainer.CreateItemAsync(
                expected,
                partitionKey);
            Assert.AreEqual(HttpStatusCode.Created, plaintextCreate.StatusCode);

            using (ResponseMessage rawPlaintextResponse = await itemContainer.ReadItemStreamAsync(
                expected.Id,
                partitionKey))
            {
                Assert.IsTrue(rawPlaintextResponse.IsSuccessStatusCode);
                JObject rawPlaintext = EncryptionProcessor.BaseSerializer.FromStream<JObject>(
                    rawPlaintextResponse.Content);
                Assert.IsNull(rawPlaintext[Constants.EncryptedInfo]);
                Assert.AreEqual(expected.Sensitive, rawPlaintext[nameof(TestItem.Sensitive)].Value<string>());
            }

            ItemResponse<TestItem> plaintextRead = await encryptionContainer.ReadItemAsync<TestItem>(
                expected.Id,
                partitionKey,
                readOptions);
            AssertTestItem(expected, plaintextRead.Resource);

            EncryptionItemRequestOptions encryptionOptions = CreateEncryptionItemRequestOptions(
                dekProperties.Id,
                CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                jsonProcessor);
            ItemResponse<TestItem> encryptedReplace = await encryptionContainer.ReplaceItemAsync(
                plaintextRead.Resource,
                expected.Id,
                partitionKey,
                encryptionOptions);
            Assert.AreEqual(HttpStatusCode.OK, encryptedReplace.StatusCode);
            AssertTestItem(expected, encryptedReplace.Resource);

            using (ResponseMessage rawEncryptedResponse = await itemContainer.ReadItemStreamAsync(
                expected.Id,
                partitionKey))
            {
                Assert.IsTrue(rawEncryptedResponse.IsSuccessStatusCode);
                JObject rawEncrypted = EncryptionProcessor.BaseSerializer.FromStream<JObject>(
                    rawEncryptedResponse.Content);
                JToken encryptedSensitive = rawEncrypted[nameof(TestItem.Sensitive)];
                Assert.IsNotNull(encryptedSensitive);
                Assert.AreEqual(JTokenType.String, encryptedSensitive.Type);
                Assert.AreNotEqual(expected.Sensitive, encryptedSensitive.Value<string>());
                Assert.IsTrue(Convert.FromBase64String(encryptedSensitive.Value<string>()).Length > 0);
                Assert.AreEqual(expected.NonSensitive, rawEncrypted[nameof(TestItem.NonSensitive)].Value<string>());

                JObject encryptionMetadata = rawEncrypted[Constants.EncryptedInfo] as JObject;
                Assert.IsNotNull(encryptionMetadata);
                Assert.AreEqual(
                    EncryptionFormatVersion.Mde,
                    encryptionMetadata[Constants.EncryptionFormatVersion].Value<int>());
                Assert.AreEqual(
                    CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    encryptionMetadata[Constants.EncryptionAlgorithm].Value<string>());
                Assert.AreEqual(
                    dekProperties.Id,
                    encryptionMetadata[Constants.EncryptionDekId].Value<string>());
                CollectionAssert.AreEquivalent(
                    new[] { "/Sensitive" },
                    encryptionMetadata[Constants.EncryptedPaths].Values<string>().ToArray());
            }

            ItemResponse<TestItem> encryptedRead = await encryptionContainer.ReadItemAsync<TestItem>(
                expected.Id,
                partitionKey,
                readOptions);
            AssertTestItem(expected, encryptedRead.Resource);
        }

        [TestMethod]
        public async Task StreamProcessor_EndToEnd_RoundTrip()
        {
            TestItem testItem = new TestItem
            {
                Id = Guid.NewGuid().ToString(),
                PK = Guid.NewGuid().ToString(),
                NonSensitive = "plain",
                Sensitive = "stream-secret"
            };

            EncryptionItemRequestOptions options = new()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = dekProperties.Id,
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = new List<string> { "/Sensitive" },
                },
                Properties = new Dictionary<string, object>
                {
                    { "encryption-json-processor", "Stream" }
                }
            };

            ItemResponse<TestItem> create = await encryptionContainer.CreateItemAsync(testItem, new PartitionKey(testItem.PK), options);
            Assert.AreEqual(HttpStatusCode.Created, create.StatusCode);

            // Read back with stream override explicit (should decrypt)
            ItemResponse<TestItem> read = await encryptionContainer.ReadItemAsync<TestItem>(testItem.Id, new PartitionKey(testItem.PK), new ItemRequestOptions
            {
                Properties = new Dictionary<string, object> { { "encryption-json-processor", "Stream" } }
            });
            Assert.AreEqual(testItem.Sensitive, read.Resource.Sensitive);
        }

        [TestMethod]
        public async Task StreamProcessor_ScopesReflectStreamOptIn()
        {
            List<string> scopes = await CaptureEncryptionScopesAsync(async () =>
            {
                TestItem testItem = new TestItem
                {
                    Id = Guid.NewGuid().ToString(),
                    PK = Guid.NewGuid().ToString(),
                    NonSensitive = "diag-plain",
                    Sensitive = "diag-secret"
                };

                EncryptionItemRequestOptions createOptions = CreateEncryptionItemRequestOptions(
                    dekProperties.Id,
                    CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    JsonProcessor.Stream);

                bool created = false;
                try
                {
                    ItemResponse<TestItem> createResponse = await encryptionContainer.CreateItemAsync(
                        testItem,
                        new PartitionKey(testItem.PK),
                        createOptions);
                    Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
                    created = true;

                    ItemResponse<TestItem> readResponse = await encryptionContainer.ReadItemAsync<TestItem>(
                        testItem.Id,
                        new PartitionKey(testItem.PK),
                        new ItemRequestOptions
                        {
                            Properties = new Dictionary<string, object>
                            {
                                { "encryption-json-processor", "Stream" }
                            }
                        });

                    Assert.AreEqual(testItem.Sensitive, readResponse.Resource.Sensitive);
                }
                finally
                {
                    if (created)
                    {
                        await encryptionContainer.DeleteItemAsync<TestItem>(
                            testItem.Id,
                            new PartitionKey(testItem.PK));
                    }
                }
            });

            (int streamEncrypt, int streamDecrypt, int newtonsoftEncrypt, int newtonsoftDecrypt) = CountJsonProcessorScopes(scopes);

            Assert.IsTrue(
                streamEncrypt >= 1,
                $"Expected to capture stream encrypt scope. Scopes: {string.Join(", ", scopes)}");
            Assert.IsTrue(
                streamDecrypt >= 1,
                $"Expected to capture stream decrypt scope. Scopes: {string.Join(", ", scopes)}");
            Assert.AreEqual(
                0,
                newtonsoftEncrypt,
                $"Did not expect newtonsoft encrypt scope when opting into stream. Scopes: {string.Join(", ", scopes)}");
            Assert.AreEqual(
                0,
                newtonsoftDecrypt,
                $"Did not expect newtonsoft decrypt scope when opting into stream. Scopes: {string.Join(", ", scopes)}");
        }

        [TestMethod]
        public async Task StreamProcessor_DefaultsToNewtonsoftWhenNoOptIn()
        {
            List<string> scopes = await CaptureEncryptionScopesAsync(async () =>
            {
                TestItem testItem = new TestItem
                {
                    Id = Guid.NewGuid().ToString(),
                    PK = Guid.NewGuid().ToString(),
                    NonSensitive = "default-plain",
                    Sensitive = "default-secret"
                };

                EncryptionItemRequestOptions createOptions = new()
                {
                    EncryptionOptions = new EncryptionOptions
                    {
                        DataEncryptionKeyId = dekProperties.Id,
                        EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                        PathsToEncrypt = new List<string> { "/Sensitive" }
                    }
                };

                bool created = false;
                try
                {
                    ItemResponse<TestItem> createResponse = await encryptionContainer.CreateItemAsync(
                        testItem,
                        new PartitionKey(testItem.PK),
                        createOptions);
                    Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
                    created = true;

                    ItemResponse<TestItem> readResponse = await encryptionContainer.ReadItemAsync<TestItem>(
                        testItem.Id,
                        new PartitionKey(testItem.PK));

                    Assert.AreEqual(testItem.Sensitive, readResponse.Resource.Sensitive);
                }
                finally
                {
                    if (created)
                    {
                        await encryptionContainer.DeleteItemAsync<TestItem>(
                            testItem.Id,
                            new PartitionKey(testItem.PK));
                    }
                }
            });

            (int streamEncrypt, int streamDecrypt, int newtonsoftEncrypt, int newtonsoftDecrypt) = CountJsonProcessorScopes(scopes);

            Assert.AreEqual(
                0,
                streamEncrypt,
                $"Did not expect stream encrypt scope without opting in. Scopes: {string.Join(", ", scopes)}");
            Assert.AreEqual(
                0,
                streamDecrypt,
                $"Did not expect stream decrypt scope without opting in. Scopes: {string.Join(", ", scopes)}");
            Assert.IsTrue(
                newtonsoftEncrypt >= 1,
                $"Expected to capture newtonsoft encrypt scope. Scopes: {string.Join(", ", scopes)}");
            Assert.IsTrue(
                newtonsoftDecrypt >= 1,
                $"Expected to capture newtonsoft decrypt scope. Scopes: {string.Join(", ", scopes)}");
        }

        private static async Task<List<string>> CaptureEncryptionScopesAsync(Func<Task> action)
        {
            List<string> scopes = new List<string>();
            using ActivityListener listener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, "Microsoft.Azure.Cosmos.Encryption.Custom", StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (!string.IsNullOrEmpty(activity?.OperationName))
                    {
                        lock (scopes)
                        {
                            scopes.Add(activity.OperationName);
                        }
                    }
                }
            };

            ActivitySource.AddActivityListener(listener);
            try
            {
                await action();
            }
            finally
            {
                listener.Dispose();
            }

            lock (scopes)
            {
                return scopes.ToList();
            }
        }

        private static (int StreamEncrypt, int StreamDecrypt, int NewtonsoftEncrypt, int NewtonsoftDecrypt) CountJsonProcessorScopes(IEnumerable<string> scopes)
        {
            string encryptStreamScope = CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Stream;
            string decryptStreamScope = CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Stream;
            string encryptNewtonsoftScope = CosmosDiagnosticsContext.ScopeEncryptModeSelectionPrefix + JsonProcessor.Newtonsoft;
            string decryptNewtonsoftScope = CosmosDiagnosticsContext.ScopeDecryptModeSelectionPrefix + JsonProcessor.Newtonsoft;

            int streamEncrypt = scopes.Count(scope => string.Equals(scope, encryptStreamScope, StringComparison.Ordinal));
            int streamDecrypt = scopes.Count(scope => string.Equals(scope, decryptStreamScope, StringComparison.Ordinal));
            int newtonsoftEncrypt = scopes.Count(scope => string.Equals(scope, encryptNewtonsoftScope, StringComparison.Ordinal));
            int newtonsoftDecrypt = scopes.Count(scope => string.Equals(scope, decryptNewtonsoftScope, StringComparison.Ordinal));

            return (streamEncrypt, streamDecrypt, newtonsoftEncrypt, newtonsoftDecrypt);
        }

        [TestMethod]
        public async Task ProvidedOutputDecrypt_StreamProcessor_SuccessAndRewinds()
        {
            TestItem testItem = new TestItem
            {
                Id = Guid.NewGuid().ToString(),
                PK = Guid.NewGuid().ToString(),
                NonSensitive = "po-plain",
                Sensitive = "po-secret"
            };

            EncryptionItemRequestOptions options = CreateEncryptionItemRequestOptions(
                dekProperties.Id,
                CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                JsonProcessor.Stream);

            _ = await encryptionContainer.CreateItemAsync(testItem, new PartitionKey(testItem.PK), options);

            // IMPORTANT: use the base container to get the raw encrypted payload (_ei present). The encryption container would auto-decrypt.
            using ResponseMessage readStream = await itemContainer.ReadItemStreamAsync(testItem.Id, new PartitionKey(testItem.PK));
            Assert.IsTrue(readStream.IsSuccessStatusCode);

            readStream.Content.Position = 0;
            MemoryStream output = new();
            DecryptionContext ctx = await EncryptionProcessor.DecryptAsync(
                readStream.Content,
                output,
                encryptor,
                new CosmosDiagnosticsContext(),
                new ItemRequestOptions { Properties = new Dictionary<string, object> { { "encryption-json-processor", "Stream" } } },
                CancellationToken.None);
            Assert.IsNotNull(ctx);
            Assert.AreEqual(0, output.Position); // rewound for caller consumption
        }

        [TestMethod]
        public async Task ProvidedOutputDecrypt_StreamOverrideWithLegacyAlgorithm_FallsBackToNewtonsoft()
        {
            TestItem testItem = new TestItem
            {
                Id = Guid.NewGuid().ToString(),
                PK = Guid.NewGuid().ToString(),
                NonSensitive = "legacy-plain",
                Sensitive = "legacy-secret"
            };

            EncryptionItemRequestOptions options = CreateEncryptionItemRequestOptions(
                dekProperties.Id,
#pragma warning disable CS0618
                CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
#pragma warning restore CS0618
                JsonProcessor.Newtonsoft);

            _ = await encryptionContainer.CreateItemAsync(testItem, new PartitionKey(testItem.PK), options);

            // Get raw encrypted (legacy algorithm) payload without automatic decrypt.
            using ResponseMessage readStream = await itemContainer.ReadItemStreamAsync(testItem.Id, new PartitionKey(testItem.PK));
            Assert.IsTrue(readStream.IsSuccessStatusCode);
            readStream.Content.Position = 0;
            MemoryStream output = new();
            DecryptionContext context = await EncryptionProcessor.DecryptAsync(
                readStream.Content,
                output,
                encryptor,
                new CosmosDiagnosticsContext(),
                new ItemRequestOptions { Properties = new Dictionary<string, object> { { "encryption-json-processor", "Stream" } } },
                CancellationToken.None);

            Assert.IsNotNull(context);
            Assert.AreEqual(0, output.Position);
            JObject decryptedDocument;
            using (StreamReader reader = new(output))
            using (JsonTextReader jsonReader = new(reader))
            {
                decryptedDocument = JObject.Load(jsonReader);
            }

            Assert.AreEqual(testItem.NonSensitive, decryptedDocument[nameof(TestItem.NonSensitive)].Value<string>());
            Assert.AreEqual(testItem.Sensitive, decryptedDocument[nameof(TestItem.Sensitive)].Value<string>());
            Assert.IsNull(decryptedDocument["_ei"]);
        }

        private class TestItem
        {
            [JsonProperty("id")] public string Id { get; set; }
            public string PK { get; set; }
            public string NonSensitive { get; set; }
            public string Sensitive { get; set; }
        }

        private static void AssertTestItem(TestItem expected, TestItem actual)
        {
            Assert.IsNotNull(actual);
            Assert.AreEqual(expected.Id, actual.Id);
            Assert.AreEqual(expected.PK, actual.PK);
            Assert.AreEqual(expected.NonSensitive, actual.NonSensitive);
            Assert.AreEqual(expected.Sensitive, actual.Sensitive);
        }
#endif

        internal static async Task PointMigration_HistoricalPreview07LegacyCiphertext_RewritesAsCurrentMde(
            int readerProcessorValue,
            int writerProcessorValue)
        {
            JsonProcessor readerProcessor = (JsonProcessor)readerProcessorValue;
            JsonProcessor writerProcessor = (JsonProcessor)writerProcessorValue;
            JObject fixture = LoadLegacyPreview07Fixture();
            JObject expected = (JObject)fixture["plaintext"].DeepClone();
            JObject rawLegacy = (JObject)fixture["legacyItem"].DeepClone();
            string itemId = rawLegacy["id"].Value<string>();
            JArray encryptedPaths = (JArray)fixture["encryptedPaths"].DeepClone();
            Container migrationContainer = await CreateLegacyPreview07MigrationContainerAsync(fixture);
            PartitionKey partitionKey = new (expected["PK"].Value<string>());

            await AssertPointEncryptionRejectsExistingMetadataAsync(
                rawLegacy,
                writerProcessor,
                encryptedPaths);
            await migrationItemContainer.UpsertItemAsync(rawLegacy, partitionKey);

            ItemResponse<JObject> legacyRead = await migrationContainer.ReadItemAsync<JObject>(
                itemId,
                partitionKey,
                CreateMigrationReadOptions(readerProcessor));
            AssertExactUserDocument(expected, legacyRead.Resource);

            JObject rewrite = CloneWithoutServiceProperties(legacyRead.Resource);
            ItemResponse<JObject> migrated = await migrationContainer.UpsertItemAsync(
                rewrite,
                partitionKey,
                CreateMigrationEncryptionOptions(writerProcessor, encryptedPaths));
            Assert.AreEqual(HttpStatusCode.OK, migrated.StatusCode);
            AssertExactUserDocument(expected, migrated.Resource);

            JObject rawMde = await ReadRawItemAsync(itemId, partitionKey);
            AssertRawCurrentMde(rawMde, expected, encryptedPaths);
            await AssertRereadsWithBothProcessorsAsync(migrationContainer, itemId, partitionKey, expected);
        }

        internal static async Task PointMigration_PlaintextMetadataVariants_ReadUnchangedThenRewriteAsCurrentMde(
            string plaintextState,
            int readerProcessorValue,
            int writerProcessorValue)
        {
            JsonProcessor readerProcessor = (JsonProcessor)readerProcessorValue;
            JsonProcessor writerProcessor = (JsonProcessor)writerProcessorValue;
            JObject fixture = LoadLegacyPreview07Fixture();
            JArray encryptedPaths = (JArray)fixture["encryptedPaths"].DeepClone();
            string itemId = CreateMigrationItemId(plaintextState, readerProcessor, writerProcessor);
            JObject plaintext = (JObject)fixture["plaintext"].DeepClone();
            plaintext["id"] = itemId;
            JObject storedPlaintext = CreatePlaintextMigrationState(
                plaintext,
                plaintextState);
            PartitionKey partitionKey = new (storedPlaintext["PK"].Value<string>());

            await migrationItemContainer.UpsertItemAsync(storedPlaintext, partitionKey);
            JObject expectedInitialRead = CloneWithoutServiceProperties(
                await ReadRawItemAsync(itemId, partitionKey));
            JObject expectedAfterMigration = (JObject)expectedInitialRead.DeepClone();
            expectedAfterMigration.Remove(Constants.EncryptedInfo);

            ItemResponse<JObject> plaintextRead = await migrationEncryptionContainer.ReadItemAsync<JObject>(
                itemId,
                partitionKey,
                CreateMigrationReadOptions(readerProcessor));
            AssertExactUserDocument(expectedInitialRead, plaintextRead.Resource);

            JObject rewrite = CloneWithoutServiceProperties(plaintextRead.Resource);
            ItemResponse<JObject> migrated = await migrationEncryptionContainer.UpsertItemAsync(
                rewrite,
                partitionKey,
                CreateMigrationEncryptionOptions(writerProcessor, encryptedPaths));
            Assert.AreEqual(HttpStatusCode.OK, migrated.StatusCode);
            AssertExactUserDocument(expectedAfterMigration, migrated.Resource);

            JObject rawMde = await ReadRawItemAsync(itemId, partitionKey);
            AssertRawCurrentMde(rawMde, expectedAfterMigration, encryptedPaths);
            await AssertRereadsWithBothProcessorsAsync(
                migrationEncryptionContainer,
                itemId,
                partitionKey,
                expectedAfterMigration);
        }

        internal static async Task PointMigration_NullEncryptionMetadata_ReadsUnchangedThenTypedWriteRewritesAsCurrentMde(
            string operation,
            int readerProcessorValue,
            int writerProcessorValue)
        {
            JsonProcessor readerProcessor = (JsonProcessor)readerProcessorValue;
            JsonProcessor writerProcessor = (JsonProcessor)writerProcessorValue;
            JObject fixture = LoadLegacyPreview07Fixture();
            JArray encryptedPaths = (JArray)fixture["encryptedPaths"].DeepClone();
            string itemId = CreateMigrationItemId(
                $"null-ei-{operation}",
                readerProcessor,
                writerProcessor);
            JObject plaintext = (JObject)fixture["plaintext"].DeepClone();
            plaintext["id"] = itemId;
            JObject storedPlaintext = CreatePlaintextMigrationState(plaintext, "null-ei");
            PartitionKey partitionKey = new (storedPlaintext["PK"].Value<string>());

            await migrationItemContainer.UpsertItemAsync(storedPlaintext, partitionKey);
            JObject expectedInitialRead = CloneWithoutServiceProperties(
                await ReadRawItemAsync(itemId, partitionKey));
            ItemResponse<JObject> plaintextRead = await migrationEncryptionContainer.ReadItemAsync<JObject>(
                itemId,
                partitionKey,
                CreateMigrationReadOptions(readerProcessor));
            AssertExactUserDocument(expectedInitialRead, plaintextRead.Resource);
            Assert.AreEqual(
                JTokenType.Null,
                plaintextRead.Resource[Constants.EncryptedInfo].Type);

            JObject expectedAfterMigration = (JObject)expectedInitialRead.DeepClone();
            expectedAfterMigration.Remove(Constants.EncryptedInfo);
            JObject rewrite = CloneWithoutServiceProperties(plaintextRead.Resource);
            ItemResponse<JObject> migrated = await ExecuteTypedMigrationWriteAsync(
                operation,
                rewrite,
                itemId,
                partitionKey,
                CreateMigrationEncryptionOptions(writerProcessor, encryptedPaths));
            Assert.AreEqual(
                operation == "Create" ? HttpStatusCode.Created : HttpStatusCode.OK,
                migrated.StatusCode);
            AssertExactUserDocument(expectedAfterMigration, migrated.Resource);

            JObject rawMde = await ReadRawItemAsync(itemId, partitionKey);
            AssertRawCurrentMde(rawMde, expectedAfterMigration, encryptedPaths);
            await AssertRereadsWithBothProcessorsAsync(
                migrationEncryptionContainer,
                itemId,
                partitionKey,
                expectedAfterMigration);
        }

        internal static async Task PointMigration_PresentUnknownAlgorithm_FailsClosedWithoutMigration(
            int readerProcessorValue)
        {
            JsonProcessor readerProcessor = (JsonProcessor)readerProcessorValue;
            JObject fixture = LoadLegacyPreview07Fixture();
            JObject stored = (JObject)fixture["plaintext"].DeepClone();
            string itemId = CreateMigrationItemId("unknown", readerProcessor, readerProcessor);
            stored["id"] = itemId;
            stored[Constants.EncryptedInfo] = new JObject
            {
                [Constants.EncryptionFormatVersion] = EncryptionFormatVersion.Mde,
                [Constants.EncryptionAlgorithm] = "future-point-migration-algorithm",
                [Constants.EncryptionDekId] = migrationDekProperties.Id,
                [Constants.EncryptedPaths] = new JArray(),
            };
            PartitionKey partitionKey = new (stored["PK"].Value<string>());

            await migrationItemContainer.UpsertItemAsync(stored, partitionKey);
            JObject rawBefore = CloneWithoutServiceProperties(
                await ReadRawItemAsync(itemId, partitionKey));

            NotSupportedException exception = await Assert.ThrowsExceptionAsync<NotSupportedException>(
                async () => await migrationEncryptionContainer.ReadItemAsync<JObject>(
                    itemId,
                    partitionKey,
                    CreateMigrationReadOptions(readerProcessor)));

            StringAssert.Contains(exception.Message, "future-point-migration-algorithm");
            CountingRequestHandler requestHandler = new ();
            using CosmosClient trackedClient = TestCommon.CreateCosmosClient(
                builder => builder
                    .WithConnectionModeGateway()
                    .AddCustomHandlers(requestHandler));
            Container trackedContainer = trackedClient
                .GetDatabase(migrationDatabase.Id)
                .GetContainer(migrationItemContainer.Id)
                .WithEncryptor(migrationEncryptor);
            EncryptionItemRequestOptions requestOptions = CreateMigrationEncryptionOptions(
                readerProcessor,
                (JArray)fixture["encryptedPaths"].DeepClone());
            requestHandler.Reset();

            InvalidOperationException writeException = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                async () => await trackedContainer.UpsertItemAsync(
                    stored,
                    partitionKey,
                    requestOptions));
            Assert.AreEqual(EncryptionMetadataClassifier.InvalidMetadataMessage, writeException.Message);

            Assert.AreEqual(0, requestHandler.RequestCount);
            JObject rawAfter = CloneWithoutServiceProperties(
                await ReadRawItemAsync(itemId, partitionKey));
            AssertExactToken(rawBefore, rawAfter, "unknown-algorithm raw storage");
            AssertExactToken(
                new JValue("future-point-migration-algorithm"),
                rawAfter[Constants.EncryptedInfo][Constants.EncryptionAlgorithm],
                Constants.EncryptionAlgorithm);
            AssertExactToken(stored["Sensitive"], rawAfter["Sensitive"], "Sensitive");
        }

#if NET8_0_OR_GREATER
        internal static async Task PointWrite_LegacyAlgorithmWithStreamProcessor_RejectsBeforeNetworkDispatch()
        {
            CountingRequestHandler requestHandler = new ();
            using CosmosClient trackedClient = TestCommon.CreateCosmosClient(
                builder => builder
                    .WithConnectionModeGateway()
                    .AddCustomHandlers(requestHandler));
            Container trackedContainer = trackedClient
                .GetDatabase(migrationDatabase.Id)
                .GetContainer(migrationItemContainer.Id)
                .WithEncryptor(migrationEncryptor);
            JObject fixture = LoadLegacyPreview07Fixture();
            JObject plaintext = (JObject)fixture["plaintext"].DeepClone();
            plaintext["id"] = CreateMigrationItemId(
                "legacy-write",
                JsonProcessor.Stream,
                JsonProcessor.Stream);
            PartitionKey partitionKey = new (plaintext["PK"].Value<string>());
            using Stream input = EncryptionProcessor.BaseSerializer.ToStream(plaintext);
            EncryptionItemRequestOptions requestOptions = CreateMigrationEncryptionOptions(
                JsonProcessor.Stream,
                (JArray)fixture["encryptedPaths"].DeepClone());
#pragma warning disable CS0618
            requestOptions.EncryptionOptions.EncryptionAlgorithm =
                CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized;
#pragma warning restore CS0618
            requestHandler.Reset();

            await Assert.ThrowsExceptionAsync<NotSupportedException>(
                async () => await trackedContainer.UpsertItemStreamAsync(
                    input,
                    partitionKey,
                    requestOptions));

            Assert.AreEqual(0, requestHandler.RequestCount);
            Assert.AreEqual(0, input.Position);
        }
#endif

        public static IEnumerable<object[]> MigrationProcessorPairs
        {
            get
            {
                foreach (object[] reader in MigrationProcessors)
                {
                    foreach (object[] writer in MigrationProcessors)
                    {
                        yield return new[] { reader[0], writer[0] };
                    }
                }
            }
        }

        public static IEnumerable<object[]> PlaintextMigrationRows
        {
            get
            {
                foreach (string state in new[] { "no-ei", "missing-ea", "null-ea" })
                {
                    foreach (object[] processors in MigrationProcessorPairs)
                    {
                        yield return new[] { state, processors[0], processors[1] };
                    }
                }
            }
        }

        public static IEnumerable<object[]> NullEncryptionMetadataMigrationRows
        {
            get
            {
                foreach (string operation in new[] { "Create", "Replace", "Upsert" })
                {
                    foreach (object[] processors in MigrationProcessorPairs)
                    {
                        yield return new[] { operation, processors[0], processors[1] };
                    }
                }
            }
        }

        public static IEnumerable<object[]> MigrationProcessors
        {
            get
            {
                yield return new object[] { (int)JsonProcessor.Newtonsoft };
#if NET8_0_OR_GREATER
                yield return new object[] { (int)JsonProcessor.Stream };
#endif
            }
        }

        private static async Task<Container> CreateLegacyPreview07MigrationContainerAsync(JObject fixture)
        {
            JObject dataEncryptionKey = (JObject)fixture["dataEncryptionKey"].DeepClone();
            string fixtureDekId = dataEncryptionKey["id"].Value<string>();
            await migrationKeyContainer.UpsertItemAsync(
                dataEncryptionKey,
                new PartitionKey(fixtureDekId));
#pragma warning disable CS0618
            CosmosDataEncryptionKeyProvider fixtureProvider = new (
                new LegacyPreview07KeyWrapProvider(),
                migrationKeyStoreProvider);
#pragma warning restore CS0618
            await fixtureProvider.InitializeAsync(migrationDatabase, migrationKeyContainer.Id);
            return migrationItemContainer.WithEncryptor(new TestEncryptor(fixtureProvider));
        }

        private static JObject CreatePlaintextMigrationState(
            JObject plaintext,
            string state)
        {
            JObject result = (JObject)plaintext.DeepClone();
            if (state == "no-ei")
            {
                return result;
            }

            if (state == "null-ei")
            {
                result[Constants.EncryptedInfo] = JValue.CreateNull();
                return result;
            }

            JObject encryptionInfo = new ()
            {
                [Constants.EncryptionFormatVersion] = EncryptionFormatVersion.Mde,
                [Constants.EncryptionDekId] = migrationDekProperties.Id,
                [Constants.EncryptedPaths] = new JArray(),
            };
            if (state == "null-ea")
            {
                encryptionInfo[Constants.EncryptionAlgorithm] = JValue.CreateNull();
            }
            else if (state != "missing-ea")
            {
                throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown plaintext migration state.");
            }

            result[Constants.EncryptedInfo] = encryptionInfo;
            return result;
        }

        private static EncryptionItemRequestOptions CreateMigrationEncryptionOptions(
            JsonProcessor processor,
            JArray encryptedPaths)
        {
            EncryptionItemRequestOptions requestOptions = new ()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = migrationDekProperties.Id,
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = encryptedPaths.Values<string>().ToList(),
                },
            };
            if (processor != JsonProcessor.Newtonsoft)
            {
                requestOptions.Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, processor.ToString() },
                };
            }

            return requestOptions;
        }

        private static ItemRequestOptions CreateMigrationReadOptions(JsonProcessor processor)
        {
            if (processor == JsonProcessor.Newtonsoft)
            {
                return null;
            }

            return new ItemRequestOptions
            {
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, processor.ToString() },
                },
            };
        }

        private static async Task<JObject> ReadRawItemAsync(
            string itemId,
            PartitionKey partitionKey)
        {
            using ResponseMessage response = await migrationItemContainer.ReadItemStreamAsync(
                itemId,
                partitionKey);
            Assert.IsTrue(response.IsSuccessStatusCode, response.ErrorMessage);
            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(response.Content);
        }

        private static async Task<ItemResponse<JObject>> ExecuteTypedMigrationWriteAsync(
            string operation,
            JObject document,
            string itemId,
            PartitionKey partitionKey,
            EncryptionItemRequestOptions requestOptions)
        {
            switch (operation)
            {
                case "Create":
                    await migrationItemContainer.DeleteItemAsync<JObject>(itemId, partitionKey);
                    return await migrationEncryptionContainer.CreateItemAsync(
                        document,
                        partitionKey,
                        requestOptions);
                case "Replace":
                    return await migrationEncryptionContainer.ReplaceItemAsync(
                        document,
                        itemId,
                        partitionKey,
                        requestOptions);
                case "Upsert":
                    return await migrationEncryptionContainer.UpsertItemAsync(
                        document,
                        partitionKey,
                        requestOptions);
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(operation),
                        operation,
                        "Unknown typed migration operation.");
            }
        }

        private static async Task AssertRereadsWithBothProcessorsAsync(
            Container container,
            string itemId,
            PartitionKey partitionKey,
            JObject expected)
        {
            foreach (object[] processorRow in MigrationProcessors)
            {
                JsonProcessor processor = (JsonProcessor)(int)processorRow[0];
                ItemResponse<JObject> reread = await container.ReadItemAsync<JObject>(
                    itemId,
                    partitionKey,
                    CreateMigrationReadOptions(processor));
                AssertExactUserDocument(expected, reread.Resource);
            }
        }

        private static async Task AssertPointEncryptionRejectsExistingMetadataAsync(
            JObject document,
            JsonProcessor processor,
            JArray encryptedPaths)
        {
            using Stream input = EncryptionProcessor.BaseSerializer.ToStream(document);
            EncryptionItemRequestOptions requestOptions = CreateMigrationEncryptionOptions(
                processor,
                encryptedPaths);

            if (processor == JsonProcessor.Newtonsoft)
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    async () => await EncryptionProcessor.EncryptAsync(
                        input,
                        migrationEncryptor,
                        requestOptions,
                        new CosmosDiagnosticsContext(),
                        CancellationToken.None));
            }
#if NET8_0_OR_GREATER
            else
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                    async () => await EncryptionProcessor.EncryptAsync(
                        input,
                        migrationEncryptor,
                        requestOptions,
                        new CosmosDiagnosticsContext(),
                        CancellationToken.None));
            }
#endif
        }

        private static void AssertRawCurrentMde(
            JObject raw,
            JObject expectedPlaintext,
            JArray encryptedPaths)
        {
            JObject encryptionInfo = raw[Constants.EncryptedInfo] as JObject;
            Assert.IsNotNull(encryptionInfo);
            Assert.AreEqual(5, encryptionInfo.Properties().Count());
            AssertExactToken(
                new JValue(ExpectedMdeFormatVersion),
                encryptionInfo[Constants.EncryptionFormatVersion],
                Constants.EncryptionFormatVersion);
            AssertExactToken(
                new JValue(ExpectedMdeAlgorithm),
                encryptionInfo[Constants.EncryptionAlgorithm],
                Constants.EncryptionAlgorithm);
            AssertExactToken(
                new JValue(migrationDekProperties.Id),
                encryptionInfo[Constants.EncryptionDekId],
                Constants.EncryptionDekId);
            AssertExactToken(
                encryptedPaths,
                encryptionInfo[Constants.EncryptedPaths],
                Constants.EncryptedPaths);
            Assert.AreEqual(JTokenType.Null, encryptionInfo[Constants.EncryptedData].Type);

            foreach (string propertyName in new[] { "id", "PK", "NonSensitive", "PlainEscaped" })
            {
                AssertExactToken(
                    expectedPlaintext[propertyName],
                    raw[propertyName],
                    propertyName);
            }

            foreach (string path in encryptedPaths.Values<string>())
            {
                string propertyName = path.Substring(1);
                JToken ciphertext = raw[propertyName];
                Assert.IsNotNull(ciphertext, propertyName);
                Assert.AreEqual(JTokenType.String, ciphertext.Type, propertyName);
                Assert.IsFalse(
                    JToken.DeepEquals(expectedPlaintext[propertyName], ciphertext),
                    propertyName);
                Assert.IsTrue(
                    Convert.FromBase64String(ciphertext.Value<string>()).Length > 0,
                    propertyName);
            }
        }

        private static void AssertExactUserDocument(
            JObject expected,
            JObject actual)
        {
            AssertExactToken(
                expected,
                CloneWithoutServiceProperties(actual),
                "user document");
        }

        private static void AssertExactToken(
            JToken expected,
            JToken actual,
            string path)
        {
            Assert.IsNotNull(expected, $"Expected token is missing at {path}.");
            Assert.IsNotNull(actual, $"Actual token is missing at {path}.");
            Assert.AreEqual(expected.Type, actual.Type, $"Token type changed at {path}.");
            Assert.IsTrue(
                JToken.DeepEquals(expected, actual),
                $"Token changed at {path}. Expected={expected.ToString(Formatting.None)} Actual={actual.ToString(Formatting.None)}");

            if (expected is JObject expectedObject)
            {
                foreach (JProperty property in expectedObject.Properties())
                {
                    AssertExactToken(
                        property.Value,
                        actual[property.Name],
                        path + "/" + property.Name);
                }
            }
            else if (expected is JArray expectedArray)
            {
                JArray actualArray = (JArray)actual;
                Assert.AreEqual(expectedArray.Count, actualArray.Count, path);
                for (int i = 0; i < expectedArray.Count; i++)
                {
                    AssertExactToken(
                        expectedArray[i],
                        actualArray[i],
                        path + "/" + i);
                }
            }
        }

        private static JObject CloneWithoutServiceProperties(JObject document)
        {
            JObject clone = (JObject)document.DeepClone();
            foreach (string propertyName in new[] { "_rid", "_self", "_etag", "_attachments", "_ts" })
            {
                clone.Remove(propertyName);
            }

            return clone;
        }

        private static JObject LoadLegacyPreview07Fixture()
        {
            string fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures");
            string fixturePath = Path.Combine(
                fixtureDirectory,
                "LegacyPreview07PointOperationFixture.json");
            string provenancePath = Path.Combine(
                fixtureDirectory,
                "LegacyPreview07PointOperationFixture.provenance.json");
            JObject provenance = JObject.Parse(File.ReadAllText(provenancePath));
            Assert.AreEqual(
                "Microsoft.Azure.Cosmos.Encryption.Custom",
                provenance["packageId"].Value<string>());
            Assert.AreEqual(
                "1.0.0-preview07",
                provenance["packageVersion"].Value<string>());
            Assert.AreEqual(
                LegacyPreview07PackageSha256,
                provenance["packageSha256"].Value<string>());
            Assert.AreEqual(
                LegacyPreview07AssemblySha256,
                provenance["netstandard20AssemblySha256"].Value<string>());
            Assert.AreEqual(
                LegacyPreview07FixtureSha256,
                provenance["fixtureSha256"].Value<string>());
            using SHA256 sha256 = SHA256.Create();
            string fixtureHash = Convert.ToHexString(
                sha256.ComputeHash(File.ReadAllBytes(fixturePath)));
            Assert.AreEqual(
                LegacyPreview07FixtureSha256,
                fixtureHash);

            JObject fixture = JObject.Parse(File.ReadAllText(fixturePath));
            JObject dataEncryptionKey = (JObject)fixture["dataEncryptionKey"];
            JObject legacyItem = (JObject)fixture["legacyItem"];
            JObject encryptionInfo = (JObject)legacyItem[Constants.EncryptedInfo];
            JArray encryptedPaths = (JArray)fixture["encryptedPaths"];

            Assert.AreEqual(5, encryptionInfo.Properties().Count());
            AssertExactToken(
                new JValue(LegacyPreview07Algorithm),
                dataEncryptionKey["encryptionAlgorithm"],
                "dataEncryptionKey/encryptionAlgorithm");
            Assert.IsTrue(
                Convert.FromBase64String(dataEncryptionKey["wrappedDataEncryptionKey"].Value<string>()).Length > 0);
            AssertExactToken(
                new JValue(ExpectedLegacyFormatVersion),
                encryptionInfo[Constants.EncryptionFormatVersion],
                Constants.EncryptionFormatVersion);
            AssertExactToken(
                new JValue(LegacyPreview07Algorithm),
                encryptionInfo[Constants.EncryptionAlgorithm],
                Constants.EncryptionAlgorithm);
            AssertExactToken(
                dataEncryptionKey["id"],
                encryptionInfo[Constants.EncryptionDekId],
                Constants.EncryptionDekId);
            AssertExactToken(
                encryptedPaths,
                encryptionInfo[Constants.EncryptedPaths],
                Constants.EncryptedPaths);
            Assert.IsTrue(
                Convert.FromBase64String(encryptionInfo[Constants.EncryptedData].Value<string>()).Length > 0);
            foreach (string path in encryptedPaths.Values<string>())
            {
                Assert.IsNull(legacyItem[path.Substring(1)], path);
            }

            return fixture;
        }

        private static string CreateMigrationItemId(
            string state,
            JsonProcessor reader,
            JsonProcessor writer)
        {
            return $"point-migration-{state}-{reader}-{writer}-{Guid.NewGuid():N}";
        }

#pragma warning disable CS0618
        private sealed class LegacyPreview07KeyWrapProvider : EncryptionKeyWrapProvider
        {
            public override Task<EncryptionKeyUnwrapResult> UnwrapKeyAsync(
                byte[] wrappedKey,
                EncryptionKeyWrapMetadata metadata,
                CancellationToken cancellationToken)
            {
                int shift = GetFixtureKeyShift(metadata?.Value);
                return Task.FromResult(new EncryptionKeyUnwrapResult(
                    wrappedKey.Select(value => unchecked((byte)(value - shift))).ToArray(),
                    TimeSpan.FromMinutes(5)));
            }

            public override Task<EncryptionKeyWrapResult> WrapKeyAsync(
                byte[] key,
                EncryptionKeyWrapMetadata metadata,
                CancellationToken cancellationToken)
            {
                int shift = GetFixtureKeyShift(metadata?.Value);
                return Task.FromResult(new EncryptionKeyWrapResult(
                    key.Select(value => unchecked((byte)(value + shift))).ToArray(),
                    metadata));
            }

            private static int GetFixtureKeyShift(string value)
            {
                return (value?.Sum(character => (int)character) ?? 0) % 31 + 1;
            }
        }
#pragma warning restore CS0618

        private sealed class CountingRequestHandler : RequestHandler
        {
            private int requestCount;

            public int RequestCount => Volatile.Read(ref this.requestCount);

            public void Reset()
            {
                Interlocked.Exchange(ref this.requestCount, 0);
            }

            public override Task<ResponseMessage> SendAsync(
                RequestMessage request,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref this.requestCount);
                return base.SendAsync(request, cancellationToken);
            }
        }

        private static EncryptionItemRequestOptions CreateEncryptionItemRequestOptions(string dekId, string encryptionAlgorithm, JsonProcessor jsonProcessor)
        {
            EncryptionItemRequestOptions options = new ()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = dekId,
                    EncryptionAlgorithm = encryptionAlgorithm,
                    PathsToEncrypt = new List<string> { "/Sensitive" },
                },
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, jsonProcessor.ToString() }
                }
            };

            return options;
        }

        [TestMethod]
        [ExpectedException(typeof(NotSupportedException))]
        public async Task UnsupportedJsonProcessor_ThrowsNotSupportedException()
        {
            // This test validates that unsupported JsonProcessor values (e.g., Stream on net6.0/netstandard2.0)
            // are properly rejected with a clear error message.
            // We cast an int to JsonProcessor to simulate a value that doesn't exist on this platform.
            TestDoc testDoc = TestDoc.Create();

            // Cast 99 to JsonProcessor - this simulates an unsupported/future processor value
            JsonProcessor unsupportedProcessor = (JsonProcessor)99;

            EncryptionItemRequestOptions options = new()
            {
                EncryptionOptions = new EncryptionOptions
                {
                    DataEncryptionKeyId = dekId,
                    EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                    PathsToEncrypt = TestDoc.PathsToEncrypt,
                },
                Properties = new Dictionary<string, object>
                {
                    { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, unsupportedProcessor }
                }
            };

            // This should throw NotSupportedException on all platforms for an unsupported processor value
            await encryptionContainer.CreateItemAsync(testDoc, new PartitionKey(testDoc.PK), options);
        }

        [TestMethod]
        public async Task EncryptionCreateItemWithoutEncryptionOptions()
        {
            TestDoc testDoc = TestDoc.Create();
            ItemResponse<TestDoc> createResponse = await encryptionContainer.CreateItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK));
            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
            VerifyExpectedDocResponse(testDoc, createResponse.Resource);
        }

        [TestMethod]
        public async Task EncryptionCreateItemWithNullEncryptionOptions()
        {
            TestDoc testDoc = TestDoc.Create();
            ItemResponse<TestDoc> createResponse = await encryptionContainer.CreateItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK),
                new EncryptionItemRequestOptions());
            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
            VerifyExpectedDocResponse(testDoc, createResponse.Resource);
        }

        [TestMethod]
        public async Task EncryptionCreateItemWithoutPartitionKey()
        {
            TestDoc testDoc = TestDoc.Create();
            try
            {
                await encryptionContainer.CreateItemAsync(
                    testDoc,
                    requestOptions: GetRequestOptions(dekId, TestDoc.PathsToEncrypt));
                Assert.Fail("CreateItem should've failed because PartitionKey was not provided.");
            }
            catch (NotSupportedException ex)
            {
                Assert.AreEqual("partitionKey cannot be null for operations using EncryptionContainer.", ex.Message);
            }
        }

        [TestMethod]
        public async Task EncryptionFailsWithUnknownDek()
        {
            string unknownDek = "unknownDek";

            try
            {
                await CreateItemAsync(encryptionContainer, unknownDek, TestDoc.PathsToEncrypt);
            }
            catch (ArgumentException ex)
            {
                Assert.AreEqual($"Failed to retrieve Data Encryption Key with id: '{unknownDek}'.", ex.Message);
                Assert.IsTrue(ex.InnerException is CosmosException);
            }
        }

        [TestMethod]
        public async Task ValidateCachingOfProtectedDataEncryptionKey()
        {
            TestEncryptionKeyStoreProvider testEncryptionKeyStoreProvider = new()
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.FromMinutes(30)
            };

            string dekId = "pDekCache";
            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(dualDekProvider, dekId);
            Assert.AreEqual(
                new EncryptionKeyWrapMetadata(name: "metadata1", value: metadata1.Value),
                dekProperties.EncryptionKeyWrapMetadata);

            // Caching for 30 min.
            CosmosDataEncryptionKeyProvider dekProvider = new(testEncryptionKeyStoreProvider);
            await dekProvider.InitializeAsync(database, keyContainer.Id);

            TestEncryptor encryptor = new(dekProvider);
            Container encryptionContainer = itemContainer.WithEncryptor(encryptor);
            for (int i = 0; i < 2; i++)
                await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            testEncryptionKeyStoreProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out int unwrapcount);
            Assert.AreEqual(1, unwrapcount);

            testEncryptionKeyStoreProvider = new TestEncryptionKeyStoreProvider
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.Zero
            };

            // No caching
            dekProvider = new CosmosDataEncryptionKeyProvider(testEncryptionKeyStoreProvider);
            await dekProvider.InitializeAsync(database, keyContainer.Id);

            encryptor = new TestEncryptor(dekProvider);
            encryptionContainer = itemContainer.WithEncryptor(encryptor);
            for (int i = 0; i < 2; i++)
            {
                await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

                // The public TestEncryptor fallback fetches the key for every populated path on both
                // the encrypt request and the decrypt response; zero TTL retains none between fetches.
                testEncryptionKeyStoreProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out unwrapcount);
                Assert.AreEqual((i + 1) * 2 * TestDoc.PathsToEncrypt.Count, unwrapcount);
            }

            // 2 hours default
            testEncryptionKeyStoreProvider = new TestEncryptionKeyStoreProvider();

            dekProvider = new CosmosDataEncryptionKeyProvider(testEncryptionKeyStoreProvider);
            await dekProvider.InitializeAsync(database, keyContainer.Id);

            encryptor = new TestEncryptor(dekProvider);
            encryptionContainer = itemContainer.WithEncryptor(encryptor);
            for (int i = 0; i < 2; i++)
                await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            testEncryptionKeyStoreProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out unwrapcount);
            Assert.AreEqual(1, unwrapcount);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ValidateCachingIsolationAcrossCoexistingProviders(bool usePublicFallback)
        {
            // The public TestEncryptor wrapper uses the per-property fallback, while CosmosEncryptor
            // fetches the key once per encrypt/decrypt direction through its internal accessor.
            string dekId = $"coexistDek-{usePublicFallback}";
            await CreateDekAsync(dualDekProvider, dekId);

            TestEncryptionKeyStoreProvider cachingStoreProvider = new()
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.FromMinutes(30)
            };
            TestEncryptionKeyStoreProvider noRetentionStoreProvider = new()
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.Zero
            };

            CosmosDataEncryptionKeyProvider cachingProvider = new(cachingStoreProvider);
            await cachingProvider.InitializeAsync(database, keyContainer.Id);
            CosmosDataEncryptionKeyProvider noRetentionProvider = new(noRetentionStoreProvider);
            await noRetentionProvider.InitializeAsync(database, keyContainer.Id);

            Encryptor cachingEncryptor = usePublicFallback ? new TestEncryptor(cachingProvider) : new CosmosEncryptor(cachingProvider);
            Encryptor noRetentionEncryptor = usePublicFallback ? new TestEncryptor(noRetentionProvider) : new CosmosEncryptor(noRetentionProvider);
            Container cachingContainer = itemContainer.WithEncryptor(cachingEncryptor);
            Container noRetentionContainer = itemContainer.WithEncryptor(noRetentionEncryptor);

            // Interleave operations so both providers stay active throughout.
            for (int i = 0; i < 2; i++)
            {
                await CreateItemAsync(cachingContainer, dekId, TestDoc.PathsToEncrypt);
                cachingStoreProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out int cachingUnwrapCount);
                Assert.AreEqual(1, cachingUnwrapCount, "Caching provider (30 min TTL) should reuse its own unwrapped key.");

                await CreateItemAsync(noRetentionContainer, dekId, TestDoc.PathsToEncrypt);
                noRetentionStoreProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out int noRetentionUnwrapCount);

                // Each create encrypts all populated paths and decrypts the response; only the built-in
                // accessor fetches the key once per direction rather than once per path.
                int unwrapsPerCreate = usePublicFallback ? 2 * TestDoc.PathsToEncrypt.Count : 2;
                Assert.AreEqual((i + 1) * unwrapsPerCreate, noRetentionUnwrapCount, "Zero-TTL provider should unwrap for every required key fetch.");
                cachingStoreProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out cachingUnwrapCount);
                Assert.AreEqual(1, cachingUnwrapCount, "Interleaved zero-TTL operations must not evict the caching provider's key.");
            }
        }

        [TestMethod]
        public async Task ValidateProtectedDataEncryptionKeyCacheHonorsFiniteTtl()
        {
            // A finite DataEncryptionKeyCacheTimeToLive is applied as a real expiry: the key is reused within the
            // window and re-unwrapped after it elapses, so the configured lifetime is not silently replaced by the
            // MDE default. The window is generous so the warm operation cannot outrun it on a loaded agent.
            TimeSpan cacheTtl = TimeSpan.FromSeconds(30);

            string dekId = "finiteTtlDek";
            await CreateDekAsync(dualDekProvider, dekId);

            TestEncryptionKeyStoreProvider storeProvider = new()
            {
                DataEncryptionKeyCacheTimeToLive = cacheTtl
            };

            CosmosDataEncryptionKeyProvider dekProvider = new(storeProvider);
            await dekProvider.InitializeAsync(database, keyContainer.Id);

            Container container = itemContainer.WithEncryptor(new TestEncryptor(dekProvider));

            // Cold operation populates the cache.
            await CreateItemAsync(container, dekId, TestDoc.PathsToEncrypt);
            storeProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out int afterCold);
            Assert.IsTrue(afterCold >= 1, "The first operation should unwrap the key at least once.");

            // A second operation within the cache window reuses the cached key without unwrapping again.
            await CreateItemAsync(container, dekId, TestDoc.PathsToEncrypt);
            storeProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out int afterWarm);
            Assert.AreEqual(afterCold, afterWarm, "An operation within the cache window should not unwrap the key again.");

            // After the cache window elapses, the entry expires and the next operation unwraps again.
            await Task.Delay(cacheTtl + TimeSpan.FromSeconds(5));

            await CreateItemAsync(container, dekId, TestDoc.PathsToEncrypt);
            storeProvider.UnWrapKeyCallsCount.TryGetValue(masterKeyUri1.ToString(), out int afterExpiry);
            Assert.IsTrue(afterExpiry > afterWarm, "An operation after the cache lifetime elapses should unwrap the key again.");
        }

        [TestMethod]
        public async Task EncryptionReadManyItemAsync()
        {
            TestDoc testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            TestDoc testDoc2 = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            List<(string, PartitionKey)> itemList = new()
            {
                (testDoc.Id, new PartitionKey(testDoc.PK)),
                (testDoc2.Id, new PartitionKey(testDoc2.PK))
            };

            FeedResponse<TestDoc> response = await encryptionContainer.ReadManyItemsAsync<TestDoc>(itemList);

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(2, response.Count);
            VerifyExpectedDocResponse(testDoc, response.Resource.ElementAt(0));
            VerifyExpectedDocResponse(testDoc2, response.Resource.ElementAt(1));

            // stream test.
            ResponseMessage responseStream = await encryptionContainer.ReadManyItemsStreamAsync(itemList);

            Assert.IsTrue(responseStream.IsSuccessStatusCode);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

            JObject contentJObjects = TestCommon.FromStream<JObject>(responseStream.Content);

            if (contentJObjects.SelectToken(Constants.DocumentsResourcePropertyName) is JArray documents)
            {
                VerifyExpectedDocResponse(testDoc, documents.ElementAt(0).ToObject<TestDoc>());
                VerifyExpectedDocResponse(testDoc2, documents.ElementAt(1).ToObject<TestDoc>());
            }
            else
            {
                Assert.Fail("ResponseMessage from ReadManyItemsStreamAsync did not have a valid response. ");
            }
        }

        [TestMethod]
        public async Task EncryptionCreateItem()
        {
            TestDoc testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            await VerifyItemByReadAsync(encryptionContainer, testDoc);

            await VerifyItemByReadStreamAsync(encryptionContainer, testDoc);

            TestDoc expectedDoc = new(testDoc);

#if SDKPROJECTREF
            // FIXME Remove the above once the binary encoding issue is fixed.
            // Read feed (null query)
            await MdeCustomEncryptionTests.ValidateQueryResultsAsync(
                MdeCustomEncryptionTests.encryptionContainer,
                query: null,
                expectedDoc);
#endif

            await ValidateQueryResultsAsync(
                encryptionContainer,
                "SELECT * FROM c",
                expectedDoc);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                string.Format(
                    "SELECT * FROM c where c.PK = '{0}' and c.id = '{1}' and c.NonSensitive = '{2}'",
                    expectedDoc.PK,
                    expectedDoc.Id,
                    expectedDoc.NonSensitive),
                expectedDoc);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                string.Format("SELECT * FROM c where c.Sensitive_IntFormat = '{0}'", testDoc.Sensitive_IntFormat),
                expectedDoc: null);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                queryDefinition: new QueryDefinition(
                    "select * from c where c.id = @theId and c.PK = @thePK")
                         .WithParameter("@theId", expectedDoc.Id)
                         .WithParameter("@thePK", expectedDoc.PK),
                expectedDoc: expectedDoc);

            expectedDoc.Sensitive_NestedObjectFormatL1 = null;
            expectedDoc.Sensitive_ArrayFormat = null;
            expectedDoc.Sensitive_DecimalFormat = 0;
            expectedDoc.Sensitive_IntFormat = 0;
            expectedDoc.Sensitive_FloatFormat = 0;
            expectedDoc.Sensitive_BoolFormat = false;
            expectedDoc.Sensitive_StringFormat = null;
            expectedDoc.Sensitive_DateFormat = new DateTime();

            await ValidateQueryResultsAsync(
                encryptionContainer,
                "SELECT c.id, c.PK, c.NonSensitive FROM c",
                expectedDoc);
        }

        [TestMethod]
        [ExpectedException(typeof(InvalidOperationException), "Decryptable content is not initialized.")]
        public void ValidateDecryptableContent()
        {
            TestDoc testDoc = TestDoc.Create();
            EncryptableItem<TestDoc> encryptableItem = new(testDoc);
            encryptableItem.DecryptableItem.GetItemAsync<TestDoc>();
        }

        [TestMethod]
        public async Task EncryptionCreateItemWithLazyDecryption()
        {
            TestDoc testDoc = TestDoc.Create();
            ItemResponse<EncryptableItem<TestDoc>> createResponse = await encryptionContainer.CreateItemAsync(
                new EncryptableItem<TestDoc>(testDoc),
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, TestDoc.PathsToEncrypt));

            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
            Assert.IsNotNull(createResponse.Resource);

            await ValidateDecryptableItem(createResponse.Resource.DecryptableItem, testDoc);

            // stream
            TestDoc testDoc1 = TestDoc.Create();
            ItemResponse<EncryptableItemStream> createResponseStream = await encryptionContainer.CreateItemAsync(
                new EncryptableItemStream(TestCommon.ToStream(testDoc1)),
                new PartitionKey(testDoc1.PK),
                GetRequestOptions(dekId, TestDoc.PathsToEncrypt));

            Assert.AreEqual(HttpStatusCode.Created, createResponseStream.StatusCode);
            Assert.IsNotNull(createResponseStream.Resource);

            await ValidateDecryptableItem(createResponseStream.Resource.DecryptableItem, testDoc1);
        }

        [TestMethod]
        public async Task EncryptionChangeFeedDecryptionSuccessful()
        {
            string dek2 = "dek2ForChangeFeed";
            await CreateDekAsync(dekProvider, dek2);

            TestDoc testDoc1 = await CreateItemAsync(encryptionContainerForChangeFeed, dekId, TestDoc.PathsToEncrypt);
            TestDoc testDoc2 = await CreateItemAsync(encryptionContainerForChangeFeed, dek2, TestDoc.PathsToEncrypt);

            // change feed iterator
            await ValidateChangeFeedIteratorResponse(encryptionContainerForChangeFeed, testDoc1, testDoc2);

            // change feed processor
            await ValidateChangeFeedProcessorResponse(encryptionContainerForChangeFeed, testDoc1, testDoc2);

            // change feed processor with feed handler
            await ValidateChangeFeedProcessorWithFeedHandlerResponse(encryptionContainerForChangeFeed, testDoc1, testDoc2);

            // change feed processor with manual checkpoint
            await ValidateChangeFeedProcessorWithManualCheckpointResponse(encryptionContainerForChangeFeed, testDoc1, testDoc2);

            // change feed processor with feed stream handler
            await ValidateChangeFeedProcessorWithFeedStreamHandlerResponse(encryptionContainerForChangeFeed, testDoc1, testDoc2);

            // change feed processor manual checkpoint with feed stream handler
            await ValidateChangeFeedProcessorStreamWithManualCheckpointResponse(encryptionContainerForChangeFeed, testDoc1, testDoc2);
        }

        [TestMethod]
        public async Task EncryptionHandleDecryptionFailure()
        {
            string dek2 = "failDek";
            await CreateDekAsync(dekProvider, dek2);

            TestDoc testDoc1 = await CreateItemAsync(encryptionContainer, dek2, TestDoc.PathsToEncrypt);
            TestDoc testDoc2 = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            string query = $"SELECT * FROM c WHERE c.PK in ('{testDoc1.PK}', '{testDoc2.PK}')";

            // success
            await ValidateQueryResultsMultipleDocumentsAsync(encryptionContainer, testDoc1, testDoc2, query);

            // induce failure
            encryptor.FailDecryption = true;

            FeedIterator<DecryptableItem> queryResponseIterator = encryptionContainer.GetItemQueryIterator<DecryptableItem>(query);
            FeedResponse<DecryptableItem> readDocsLazily = await queryResponseIterator.ReadNextAsync();
            try
            {
                await ValidateLazyDecryptionResponse(readDocsLazily.GetEnumerator(), dek2);
            }
            finally
            {
                if (readDocsLazily is IAsyncDisposable disposableResponse)
                {
                    await disposableResponse.DisposeAsync();
                }
            }

            // validate changeFeed handling
            FeedIterator<DecryptableItem> changeIterator = encryptionContainer.GetChangeFeedIterator<DecryptableItem>(
               ChangeFeedStartFrom.Beginning(),
               ChangeFeedMode.Incremental);

            while (changeIterator.HasMoreResults)
            {
                readDocsLazily = await changeIterator.ReadNextAsync();
                try
                {
                    if (readDocsLazily.StatusCode == HttpStatusCode.NotModified)
                    {
                        break;
                    }

                    if (readDocsLazily.Resource != null)
                    {
                        await ValidateLazyDecryptionResponse(readDocsLazily.GetEnumerator(), dek2);
                    }
                }
                finally
                {
                    if (readDocsLazily is IAsyncDisposable disposableChangeFeedResponse)
                    {
                        await disposableChangeFeedResponse.DisposeAsync();
                    }
                }
            }

            // validate changeFeedProcessor handling
            Container leaseContainer = await database.CreateContainerIfNotExistsAsync(
                new ContainerProperties(id: "leasesContainer", partitionKeyPath: "/id"));

            List<DecryptableItem> changeFeedReturnedDocs = new();
            ChangeFeedProcessor cfp = encryptionContainer.GetChangeFeedProcessorBuilder(
                "testCFPFailure",
                (IReadOnlyCollection<DecryptableItem> changes, CancellationToken cancellationToken) =>
                {
                    changeFeedReturnedDocs.AddRange(changes);
                    return Task.CompletedTask;
                })
                .WithInstanceName("dummy")
                .WithLeaseContainer(leaseContainer)
                .WithStartTime(DateTime.MinValue.ToUniversalTime())
                .Build();

            await cfp.StartAsync();
            await Task.Delay(2000);
            await cfp.StopAsync();

            Assert.IsTrue(changeFeedReturnedDocs.Count >= 2);
            try
            {
                await ValidateLazyDecryptionResponse(changeFeedReturnedDocs.GetEnumerator(), dek2);
            }
            finally
            {
                foreach (DecryptableItem item in changeFeedReturnedDocs)
                {
                    await item.DisposeAsync();
                }
            }

            encryptor.FailDecryption = false;
        }

        [TestMethod]
        public async Task EncryptionDecryptQueryResultMultipleDocs()
        {
            TestDoc testDoc1 = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);
            TestDoc testDoc2 = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            // test GetItemLinqQueryable
            await ValidateQueryResultsMultipleDocumentsAsync(encryptionContainer, testDoc1, testDoc2, null);

            string query = $"SELECT * FROM c WHERE c.PK in ('{testDoc1.PK}', '{testDoc2.PK}')";
            await ValidateQueryResultsMultipleDocumentsAsync(encryptionContainer, testDoc1, testDoc2, query);

            // ORDER BY query
            query += " ORDER BY c._ts";
            await ValidateQueryResultsMultipleDocumentsAsync(encryptionContainer, testDoc1, testDoc2, query);
        }

        [TestMethod]
        public async Task EncryptionDecryptQueryResultMultipleEncryptedProperties()
        {
            List<string> pathsEncrypted = new() { "/Sensitive_StringFormat", "/NonSensitive" };
            TestDoc testDoc = await CreateItemAsync(
                encryptionContainer,
                dekId,
                pathsEncrypted);

            TestDoc expectedDoc = new(testDoc);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                "SELECT * FROM c",
                expectedDoc,
                pathsEncrypted: pathsEncrypted);
        }

        [TestMethod]
        public async Task EncryptionDecryptQueryValueResponse()
        {
            await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);
            string query = "SELECT VALUE COUNT(1) FROM c";

            await ValidateQueryResponseAsync(encryptionContainer, query);
            await ValidateQueryResponseWithLazyDecryptionAsync(encryptionContainer, query);
        }

        [TestMethod]
        public async Task EncryptionDecryptGroupByQueryResultTest()
        {
            string partitionKey = Guid.NewGuid().ToString();

            await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt, partitionKey);
            await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt, partitionKey);

            string query = $"SELECT COUNT(c.Id), c.PK " +
                           $"FROM c WHERE c.PK = '{partitionKey}' " +
                           $"GROUP BY c.PK ";

            await ValidateQueryResponseAsync(encryptionContainer, query);
        }

        [TestMethod]
        public async Task EncryptionStreamIteratorValidation()
        {
            await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);
            await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            // test GetItemLinqQueryable with ToEncryptionStreamIterator extension
            await ValidateQueryResponseAsync(encryptionContainer);
        }

        [TestMethod]
        public async Task EncryptionRudItem()
        {
            TestDoc testDoc = await UpsertItemAsync(
                encryptionContainer,
                TestDoc.Create(),
                dekId,
                TestDoc.PathsToEncrypt,
                HttpStatusCode.Created);

            await VerifyItemByReadAsync(encryptionContainer, testDoc);

            testDoc.NonSensitive = Guid.NewGuid().ToString();
            testDoc.Sensitive_StringFormat = Guid.NewGuid().ToString();

            ItemResponse<TestDoc> upsertResponse = await UpsertItemAsync(
                encryptionContainer,
                testDoc,
                dekId,
                TestDoc.PathsToEncrypt,
                HttpStatusCode.OK);
            TestDoc updatedDoc = upsertResponse.Resource;

            await VerifyItemByReadAsync(encryptionContainer, updatedDoc);

            updatedDoc.NonSensitive = Guid.NewGuid().ToString();
            updatedDoc.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc replacedDoc = await ReplaceItemAsync(
                encryptionContainer,
                updatedDoc,
                dekId,
                TestDoc.PathsToEncrypt,
                upsertResponse.ETag);

            await VerifyItemByReadAsync(encryptionContainer, replacedDoc);

            await DeleteItemAsync(encryptionContainer, replacedDoc);
        }

        [TestMethod]
        public async Task EncryptionRudItemLazyDecryption()
        {
            TestDoc testDoc = TestDoc.Create();
            // Upsert (item doesn't exist)
            ItemResponse<EncryptableItem<TestDoc>> upsertResponse = await encryptionContainer.UpsertItemAsync(
                new EncryptableItem<TestDoc>(testDoc),
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, TestDoc.PathsToEncrypt));

            Assert.AreEqual(HttpStatusCode.Created, upsertResponse.StatusCode);
            Assert.IsNotNull(upsertResponse.Resource);

            await ValidateDecryptableItem(upsertResponse.Resource.DecryptableItem, testDoc);
            await VerifyItemByReadAsync(encryptionContainer, testDoc);

            // Upsert with stream (item exists)
            testDoc.NonSensitive = Guid.NewGuid().ToString();
            testDoc.Sensitive_StringFormat = Guid.NewGuid().ToString();

            ItemResponse<EncryptableItemStream> upsertResponseStream = await encryptionContainer.UpsertItemAsync(
                new EncryptableItemStream(TestCommon.ToStream(testDoc)),
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, TestDoc.PathsToEncrypt));

            Assert.AreEqual(HttpStatusCode.OK, upsertResponseStream.StatusCode);
            Assert.IsNotNull(upsertResponseStream.Resource);

            await ValidateDecryptableItem(upsertResponseStream.Resource.DecryptableItem, testDoc);
            await VerifyItemByReadAsync(encryptionContainer, testDoc);

            // replace
            testDoc.NonSensitive = Guid.NewGuid().ToString();
            testDoc.Sensitive_StringFormat = Guid.NewGuid().ToString();

            ItemResponse<EncryptableItemStream> replaceResponseStream = await encryptionContainer.ReplaceItemAsync(
                new EncryptableItemStream(TestCommon.ToStream(testDoc)),
                testDoc.Id,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, TestDoc.PathsToEncrypt, upsertResponseStream.ETag));

            Assert.AreEqual(HttpStatusCode.OK, replaceResponseStream.StatusCode);
            Assert.IsNotNull(replaceResponseStream.Resource);

            await ValidateDecryptableItem(replaceResponseStream.Resource.DecryptableItem, testDoc);
            await VerifyItemByReadAsync(encryptionContainer, testDoc);

            await DeleteItemAsync(encryptionContainer, testDoc);
        }


        [TestMethod]
        public async Task EncryptionResourceTokenAuthRestricted()
        {
            TestDoc testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            User restrictedUser = database.GetUser(Guid.NewGuid().ToString());
            await database.CreateUserAsync(restrictedUser.Id);

            PermissionProperties restrictedUserPermission = await restrictedUser.CreatePermissionAsync(
                new PermissionProperties(Guid.NewGuid().ToString(), PermissionMode.All, itemContainer));

            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            TestEncryptor encryptor = new(dekProvider);

            CosmosClient clientForRestrictedUser = TestCommon.CreateCosmosClient(
                restrictedUserPermission.Token);

            Database databaseForRestrictedUser = clientForRestrictedUser.GetDatabase(database.Id);
            Container containerForRestrictedUser = databaseForRestrictedUser.GetContainer(itemContainer.Id);

            Container encryptionContainerForRestrictedUser = containerForRestrictedUser.WithEncryptor(encryptor);

            await PerformForbiddenOperationAsync(() =>
                dekProvider.InitializeAsync(databaseForRestrictedUser, keyContainer.Id), "CosmosDekProvider.InitializeAsync");

            await PerformOperationOnUninitializedDekProviderAsync(() =>
                dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId), "DEK.ReadAsync");

            try
            {
                await encryptionContainerForRestrictedUser.ReadItemAsync<TestDoc>(testDoc.Id, new PartitionKey(testDoc.PK));
            }
            catch (InvalidOperationException ex)
            {
                Assert.AreEqual(ex.Message, "The CosmosDataEncryptionKeyProvider was not initialized.");
            }

            try
            {
                await encryptionContainerForRestrictedUser.ReadItemStreamAsync(testDoc.Id, new PartitionKey(testDoc.PK));
            }
            catch (InvalidOperationException ex)
            {
                Assert.AreEqual(ex.Message, "The CosmosDataEncryptionKeyProvider was not initialized.");
            }
        }

        [TestMethod]
        public async Task EncryptionResourceTokenAuthAllowed()
        {
            User keyManagerUser = database.GetUser(Guid.NewGuid().ToString());
            await database.CreateUserAsync(keyManagerUser.Id);

            PermissionProperties keyManagerUserPermission = await keyManagerUser.CreatePermissionAsync(
                new PermissionProperties(Guid.NewGuid().ToString(), PermissionMode.All, keyContainer));

            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            TestEncryptor encryptor = new(dekProvider);
            CosmosClient clientForKeyManagerUser = TestCommon.CreateCosmosClient(keyManagerUserPermission.Token);

            Database databaseForKeyManagerUser = clientForKeyManagerUser.GetDatabase(database.Id);

            await dekProvider.InitializeAsync(databaseForKeyManagerUser, keyContainer.Id);

            DataEncryptionKeyProperties readDekProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readDekProperties);
        }

        [TestMethod]
        public async Task EncryptionRestrictedProperties()
        {
            try
            {
                await CreateItemAsync(encryptionContainer, dekId, new List<string>() { "/id" });
                Assert.Fail("Expected item creation with id specified to be encrypted to fail.");
            }
            catch (InvalidOperationException ex)
            {
                Assert.AreEqual("PathsToEncrypt includes a invalid path: '/id'.", ex.Message);
            }

            try
            {
                await CreateItemAsync(encryptionContainer, dekId, new List<string>() { "/PK" });
                Assert.Fail("Expected item creation with PK specified to be encrypted to fail.");
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
            }
        }

        [TestMethod]
        public async Task EncryptionBulkCrud()
        {
            TestDoc docToReplace = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);
            docToReplace.NonSensitive = Guid.NewGuid().ToString();
            docToReplace.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc docToUpsert = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);
            docToUpsert.NonSensitive = Guid.NewGuid().ToString();
            docToUpsert.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc docToDelete = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            CosmosClient clientWithBulk = TestCommon.CreateCosmosClient(builder => builder
                .WithBulkExecution(true)
                .Build());

            Database databaseWithBulk = clientWithBulk.GetDatabase(database.Id);
            Container containerWithBulk = databaseWithBulk.GetContainer(itemContainer.Id);
            Container encryptionContainerWithBulk = containerWithBulk.WithEncryptor(encryptor);

            List<Task> tasks = new()
            {
                CreateItemAsync(encryptionContainerWithBulk, dekId, TestDoc.PathsToEncrypt),
                UpsertItemAsync(encryptionContainerWithBulk, TestDoc.Create(), dekId, TestDoc.PathsToEncrypt, HttpStatusCode.Created),
                ReplaceItemAsync(encryptionContainerWithBulk, docToReplace, dekId, TestDoc.PathsToEncrypt),
                UpsertItemAsync(encryptionContainerWithBulk, docToUpsert, dekId, TestDoc.PathsToEncrypt, HttpStatusCode.OK),
                DeleteItemAsync(encryptionContainerWithBulk, docToDelete)
            };

            await Task.WhenAll(tasks);
        }

        [TestMethod]
        public async Task EncryptionTransactionBatchCrud()
        {
            string partitionKey = "thePK";
            string dek1 = dekId;
            string dek2 = "dek2Forbatch";
            await CreateDekAsync(dekProvider, dek2);

            TestDoc doc1ToCreate = TestDoc.Create(partitionKey);
            TestDoc doc2ToCreate = TestDoc.Create(partitionKey);
            TestDoc doc3ToCreate = TestDoc.Create(partitionKey);
            TestDoc doc4ToCreate = TestDoc.Create(partitionKey);

            ItemResponse<TestDoc> doc1ToReplaceCreateResponse = await CreateItemAsync(encryptionContainer, dek1, TestDoc.PathsToEncrypt, partitionKey);
            TestDoc doc1ToReplace = doc1ToReplaceCreateResponse.Resource;
            doc1ToReplace.NonSensitive = Guid.NewGuid().ToString();
            doc1ToReplace.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc doc2ToReplace = await CreateItemAsync(encryptionContainer, dek2, TestDoc.PathsToEncrypt, partitionKey);
            doc2ToReplace.NonSensitive = Guid.NewGuid().ToString();
            doc2ToReplace.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc doc1ToUpsert = await CreateItemAsync(encryptionContainer, dek2, TestDoc.PathsToEncrypt, partitionKey);
            doc1ToUpsert.NonSensitive = Guid.NewGuid().ToString();
            doc1ToUpsert.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc doc2ToUpsert = await CreateItemAsync(encryptionContainer, dek1, TestDoc.PathsToEncrypt, partitionKey);
            doc2ToUpsert.NonSensitive = Guid.NewGuid().ToString();
            doc2ToUpsert.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TestDoc docToDelete = await CreateItemAsync(encryptionContainer, dek1, TestDoc.PathsToEncrypt, partitionKey);

            TransactionalBatchResponse batchResponse = await encryptionContainer.CreateTransactionalBatch(new PartitionKey(partitionKey))
                .CreateItem(doc1ToCreate, GetBatchItemRequestOptions(dek1, TestDoc.PathsToEncrypt))
                .CreateItemStream(doc2ToCreate.ToStream(), GetBatchItemRequestOptions(dek2, TestDoc.PathsToEncrypt))
                .ReplaceItem(doc1ToReplace.Id, doc1ToReplace, GetBatchItemRequestOptions(dek2, TestDoc.PathsToEncrypt, doc1ToReplaceCreateResponse.ETag))
                .CreateItem(doc3ToCreate)
                .CreateItem(doc4ToCreate, GetBatchItemRequestOptions(dek1, new List<string>())) // empty PathsToEncrypt list
                .ReplaceItemStream(doc2ToReplace.Id, doc2ToReplace.ToStream(), GetBatchItemRequestOptions(dek2, TestDoc.PathsToEncrypt))
                .UpsertItem(doc1ToUpsert, GetBatchItemRequestOptions(dek1, TestDoc.PathsToEncrypt))
                .DeleteItem(docToDelete.Id)
                .UpsertItemStream(doc2ToUpsert.ToStream(), GetBatchItemRequestOptions(dek2, TestDoc.PathsToEncrypt))
                .ExecuteAsync();

            Assert.AreEqual(HttpStatusCode.OK, batchResponse.StatusCode);

            TransactionalBatchOperationResult<TestDoc> doc1 = batchResponse.GetOperationResultAtIndex<TestDoc>(0);
            VerifyExpectedDocResponse(doc1ToCreate, doc1.Resource);

            TransactionalBatchOperationResult<TestDoc> doc2 = batchResponse.GetOperationResultAtIndex<TestDoc>(1);
            VerifyExpectedDocResponse(doc2ToCreate, doc2.Resource);

            TransactionalBatchOperationResult<TestDoc> doc3 = batchResponse.GetOperationResultAtIndex<TestDoc>(2);
            VerifyExpectedDocResponse(doc1ToReplace, doc3.Resource);

            TransactionalBatchOperationResult<TestDoc> doc4 = batchResponse.GetOperationResultAtIndex<TestDoc>(3);
            VerifyExpectedDocResponse(doc3ToCreate, doc4.Resource);

            TransactionalBatchOperationResult<TestDoc> doc5 = batchResponse.GetOperationResultAtIndex<TestDoc>(4);
            VerifyExpectedDocResponse(doc4ToCreate, doc5.Resource);

            TransactionalBatchOperationResult<TestDoc> doc6 = batchResponse.GetOperationResultAtIndex<TestDoc>(5);
            VerifyExpectedDocResponse(doc2ToReplace, doc6.Resource);

            TransactionalBatchOperationResult<TestDoc> doc7 = batchResponse.GetOperationResultAtIndex<TestDoc>(6);
            VerifyExpectedDocResponse(doc1ToUpsert, doc7.Resource);

            TransactionalBatchOperationResult<TestDoc> doc8 = batchResponse.GetOperationResultAtIndex<TestDoc>(8);
            VerifyExpectedDocResponse(doc2ToUpsert, doc8.Resource);

            await VerifyItemByReadAsync(encryptionContainer, doc1ToCreate);
            await VerifyItemByReadAsync(encryptionContainer, doc2ToCreate, dekId: dek2);
            await VerifyItemByReadAsync(encryptionContainer, doc3ToCreate, isDocDecrypted: false);
            await VerifyItemByReadAsync(encryptionContainer, doc4ToCreate, isDocDecrypted: false);
            await VerifyItemByReadAsync(encryptionContainer, doc1ToReplace, dekId: dek2);
            await VerifyItemByReadAsync(encryptionContainer, doc2ToReplace, dekId: dek2);
            await VerifyItemByReadAsync(encryptionContainer, doc1ToUpsert);
            await VerifyItemByReadAsync(encryptionContainer, doc2ToUpsert, dekId: dek2);

            ResponseMessage readResponseMessage = await encryptionContainer.ReadItemStreamAsync(docToDelete.Id, new PartitionKey(docToDelete.PK));
            Assert.AreEqual(HttpStatusCode.NotFound, readResponseMessage.StatusCode);

            // doc3ToCreate, doc4ToCreate wasn't encrypted
            await VerifyItemByReadAsync(itemContainer, doc3ToCreate);
            await VerifyItemByReadAsync(itemContainer, doc4ToCreate);
        }

        [TestMethod]
        public async Task EncryptionTransactionalBatchWithCustomSerializer()
        {
            CustomSerializer customSerializer = new();
            CosmosClient clientWithCustomSerializer = TestCommon.CreateCosmosClient(builder => builder
                .WithCustomSerializer(customSerializer)
                .Build());

            Database databaseWithCustomSerializer = clientWithCustomSerializer.GetDatabase(database.Id);
            Container containerWithCustomSerializer = databaseWithCustomSerializer.GetContainer(itemContainer.Id);
            Container encryptionContainerWithCustomSerializer = containerWithCustomSerializer.WithEncryptor(encryptor);

            string partitionKey = "thePK";
            string dek1 = dekId;

            TestDoc doc1ToCreate = TestDoc.Create(partitionKey);

            ItemResponse<TestDoc> doc1ToReplaceCreateResponse = await CreateItemAsync(encryptionContainerWithCustomSerializer, dek1, TestDoc.PathsToEncrypt, partitionKey);
            TestDoc doc1ToReplace = doc1ToReplaceCreateResponse.Resource;
            doc1ToReplace.NonSensitive = Guid.NewGuid().ToString();
            doc1ToReplace.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TransactionalBatchResponse batchResponse = await encryptionContainerWithCustomSerializer.CreateTransactionalBatch(new PartitionKey(partitionKey))
                .CreateItem(doc1ToCreate, GetBatchItemRequestOptions(dek1, TestDoc.PathsToEncrypt))
                .ReplaceItem(doc1ToReplace.Id, doc1ToReplace, GetBatchItemRequestOptions(dek1, TestDoc.PathsToEncrypt, doc1ToReplaceCreateResponse.ETag))
                .ExecuteAsync();

            Assert.AreEqual(HttpStatusCode.OK, batchResponse.StatusCode);
            // FromStream is called as part of CreateItem request
            Assert.AreEqual(1, customSerializer.FromStreamCalled);

            TransactionalBatchOperationResult<TestDoc> doc1 = batchResponse.GetOperationResultAtIndex<TestDoc>(0);
            VerifyExpectedDocResponse(doc1ToCreate, doc1.Resource);
            Assert.AreEqual(2, customSerializer.FromStreamCalled);

            TransactionalBatchOperationResult<TestDoc> doc2 = batchResponse.GetOperationResultAtIndex<TestDoc>(1);
            VerifyExpectedDocResponse(doc1ToReplace, doc2.Resource);
            Assert.AreEqual(3, customSerializer.FromStreamCalled);

            await VerifyItemByReadAsync(encryptionContainerWithCustomSerializer, doc1ToCreate);
            await VerifyItemByReadAsync(encryptionContainerWithCustomSerializer, doc1ToReplace);
        }

        [TestMethod]
        public async Task VerifyDekOperationWithSystemTextSerializer()
        {
            System.Text.Json.JsonSerializerOptions jsonSerializerOptions = new()
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            };

            CosmosSystemTextJsonSerializer cosmosSystemTextJsonSerializer = new(jsonSerializerOptions);

            CosmosClient clientWithCosmosSystemTextJsonSerializer = TestCommon.CreateCosmosClient(builder => builder
                .WithCustomSerializer(cosmosSystemTextJsonSerializer)
                .Build());

            // get database and container
            Database databaseWithCosmosSystemTextJsonSerializer = clientWithCosmosSystemTextJsonSerializer.GetDatabase(database.Id);
            Container containerWithCosmosSystemTextJsonSerializer = databaseWithCosmosSystemTextJsonSerializer.GetContainer(itemContainer.Id);

            // create the Dek container
            Container dekContainerWithCosmosSystemTextJsonSerializer = await databaseWithCosmosSystemTextJsonSerializer.CreateContainerAsync(Guid.NewGuid().ToString(), "/id", 400);

            CosmosDataEncryptionKeyProvider dekProviderWithCosmosSystemTextJsonSerializer = new(new TestEncryptionKeyStoreProvider());
            await dekProviderWithCosmosSystemTextJsonSerializer.InitializeAsync(databaseWithCosmosSystemTextJsonSerializer, dekContainerWithCosmosSystemTextJsonSerializer.Id);

            TestEncryptor encryptorWithCosmosSystemTextJsonSerializer = new(dekProviderWithCosmosSystemTextJsonSerializer);

            // enable encryption on container
            Container encryptionContainerWithCosmosSystemTextJsonSerializer = containerWithCosmosSystemTextJsonSerializer.WithEncryptor(encryptorWithCosmosSystemTextJsonSerializer);

            string dekId = "dekWithSystemTextJson";
            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(dekProviderWithCosmosSystemTextJsonSerializer, dekId);
            Assert.AreEqual(
                new EncryptionKeyWrapMetadata(name: "metadata1", value: metadata1.Value),
                dekProperties.EncryptionKeyWrapMetadata);

            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(databaseWithCosmosSystemTextJsonSerializer, dekContainerWithCosmosSystemTextJsonSerializer.Id);
            DataEncryptionKeyProperties readProperties = await dekProviderWithCosmosSystemTextJsonSerializer.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);

            // rewrap
            ItemResponse<DataEncryptionKeyProperties> dekResponse = await dekProviderWithCosmosSystemTextJsonSerializer.DataEncryptionKeyContainer.RewrapDataEncryptionKeyAsync(
               dekId,
               metadata2);

            Assert.AreEqual(HttpStatusCode.OK, dekResponse.StatusCode);
            dekProperties = VerifyDekResponse(
                dekResponse,
                dekId);
            Assert.AreEqual(
                metadata2,
                dekProperties.EncryptionKeyWrapMetadata);

            readProperties = await dekProviderWithCosmosSystemTextJsonSerializer.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);

            TestDocSystemText testDocSystemText = new()
            {
                Id = Guid.NewGuid().ToString(),
                ActivityId = Guid.NewGuid().ToString(),
                PartitionKey = "myPartitionKey",
                Status = "Active"
            };

            // Create items that use System.Text.Json serialization attributes
            ItemResponse<TestDocSystemText> createTestDoc = await encryptionContainerWithCosmosSystemTextJsonSerializer.CreateItemAsync(
                testDocSystemText,
                new PartitionKey(testDocSystemText.PartitionKey),
                GetRequestOptions(dekId, new List<string>() { "/status" }, legacyAlgo: false));

            Assert.AreEqual(HttpStatusCode.Created, createTestDoc.StatusCode);

            string contosoV1 = "Contoso_v001";
            string contosoV2 = "Contoso_v002";
            string fabrikamV1 = "Fabrikam_v001";
            string fabrikamV2 = "Fabrikam_v002";

            await CreateDekAsync(dekProviderWithCosmosSystemTextJsonSerializer, contosoV1);
            await CreateDekAsync(dekProviderWithCosmosSystemTextJsonSerializer, contosoV2);
            await CreateDekAsync(dekProviderWithCosmosSystemTextJsonSerializer, fabrikamV1);
            await CreateDekAsync(dekProviderWithCosmosSystemTextJsonSerializer, fabrikamV2);

            // Test getting all keys
            await IterateDekFeedAsync(
                dekProviderWithCosmosSystemTextJsonSerializer,
                new List<string> { dekId, contosoV1, contosoV2, fabrikamV1, fabrikamV2 },
                isExpectedDeksCompleteSetForRequest: true,
                isResultOrderExpected: false,
                "SELECT * from c");

            // Test getting specific subset of keys
            await IterateDekFeedAsync(
                dekProviderWithCosmosSystemTextJsonSerializer,
                new List<string> { contosoV2 },
                isExpectedDeksCompleteSetForRequest: false,
                isResultOrderExpected: true,
                "SELECT TOP 1 * from c where c.id >= 'Contoso_v000' and c.id <= 'Contoso_v999' ORDER BY c.id DESC");

            // Ensure only required results are returned
            await IterateDekFeedAsync(
                dekProviderWithCosmosSystemTextJsonSerializer,
                new List<string> { contosoV1, contosoV2 },
                isExpectedDeksCompleteSetForRequest: true,
                isResultOrderExpected: true,
                "SELECT * from c where c.id >= 'Contoso_v000' and c.id <= 'Contoso_v999' ORDER BY c.id ASC");

            // Test pagination
            await IterateDekFeedAsync(
                dekProviderWithCosmosSystemTextJsonSerializer,
                new List<string> { dekId, contosoV1, contosoV2, fabrikamV1, fabrikamV2 },
                isExpectedDeksCompleteSetForRequest: true,
                isResultOrderExpected: false,
                "SELECT * from c",
                itemCountInPage: 3);

            // cleanup
            FeedIterator<TestDocSystemText> iterator = containerWithCosmosSystemTextJsonSerializer.GetItemQueryIterator<TestDocSystemText>();

            while (iterator.HasMoreResults)
            {
                FeedResponse<TestDocSystemText> feedResponse = await iterator.ReadNextAsync();
                foreach (TestDocSystemText testDoc in feedResponse)
                {
                    if (testDoc.Id == null)
                    {
                        continue;
                    }
                    await containerWithCosmosSystemTextJsonSerializer.DeleteItemAsync<TestDocSystemText>(testDoc.Id, new PartitionKey(testDoc.PartitionKey));
                }
            }
        }

        [TestMethod]
        public async Task EncryptionTransactionalBatchConflictResponse()
        {
            string partitionKey = "thePK";
            string dek1 = dekId;

            ItemResponse<TestDoc> doc1CreatedResponse = await CreateItemAsync(encryptionContainer, dek1, TestDoc.PathsToEncrypt, partitionKey);
            TestDoc doc1ToCreateAgain = doc1CreatedResponse.Resource;
            doc1ToCreateAgain.NonSensitive = Guid.NewGuid().ToString();
            doc1ToCreateAgain.Sensitive_StringFormat = Guid.NewGuid().ToString();

            TransactionalBatchResponse batchResponse = await encryptionContainer.CreateTransactionalBatch(new PartitionKey(partitionKey))
                .CreateItem(doc1ToCreateAgain, GetBatchItemRequestOptions(dek1, TestDoc.PathsToEncrypt))
                .ExecuteAsync();

            Assert.AreEqual(HttpStatusCode.Conflict, batchResponse.StatusCode);
            Assert.AreEqual(1, batchResponse.Count);
        }

        // One of query or queryDefinition is to be passed in non-null
        private static async Task ValidateQueryResultsAsync(
            Container container,
            string query = null,
            TestDoc expectedDoc = null,
            QueryDefinition queryDefinition = null,
            List<string> pathsEncrypted = null,
            bool legacyAlgo = false)
        {
            QueryRequestOptions requestOptions = expectedDoc != null
                ? new QueryRequestOptions()
                {
                    PartitionKey = new PartitionKey(expectedDoc.PK),
                }
                : null;

            FeedIterator<TestDoc> queryResponseIterator;
            FeedIterator<DecryptableItem> queryResponseIteratorForLazyDecryption;
            if (query != null)
            {
                queryResponseIterator = container.GetItemQueryIterator<TestDoc>(query, requestOptions: requestOptions);
                queryResponseIteratorForLazyDecryption = container.GetItemQueryIterator<DecryptableItem>(query, requestOptions: requestOptions);
            }
            else
            {
                queryResponseIterator = container.GetItemQueryIterator<TestDoc>(queryDefinition, requestOptions: requestOptions);
                queryResponseIteratorForLazyDecryption = container.GetItemQueryIterator<DecryptableItem>(queryDefinition, requestOptions: requestOptions);
            }
            FeedResponse<TestDoc> readDocs = await queryResponseIterator.ReadNextAsync();
            Assert.AreEqual(null, readDocs.ContinuationToken);

            FeedResponse<DecryptableItem> readDocsLazily = await queryResponseIteratorForLazyDecryption.ReadNextAsync();
            Assert.AreEqual(null, readDocsLazily.ContinuationToken);

            if (expectedDoc != null)
            {
                Assert.AreEqual(1, readDocs.Count);
                TestDoc readDoc = readDocs.Single();
                VerifyExpectedDocResponse(expectedDoc, readDoc);

                Assert.AreEqual(1, readDocsLazily.Count);
                if (!legacyAlgo)
                {
                    await ValidateDecryptableItem(readDocsLazily.First(), expectedDoc, pathsEncrypted: pathsEncrypted);
                }
                else
                {
                    await ValidateDecryptableItem(readDocsLazily.First(), expectedDoc, dekId: legacydekId, pathsEncrypted: pathsEncrypted);
                }
            }
            else
            {
                Assert.AreEqual(0, readDocs.Count);
            }
        }

        private static async Task ValidateQueryResultsMultipleDocumentsAsync(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2,
            string query,
            bool compareEncryptedProperty = true)
        {
            FeedIterator<TestDoc> queryResponseIterator;
            FeedIterator<DecryptableItem> queryResponseIteratorForLazyDecryption;

            if (query == null)
            {
                IOrderedQueryable<TestDoc> linqQueryable = container.GetItemLinqQueryable<TestDoc>();
                queryResponseIterator = container.ToEncryptionFeedIterator(linqQueryable);

                IOrderedQueryable<DecryptableItem> linqQueryableDecryptableItem = container.GetItemLinqQueryable<DecryptableItem>();
                queryResponseIteratorForLazyDecryption = container.ToEncryptionFeedIterator(linqQueryableDecryptableItem);
            }
            else
            {
                queryResponseIterator = container.GetItemQueryIterator<TestDoc>(query);
                queryResponseIteratorForLazyDecryption = container.GetItemQueryIterator<DecryptableItem>(query);
            }

            FeedResponse<TestDoc> readDocs = await queryResponseIterator.ReadNextAsync();
            Assert.AreEqual(null, readDocs.ContinuationToken);

            FeedResponse<DecryptableItem> readDocsLazily = await queryResponseIteratorForLazyDecryption.ReadNextAsync();
            Assert.AreEqual(null, readDocsLazily.ContinuationToken);

            if (query == null)
            {
                Assert.IsTrue(readDocs.Count >= 2);
                Assert.IsTrue(readDocsLazily.Count >= 2);
            }
            else
            {
                Assert.AreEqual(2, readDocs.Count);
                Assert.AreEqual(2, readDocsLazily.Count);
            }

            for (int index = 0; index < readDocs.Count; index++)
            {
                if (readDocs.ElementAt(index).Id.Equals(testDoc1.Id))
                {
                    if (compareEncryptedProperty)
                    {
                        VerifyExpectedDocResponse(readDocs.ElementAt(index), testDoc1);
                    }
                    else
                    {
                        testDoc1.EqualsExceptEncryptedProperty(readDocs.ElementAt(index));
                    }
                }
                else if (readDocs.ElementAt(index).Id.Equals(testDoc2.Id))
                {
                    if (compareEncryptedProperty)
                    {
                        VerifyExpectedDocResponse(readDocs.ElementAt(index), testDoc2);
                    }
                    else
                    {
                        testDoc2.EqualsExceptEncryptedProperty(readDocs.ElementAt(index));
                    }
                }
            }
        }

        private static async Task ValidateQueryResponseAsync(Container container,
            string query = null)
        {
            FeedIterator feedIterator;
            if (query == null)
            {
                IOrderedQueryable<TestDoc> linqQueryable = container.GetItemLinqQueryable<TestDoc>();
                feedIterator = container.ToEncryptionStreamIterator(linqQueryable);
            }
            else
            {
                feedIterator = container.GetItemQueryStreamIterator(query);
            }

            while (feedIterator.HasMoreResults)
            {
                ResponseMessage response = await feedIterator.ReadNextAsync();
                Assert.IsTrue(response.IsSuccessStatusCode);
                Assert.IsNull(response.ErrorMessage);
            }
        }

        private static async Task ValidateQueryResponseWithLazyDecryptionAsync(Container container,
            string query = null)
        {
            FeedIterator<DecryptableItem> queryResponseIteratorForLazyDecryption = container.GetItemQueryIterator<DecryptableItem>(query);
            FeedResponse<DecryptableItem> readDocsLazily = await queryResponseIteratorForLazyDecryption.ReadNextAsync();
            Assert.AreEqual(null, readDocsLazily.ContinuationToken);
            Assert.AreEqual(1, readDocsLazily.Count);
            (dynamic readDoc, DecryptionContext decryptionContext) = await readDocsLazily.First().GetItemAsync<dynamic>();
            Assert.IsTrue((long)readDoc >= 1);
            Assert.IsNull(decryptionContext);
        }

        private static async Task ValidateChangeFeedIteratorResponse(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2)
        {
            FeedIterator<TestDoc> changeIterator = container.GetChangeFeedIterator<TestDoc>(
                ChangeFeedStartFrom.Beginning(),
                ChangeFeedMode.Incremental);

            while (changeIterator.HasMoreResults)
            {
                FeedResponse<TestDoc> testDocs = await changeIterator.ReadNextAsync();
                if (testDocs.StatusCode == HttpStatusCode.NotModified)
                {
                    break;
                }

                Assert.AreEqual(testDocs.Count, 2);

                VerifyExpectedDocResponse(testDoc1, testDocs.Resource.ElementAt(0));
                VerifyExpectedDocResponse(testDoc2, testDocs.Resource.ElementAt(1));
            }
        }

        private static async Task ValidateChangeFeedProcessorResponse(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2)
        {
            Database leaseDatabase = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            Container leaseContainer = await leaseDatabase.CreateContainerIfNotExistsAsync(
                new ContainerProperties(id: "leases", partitionKeyPath: "/id"));
            ManualResetEvent allDocsProcessed = new(false);
            int processedDocCount = 0;

            List<TestDoc> changeFeedReturnedDocs = new();
            ChangeFeedProcessor cfp = container.GetChangeFeedProcessorBuilder(
                "testCFP",
                (IReadOnlyCollection<TestDoc> changes, CancellationToken cancellationToken) =>
                {
                    changeFeedReturnedDocs.AddRange(changes);
                    processedDocCount += changes.Count;
                    if (processedDocCount == 2)
                    {
                        allDocsProcessed.Set();
                    }

                    return Task.CompletedTask;
                })
                .WithInstanceName("random")
                .WithLeaseContainer(leaseContainer)
                .WithStartTime(DateTime.MinValue.ToUniversalTime())
                .Build();

            await cfp.StartAsync();
            bool isStartOk = allDocsProcessed.WaitOne(60000);
            await cfp.StopAsync();

            Assert.AreEqual(changeFeedReturnedDocs.Count, 2);

            VerifyExpectedDocResponse(testDoc1, changeFeedReturnedDocs[^2]);
            VerifyExpectedDocResponse(testDoc2, changeFeedReturnedDocs[^1]);

            if (leaseDatabase != null)
            {
                using (await leaseDatabase.DeleteStreamAsync()) { }
            }
        }

        private static async Task ValidateChangeFeedProcessorWithFeedHandlerResponse(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2)
        {
            Database leaseDatabase = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            Container leaseContainer = await leaseDatabase.CreateContainerIfNotExistsAsync(
                new ContainerProperties(id: "leases", partitionKeyPath: "/id"));
            ManualResetEvent allDocsProcessed = new(false);
            int processedDocCount = 0;

            List<TestDoc> changeFeedReturnedDocs = new();
            ChangeFeedProcessor cfp = container.GetChangeFeedProcessorBuilder(
                "testCFPWithFeedHandler",
                (
                    ChangeFeedProcessorContext context,
                    IReadOnlyCollection<TestDoc> changes,
                    CancellationToken cancellationToken) =>
                {
                    changeFeedReturnedDocs.AddRange(changes);
                    processedDocCount += changes.Count;
                    if (processedDocCount == 2)
                    {
                        allDocsProcessed.Set();
                    }

                    return Task.CompletedTask;
                })
                .WithInstanceName("random")
                .WithLeaseContainer(leaseContainer)
                .WithStartTime(DateTime.MinValue.ToUniversalTime())
                .Build();

            await cfp.StartAsync();
            bool isStartOk = allDocsProcessed.WaitOne(60000);
            await cfp.StopAsync();

            Assert.AreEqual(changeFeedReturnedDocs.Count, 2);

            VerifyExpectedDocResponse(testDoc1, changeFeedReturnedDocs[^2]);
            VerifyExpectedDocResponse(testDoc2, changeFeedReturnedDocs[^1]);

            if (leaseDatabase != null)
            {
                using (await leaseDatabase.DeleteStreamAsync()) { }
            }
        }

        private static async Task ValidateChangeFeedProcessorWithManualCheckpointResponse(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2)
        {
            Database leaseDatabase = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            Container leaseContainer = await leaseDatabase.CreateContainerIfNotExistsAsync(
                new ContainerProperties(id: "leases", partitionKeyPath: "/id"));
            ManualResetEvent allDocsProcessed = new(false);
            int processedDocCount = 0;

            List<TestDoc> changeFeedReturnedDocs = new();
            ChangeFeedProcessor cfp = container.GetChangeFeedProcessorBuilderWithManualCheckpoint(
                "testCFPWithManualCheckpoint",
                (
                    ChangeFeedProcessorContext context,
                    IReadOnlyCollection<TestDoc> changes,
                    Func<Task> tryCheckpointAsync,
                    CancellationToken cancellationToken) =>
                {
                    changeFeedReturnedDocs.AddRange(changes);
                    processedDocCount += changes.Count;
                    if (processedDocCount == 2)
                    {
                        allDocsProcessed.Set();
                    }

                    return Task.CompletedTask;
                })
                .WithInstanceName("random")
                .WithLeaseContainer(leaseContainer)
                .WithStartTime(DateTime.MinValue.ToUniversalTime())
                .Build();

            await cfp.StartAsync();
            bool isStartOk = allDocsProcessed.WaitOne(60000);
            await cfp.StopAsync();

            Assert.AreEqual(changeFeedReturnedDocs.Count, 2);

            VerifyExpectedDocResponse(testDoc1, changeFeedReturnedDocs[^2]);
            VerifyExpectedDocResponse(testDoc2, changeFeedReturnedDocs[^1]);

            if (leaseDatabase != null)
            {
                using (await leaseDatabase.DeleteStreamAsync()) { }
            }
        }

        private static async Task ValidateChangeFeedProcessorWithFeedStreamHandlerResponse(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2)
        {
            Database leaseDatabase = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            Container leaseContainer = await leaseDatabase.CreateContainerIfNotExistsAsync(
                new ContainerProperties(id: "leases", partitionKeyPath: "/id"));
            ManualResetEvent allDocsProcessed = new(false);
            int processedDocCount = 0;

            ChangeFeedProcessor cfp = container.GetChangeFeedProcessorBuilder(
                "testCFPWithFeedStreamHandler",
                (
context,
changes,
cancellationToken) =>
                {
                    string changeFeed = string.Empty;
                    using (StreamReader streamReader = new(changes))
                    {
                        changeFeed = streamReader.ReadToEnd();
                    }

                    if (changeFeed.Contains(testDoc1.Id))
                    {
                        processedDocCount++;
                    }

                    if (changeFeed.Contains(testDoc2.Id))
                    {
                        processedDocCount++;
                    }

                    if (processedDocCount == 2)
                    {
                        allDocsProcessed.Set();
                    }

                    return Task.CompletedTask;
                })
                .WithInstanceName("random")
                .WithLeaseContainer(leaseContainer)
                .WithStartTime(DateTime.MinValue.ToUniversalTime())
                .Build();

            await cfp.StartAsync();
            bool isStartOk = allDocsProcessed.WaitOne(60000);
            await cfp.StopAsync();

            Assert.IsTrue(
                isStartOk,
                "Change feed processor with stream handler did not observe the expected items before timing out.");

            Assert.AreEqual(
                2,
                processedDocCount,
                $"Expected stream handler to process both documents, but processed count was {processedDocCount}.");

            if (leaseDatabase != null)
            {
                using (await leaseDatabase.DeleteStreamAsync()) { }
            }
        }

        private static async Task ValidateChangeFeedProcessorStreamWithManualCheckpointResponse(
            Container container,
            TestDoc testDoc1,
            TestDoc testDoc2)
        {
            Database leaseDatabase = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            Container leaseContainer = await leaseDatabase.CreateContainerIfNotExistsAsync(
                new ContainerProperties(id: "leases", partitionKeyPath: "/id"));
            ManualResetEvent allDocsProcessed = new(false);
            int processedDocCount = 0;

            ChangeFeedProcessor cfp = container.GetChangeFeedProcessorBuilderWithManualCheckpoint(
                "testCFPStreamWithManualCheckpoint",
                (
context,
changes,
tryCheckpointAsync,
cancellationToken) =>
                {
                    string changeFeed = string.Empty;
                    using (StreamReader streamReader = new(changes))
                    {
                        changeFeed = streamReader.ReadToEnd();
                    }

                    if (changeFeed.Contains(testDoc1.Id))
                    {
                        processedDocCount++;
                    }

                    if (changeFeed.Contains(testDoc2.Id))
                    {
                        processedDocCount++;
                    }

                    if (processedDocCount == 2)
                    {
                        allDocsProcessed.Set();
                    }

                    return Task.CompletedTask;
                })
                .WithInstanceName("random")
                .WithLeaseContainer(leaseContainer)
                .WithStartTime(DateTime.MinValue.ToUniversalTime())
                .Build();

            await cfp.StartAsync();
            bool isStartOk = allDocsProcessed.WaitOne(60000);
            await cfp.StopAsync();

            Assert.IsTrue(
                isStartOk,
                "Change feed processor stream handler with manual checkpoint did not observe the expected items before timing out.");

            Assert.AreEqual(
                2,
                processedDocCount,
                $"Expected stream handler with manual checkpoint to process both documents, but processed count was {processedDocCount}.");

            if (leaseDatabase != null)
            {
                using (await leaseDatabase.DeleteStreamAsync()) { }
            }
        }

        private static async Task ValidateLazyDecryptionResponse(
            IEnumerator<DecryptableItem> readDocsLazily,
            string failureDek)
        {
            int decryptedDoc = 0;
            int failedDoc = 0;

            while (readDocsLazily.MoveNext())
            {
                try
                {
                    (_, _) = await readDocsLazily.Current.GetItemAsync<dynamic>();
                    decryptedDoc++;
                }
                catch (EncryptionException encryptionException)
                {
                    failedDoc++;
                    ValidateEncryptionException(encryptionException, failureDek);
                }
            }

            Assert.IsTrue(decryptedDoc >= 1);
            Assert.AreEqual(1, failedDoc);
        }

        private static void ValidateEncryptionException(
            EncryptionException encryptionException,
            string failureDek)
        {
            Assert.AreEqual(failureDek, encryptionException.DataEncryptionKeyId);
            Assert.IsNotNull(encryptionException.EncryptedContent);
            Assert.IsNotNull(encryptionException.InnerException);
            Assert.IsTrue(encryptionException.InnerException is InvalidOperationException);
            Assert.AreEqual(encryptionException.InnerException.Message, "Null DataEncryptionKey returned.");
        }

        private static async Task IterateDekFeedAsync(
                    CosmosDataEncryptionKeyProvider dekProvider,
                    List<string> expectedDekIds,
                    bool isExpectedDeksCompleteSetForRequest,
                    bool isResultOrderExpected,
                    string query,
                    int? itemCountInPage = null,
                    QueryDefinition queryDefinition = null)
        {
            int remainingItemCount = expectedDekIds.Count;
            QueryRequestOptions requestOptions = null;
            if (itemCountInPage.HasValue)
            {
                requestOptions = new QueryRequestOptions()
                {
                    MaxItemCount = itemCountInPage
                };
            }

            FeedIterator<DataEncryptionKeyProperties> dekIterator = queryDefinition != null
                ? dekProvider.DataEncryptionKeyContainer.GetDataEncryptionKeyQueryIterator<DataEncryptionKeyProperties>(
                    queryDefinition,
                    requestOptions: requestOptions)
                : dekProvider.DataEncryptionKeyContainer.GetDataEncryptionKeyQueryIterator<DataEncryptionKeyProperties>(
                    query,
                    requestOptions: requestOptions);

            Assert.IsTrue(dekIterator.HasMoreResults);

            List<string> readDekIds = new();
            while (remainingItemCount > 0)
            {
                FeedResponse<DataEncryptionKeyProperties> page = await dekIterator.ReadNextAsync();
                if (itemCountInPage.HasValue)
                {
                    // last page
                    if (remainingItemCount < itemCountInPage.Value)
                    {
                        Assert.AreEqual(remainingItemCount, page.Count);
                    }
                    else
                    {
                        Assert.AreEqual(itemCountInPage.Value, page.Count);
                    }
                }
                else
                {
                    Assert.AreEqual(expectedDekIds.Count, page.Count);
                }

                remainingItemCount -= page.Count;
                if (isExpectedDeksCompleteSetForRequest)
                {
                    Assert.AreEqual(remainingItemCount > 0, dekIterator.HasMoreResults);
                }

                foreach (DataEncryptionKeyProperties dek in page.Resource)
                {
                    readDekIds.Add(dek.Id);
                }
            }

            if (isResultOrderExpected)
            {
                Assert.IsTrue(expectedDekIds.SequenceEqual(readDekIds));
            }
            else
            {
                Assert.IsTrue(expectedDekIds.ToHashSet().SetEquals(readDekIds));
            }
        }


        private static async Task<ItemResponse<TestDoc>> UpsertItemAsync(
            Container container,
            TestDoc testDoc,
            string dekId,
            List<string> pathsToEncrypt,
            HttpStatusCode expectedStatusCode)
        {
            ItemResponse<TestDoc> upsertResponse = await container.UpsertItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, pathsToEncrypt));
            Assert.AreEqual(expectedStatusCode, upsertResponse.StatusCode);
            VerifyExpectedDocResponse(testDoc, upsertResponse.Resource);
            return upsertResponse;
        }

        private static async Task<ItemResponse<TestDoc>> CreateItemAsync(
            Container container,
            string dekId,
            List<string> pathsToEncrypt,
            string partitionKey = null,
            bool legacyAlgo = false)
        {
            TestDoc testDoc = TestDoc.Create(partitionKey);
            ItemResponse<TestDoc> createResponse = await container.CreateItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, pathsToEncrypt, legacyAlgo: legacyAlgo));
            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
            VerifyExpectedDocResponse(testDoc, createResponse.Resource);
            return createResponse;
        }

        private static async Task<ItemResponse<TestDoc>> ReplaceItemAsync(
            Container encryptedContainer,
            TestDoc testDoc,
            string dekId,
            List<string> pathsToEncrypt,
            string etag = null)
        {
            ItemResponse<TestDoc> replaceResponse = await encryptedContainer.ReplaceItemAsync(
                testDoc,
                testDoc.Id,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, pathsToEncrypt, etag));

            Assert.AreEqual(HttpStatusCode.OK, replaceResponse.StatusCode);

            VerifyExpectedDocResponse(testDoc, replaceResponse.Resource);

            return replaceResponse;
        }

        private static async Task<ItemResponse<TestDoc>> DeleteItemAsync(
            Container encryptedContainer,
            TestDoc testDoc)
        {
            ItemResponse<TestDoc> deleteResponse = await encryptedContainer.DeleteItemAsync<TestDoc>(
                testDoc.Id,
                new PartitionKey(testDoc.PK));

            Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode);
            Assert.IsNull(deleteResponse.Resource);
            return deleteResponse;
        }

        private static CosmosClient CreateCacheTestClient(bool useGateway, RequestHandler observer)
        {
            return TestCommon.CreateCosmosClient(builder =>
            {
                if (useGateway)
                {
                    builder.WithConnectionModeGateway();
                }
                else
                {
                    builder.WithConnectionModeDirect();
                }

                builder.AddCustomHandlers(observer);
            });
        }

        private static Mock<IDistributedCache> CreateDistributedCache()
        {
            Mock<IDistributedCache> cache = new Mock<IDistributedCache>(MockBehavior.Strict);
            cache.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((byte[])null);
            cache.Setup(value => value.SetAsync(
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<DistributedCacheEntryOptions>(),
                It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            return cache;
        }

        private static CosmosDataEncryptionKeyProvider CreateCacheTestProvider(CosmosClient testClient, IDistributedCache cache, string keyPrefix)
        {
            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                new TestEncryptionKeyStoreProvider(),
                new DekCacheOptions
                {
                    DistributedCache = new DistributedCacheOptions
                    {
                        Cache = cache,
                        KeyPrefix = keyPrefix,
                    },
                });
            provider.Initialize(testClient.GetContainer(database.Id, keyContainer.Id));
            return provider;
        }

        private sealed class KeyReadObserver : RequestHandler
        {
            private readonly string keyPath;
            private int keyReadCount;

            public KeyReadObserver(string keyId)
            {
                this.keyPath = $"dbs/{database.Id}/colls/{keyContainer.Id}/docs/{keyId}";
            }

            public int KeyReadCount => Volatile.Read(ref this.keyReadCount);

            public override Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get
                    && request.RequestUri.OriginalString.EndsWith(this.keyPath, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref this.keyReadCount);
                }

                return base.SendAsync(request, cancellationToken);
            }
        }

        private static EncryptionItemRequestOptions GetRequestOptions(
            string dekId,
            List<string> pathsToEncrypt,
            string ifMatchEtag = null,
            bool legacyAlgo = false)
        {
            if (!legacyAlgo)
            {
                return new EncryptionItemRequestOptions
                {
                    EncryptionOptions = GetEncryptionOptions(dekId, pathsToEncrypt),
                    IfMatchEtag = ifMatchEtag
                };
            }
            else
            {
                return new EncryptionItemRequestOptions
                {
                    EncryptionOptions = GetLegacyEncryptionOptions(dekId, pathsToEncrypt),
                    IfMatchEtag = ifMatchEtag
                };
            }
        }

        private static EncryptionTransactionalBatchItemRequestOptions GetBatchItemRequestOptions(
            string dekId,
            List<string> pathsToEncrypt,
            string ifMatchEtag = null)
        {
            return new EncryptionTransactionalBatchItemRequestOptions
            {
                EncryptionOptions = GetEncryptionOptions(dekId, pathsToEncrypt),
                IfMatchEtag = ifMatchEtag
            };
        }

        private static EncryptionOptions GetEncryptionOptions(
            string dekId,
            List<string> pathsToEncrypt)
        {
            return new EncryptionOptions()
            {
                DataEncryptionKeyId = dekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                PathsToEncrypt = pathsToEncrypt
            };
        }

        private static async Task ValidateDecryptableItem(
            DecryptableItem decryptableItem,
            TestDoc testDoc,
            string dekId = null,
            List<string> pathsEncrypted = null,
            bool isDocDecrypted = true)
        {
            (TestDoc readDoc, DecryptionContext decryptionContext) = await decryptableItem.GetItemAsync<TestDoc>();
            VerifyExpectedDocResponse(testDoc, readDoc);

            if (isDocDecrypted && testDoc.Sensitive_StringFormat != null)
            {
                ValidateDecryptionContext(decryptionContext, dekId, pathsEncrypted);
            }
            else
            {
                Assert.IsNull(decryptionContext);
            }
        }

        private static void ValidateDecryptionContext(
            DecryptionContext decryptionContext,
            string dekId = null,
            List<string> pathsEncrypted = null)
        {
            Assert.IsNotNull(decryptionContext.DecryptionInfoList);
            Assert.AreEqual(1, decryptionContext.DecryptionInfoList.Count);
            DecryptionInfo decryptionInfo = decryptionContext.DecryptionInfoList[0];
            Assert.AreEqual(dekId ?? MdeCustomEncryptionTests.dekId, decryptionInfo.DataEncryptionKeyId);

            pathsEncrypted ??= TestDoc.PathsToEncrypt;

            Assert.AreEqual(pathsEncrypted.Count, decryptionInfo.PathsDecrypted.Count);
            Assert.IsFalse(pathsEncrypted.Exists(path => !decryptionInfo.PathsDecrypted.Contains(path)));
        }


        private static async Task VerifyItemByReadStreamAsync(Container container, TestDoc testDoc, ItemRequestOptions requestOptions = null, bool compareEncryptedProperty = true)
        {
            ResponseMessage readResponseMessage = await container.ReadItemStreamAsync(testDoc.Id, new PartitionKey(testDoc.PK), requestOptions);
            Assert.AreEqual(HttpStatusCode.OK, readResponseMessage.StatusCode);
            Assert.IsNotNull(readResponseMessage.Content);
            TestDoc readDoc = TestCommon.FromStream<TestDoc>(readResponseMessage.Content);
            if (compareEncryptedProperty)
            {
                VerifyExpectedDocResponse(testDoc, readDoc);
            }
            else
            {
                testDoc.EqualsExceptEncryptedProperty(readDoc);
            }
        }

        private static async Task VerifyItemByReadAsync(Container container, TestDoc testDoc, ItemRequestOptions requestOptions = null, string dekId = null, bool isDocDecrypted = true, bool compareEncryptedProperty = true)
        {
            ItemResponse<TestDoc> readResponse = await container.ReadItemAsync<TestDoc>(testDoc.Id, new PartitionKey(testDoc.PK), requestOptions);
            Assert.AreEqual(HttpStatusCode.OK, readResponse.StatusCode);
            if (compareEncryptedProperty)
            {
                VerifyExpectedDocResponse(testDoc, readResponse.Resource);
            }
            else
            {
                testDoc.EqualsExceptEncryptedProperty(readResponse.Resource);
            }

            // ignore for reads via regular container..
            if (container == encryptionContainer)
            {
                ItemResponse<DecryptableItem> readResponseDecryptableItem = await container.ReadItemAsync<DecryptableItem>(testDoc.Id, new PartitionKey(testDoc.PK), requestOptions);
                Assert.AreEqual(HttpStatusCode.OK, readResponse.StatusCode);
                await ValidateDecryptableItem(readResponseDecryptableItem.Resource, testDoc, dekId, isDocDecrypted: isDocDecrypted);
            }
        }

        private static async Task<DataEncryptionKeyProperties> CreateDekAsync(CosmosDataEncryptionKeyProvider dekProvider, string dekId, string algorithm = null)
        {
            ItemResponse<DataEncryptionKeyProperties> dekResponse = await dekProvider.DataEncryptionKeyContainer.CreateDataEncryptionKeyAsync(
                dekId,
                algorithm ?? CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                metadata1);

            Assert.AreEqual(HttpStatusCode.Created, dekResponse.StatusCode);

            return VerifyDekResponse(dekResponse,
                dekId);
        }


        private static DataEncryptionKeyProperties VerifyDekResponse(
            ItemResponse<DataEncryptionKeyProperties> dekResponse,
            string dekId)
        {
            Assert.IsTrue(dekResponse.RequestCharge > 0);
            Assert.IsNotNull(dekResponse.ETag);

            DataEncryptionKeyProperties dekProperties = dekResponse.Resource;
            Assert.IsNotNull(dekProperties);
            Assert.AreEqual(dekResponse.ETag, dekProperties.ETag);
            Assert.AreEqual(dekId, dekProperties.Id);
            Assert.IsNotNull(dekProperties.SelfLink);
            Assert.IsNotNull(dekProperties.CreatedTime);
            Assert.IsNotNull(dekProperties.LastModified);

            return dekProperties;
        }

        private static async Task PerformForbiddenOperationAsync(Func<Task> func, string operationName)
        {
            try
            {
                await func();
                Assert.Fail($"Expected resource token based client to not be able to perform {operationName}");
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
            }
        }

        private static async Task PerformOperationOnUninitializedDekProviderAsync(Func<Task> func, string operationName)
        {
            try
            {
                await func();
                Assert.Fail($"Expected {operationName} to not work on uninitialized CosmosDataEncryptionKeyProvider.");
            }
            catch (InvalidOperationException ex)
            {
                Assert.IsTrue(ex.Message.Contains("The CosmosDataEncryptionKeyProvider was not initialized."));
            }
        }

        private static void VerifyExpectedDocResponse(TestDoc expectedDoc, TestDoc verifyDoc)
        {
            Assert.AreEqual(expectedDoc.Id, verifyDoc.Id);
            Assert.AreEqual(expectedDoc.Sensitive_StringFormat, verifyDoc.Sensitive_StringFormat);
            if (expectedDoc.Sensitive_ArrayFormat != null)
            {
                Assert.AreEqual(expectedDoc.Sensitive_ArrayFormat[0].Sensitive_ArrayDecimalFormat, verifyDoc.Sensitive_ArrayFormat[0].Sensitive_ArrayDecimalFormat);
                Assert.AreEqual(expectedDoc.Sensitive_ArrayFormat[0].Sensitive_ArrayIntFormat, verifyDoc.Sensitive_ArrayFormat[0].Sensitive_ArrayIntFormat);
                Assert.AreEqual(expectedDoc.Sensitive_NestedObjectFormatL1.Sensitive_IntFormatL1, verifyDoc.Sensitive_NestedObjectFormatL1.Sensitive_IntFormatL1);
                Assert.AreEqual(
                    expectedDoc.Sensitive_NestedObjectFormatL1.Sensitive_NestedObjectFormatL2.Sensitive_IntFormatL2,
                    verifyDoc.Sensitive_NestedObjectFormatL1.Sensitive_NestedObjectFormatL2.Sensitive_IntFormatL2);
            }
            else
            {
                Assert.AreEqual(expectedDoc.Sensitive_ArrayFormat, verifyDoc.Sensitive_ArrayFormat);
                Assert.AreEqual(expectedDoc.Sensitive_NestedObjectFormatL1, verifyDoc.Sensitive_NestedObjectFormatL1);
            }
            Assert.AreEqual(expectedDoc.Sensitive_DateFormat, verifyDoc.Sensitive_DateFormat);
            Assert.AreEqual(expectedDoc.Sensitive_DecimalFormat, verifyDoc.Sensitive_DecimalFormat);
            Assert.AreEqual(expectedDoc.Sensitive_IntFormat, verifyDoc.Sensitive_IntFormat);
            Assert.AreEqual(expectedDoc.Sensitive_FloatFormat, verifyDoc.Sensitive_FloatFormat);
            Assert.AreEqual(expectedDoc.Sensitive_BoolFormat, verifyDoc.Sensitive_BoolFormat);
            Assert.AreEqual(expectedDoc.NonSensitive, verifyDoc.NonSensitive);
        }

        public class TestDoc
        {
            public static List<string> PathsToEncrypt { get; } =
                new List<string>() {
                    "/Sensitive_StringFormat",
                    "/Sensitive_ArrayFormat",
                    "/Sensitive_DecimalFormat",
                    "/Sensitive_IntFormat",
                    "/Sensitive_DateFormat",
                    "/Sensitive_BoolFormat",
                    "/Sensitive_FloatFormat",
                    "/Sensitive_NestedObjectFormatL1"
                };

            [JsonProperty("id")]
            public string Id { get; set; }

            public string PK { get; set; }

            public string NonSensitive { get; set; }

            public string Sensitive_StringFormat { get; set; }

            public DateTime Sensitive_DateFormat { get; set; }

            public decimal Sensitive_DecimalFormat { get; set; }

            public bool Sensitive_BoolFormat { get; set; }

            public int Sensitive_IntFormat { get; set; }

            public float Sensitive_FloatFormat { get; set; }

            public Sensitive_ArrayData[] Sensitive_ArrayFormat { get; set; }

            public Sensitive_NestedObjectL1 Sensitive_NestedObjectFormatL1 { get; set; }

            public TestDoc()
            {
            }

            public class Sensitive_ArrayData
            {
                public int Sensitive_ArrayIntFormat { get; set; }
                public decimal Sensitive_ArrayDecimalFormat { get; set; }
            }

            public class Sensitive_NestedObjectL1
            {
                public int Sensitive_IntFormatL1 { get; set; }
                public Sensitive_NestedObjectL2 Sensitive_NestedObjectFormatL2 { get; set; }
            }

            public class Sensitive_NestedObjectL2
            {
                public int Sensitive_IntFormatL2 { get; set; }
            }

            public TestDoc(TestDoc other)
            {
                this.Id = other.Id;
                this.PK = other.PK;
                this.NonSensitive = other.NonSensitive;
                this.Sensitive_StringFormat = other.Sensitive_StringFormat;
                this.Sensitive_DateFormat = other.Sensitive_DateFormat;
                this.Sensitive_DecimalFormat = other.Sensitive_DecimalFormat;
                this.Sensitive_IntFormat = other.Sensitive_IntFormat;
                this.Sensitive_ArrayFormat = other.Sensitive_ArrayFormat;
                this.Sensitive_BoolFormat = other.Sensitive_BoolFormat;
                this.Sensitive_FloatFormat = other.Sensitive_FloatFormat;
                this.Sensitive_NestedObjectFormatL1 = other.Sensitive_NestedObjectFormatL1;
            }

            public override bool Equals(object obj)
            {
                return obj is TestDoc doc
                       && this.Id == doc.Id
                       && this.PK == doc.PK
                       && this.NonSensitive == doc.NonSensitive
                       && this.Sensitive_StringFormat == doc.Sensitive_StringFormat
                       && this.Sensitive_DateFormat == doc.Sensitive_DateFormat
                       && this.Sensitive_DecimalFormat == doc.Sensitive_DecimalFormat
                       && this.Sensitive_IntFormat == doc.Sensitive_IntFormat
                       && this.Sensitive_ArrayFormat == doc.Sensitive_ArrayFormat
                       && this.Sensitive_BoolFormat == doc.Sensitive_BoolFormat
                       && this.Sensitive_FloatFormat == doc.Sensitive_FloatFormat
                       && this.Sensitive_NestedObjectFormatL1 == doc.Sensitive_NestedObjectFormatL1;
            }

            public bool EqualsExceptEncryptedProperty(object obj)
            {
                return obj is TestDoc doc
                       && this.Id == doc.Id
                       && this.PK == doc.PK
                       && this.NonSensitive == doc.NonSensitive
                       && this.Sensitive_StringFormat != doc.Sensitive_StringFormat;
            }

            public override int GetHashCode()
            {
                int hashCode = 1652434776;
                hashCode = (hashCode * -1521134295) + EqualityComparer<string>.Default.GetHashCode(this.Id);
                hashCode = (hashCode * -1521134295) + EqualityComparer<string>.Default.GetHashCode(this.PK);
                hashCode = (hashCode * -1521134295) + EqualityComparer<string>.Default.GetHashCode(this.NonSensitive);
                hashCode = (hashCode * -1521134295) + EqualityComparer<string>.Default.GetHashCode(this.Sensitive_StringFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<DateTime>.Default.GetHashCode(this.Sensitive_DateFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<decimal>.Default.GetHashCode(this.Sensitive_DecimalFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<int>.Default.GetHashCode(this.Sensitive_IntFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<Array>.Default.GetHashCode(this.Sensitive_ArrayFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<bool>.Default.GetHashCode(this.Sensitive_BoolFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<float>.Default.GetHashCode(this.Sensitive_FloatFormat);
                hashCode = (hashCode * -1521134295) + EqualityComparer<object>.Default.GetHashCode(this.Sensitive_NestedObjectFormatL1);
                return hashCode;
            }

            public static TestDoc Create(string partitionKey = null)
            {
                return new TestDoc()
                {
                    Id = Guid.NewGuid().ToString(),
                    PK = partitionKey ?? Guid.NewGuid().ToString(),
                    NonSensitive = Guid.NewGuid().ToString(),
                    Sensitive_StringFormat = Guid.NewGuid().ToString(),
                    Sensitive_DateFormat = new DateTime(1987, 12, 25),
                    Sensitive_DecimalFormat = 472.3108m,
                    Sensitive_IntFormat = 1965,
                    Sensitive_BoolFormat = true,
                    Sensitive_FloatFormat = 8923.124f,
                    Sensitive_ArrayFormat = new Sensitive_ArrayData[]
                    {
                        new() {
                            Sensitive_ArrayIntFormat = 1999,
                            Sensitive_ArrayDecimalFormat = 472.3199m
                        }
                    },
                    Sensitive_NestedObjectFormatL1 = new Sensitive_NestedObjectL1()
                    {
                        Sensitive_IntFormatL1 = 1999,
                        Sensitive_NestedObjectFormatL2 = new Sensitive_NestedObjectL2()
                        {
                            Sensitive_IntFormatL2 = 2000,
                        }
                    }
                };
            }

            public Stream ToStream()
            {
                return TestCommon.ToStream(this);
            }
        }

        private class TestEncryptionKeyStoreProvider : EncryptionKeyStoreProvider
        {
            readonly Dictionary<string, int> keyinfo = new()
            {
                {masterKeyUri1.ToString(), 1},
                {masterKeyUri2.ToString(), 2},
            };

            public Dictionary<string, int> WrapKeyCallsCount { get; set; }
            public Dictionary<string, int> UnWrapKeyCallsCount { get; set; }

            public TestEncryptionKeyStoreProvider()
            {
                this.WrapKeyCallsCount = new Dictionary<string, int>();
                this.UnWrapKeyCallsCount = new Dictionary<string, int>();
            }

            public override string ProviderName => "TESTKEYSTORE_VAULT";

            public override byte[] UnwrapKey(string masterKeyPath, KeyEncryptionKeyAlgorithm encryptionAlgorithm, byte[] encryptedKey)
            {
                if (!this.UnWrapKeyCallsCount.ContainsKey(masterKeyPath))
                {
                    this.UnWrapKeyCallsCount[masterKeyPath] = 1;
                }
                else
                {
                    this.UnWrapKeyCallsCount[masterKeyPath]++;
                }

                this.keyinfo.TryGetValue(masterKeyPath, out int moveBy);
                byte[] plainkey = encryptedKey.Select(b => (byte)(b - moveBy)).ToArray();
                return plainkey;
            }

            public override byte[] WrapKey(string masterKeyPath, KeyEncryptionKeyAlgorithm encryptionAlgorithm, byte[] key)
            {
                if (!this.WrapKeyCallsCount.ContainsKey(masterKeyPath))
                {
                    this.WrapKeyCallsCount[masterKeyPath] = 1;
                }
                else
                {
                    this.WrapKeyCallsCount[masterKeyPath]++;
                }

                this.keyinfo.TryGetValue(masterKeyPath, out int moveBy);
                byte[] encryptedkey = key.Select(b => (byte)(b + moveBy)).ToArray();
                return encryptedkey;
            }

            public override byte[] Sign(string masterKeyPath, bool allowEnclaveComputations)
            {
                byte[] rawKey = new byte[32];
                SecurityUtility.GenerateRandomBytes(rawKey);
                return rawKey;
            }

            public override bool Verify(string masterKeyPath, bool allowEnclaveComputations, byte[] signature)
            {
                return true;
            }
        }

        // This class is same as CosmosEncryptor but copied so as to induce decryption failure easily for testing.
        private class TestEncryptor : Encryptor
        {
            public DataEncryptionKeyProvider DataEncryptionKeyProvider { get; }
            public bool FailDecryption { get; set; }

            private readonly CosmosEncryptor encryptor;

            public TestEncryptor(DataEncryptionKeyProvider dataEncryptionKeyProvider)
            {
                this.encryptor = new CosmosEncryptor(dataEncryptionKeyProvider);
                this.FailDecryption = false;
            }

            private void ThrowIfFail(string dataEncryptionKeyId)
            {
                if (this.FailDecryption && dataEncryptionKeyId.Equals("failDek"))
                {
                    throw new InvalidOperationException($"Null {nameof(DataEncryptionKey)} returned.");
                }
            }

            public override async Task<byte[]> DecryptAsync(
                byte[] cipherText,
                string dataEncryptionKeyId,
                string encryptionAlgorithm,
                CancellationToken cancellationToken = default)
            {
                this.ThrowIfFail(dataEncryptionKeyId);
                return await this.encryptor.DecryptAsync(cipherText, dataEncryptionKeyId, encryptionAlgorithm, cancellationToken);
            }

            public override async Task<byte[]> EncryptAsync(
                byte[] plainText,
                string dataEncryptionKeyId,
                string encryptionAlgorithm,
                CancellationToken cancellationToken = default)
            {
                this.ThrowIfFail(dataEncryptionKeyId);
                return await this.encryptor.EncryptAsync(plainText, dataEncryptionKeyId, encryptionAlgorithm, cancellationToken);
            }

            public override async Task<DataEncryptionKey> GetEncryptionKeyAsync(string dataEncryptionKeyId, string encryptionAlgorithm, CancellationToken cancellationToken = default)
            {
                this.ThrowIfFail(dataEncryptionKeyId);
                return await this.encryptor.GetEncryptionKeyAsync(dataEncryptionKeyId, encryptionAlgorithm, cancellationToken);
            }
        }



        #region Legacy
#pragma warning disable CS0618 // Type or member is obsolete
        [TestMethod]
        public async Task EncryptionCreateDekWithDualDekProvider()
        {
            string dekId = "dekWithDualDekProviderNewAlgo";
            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(dualDekProvider, dekId);
            Assert.AreEqual(
                new EncryptionKeyWrapMetadata(name: "metadata1", value: metadata1.Value),
                dekProperties.EncryptionKeyWrapMetadata);

            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestKeyWrapProvider(), new TestEncryptionKeyStoreProvider(), TimeSpan.FromMinutes(30));
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKeyProperties readProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);

            dekId = "dekWithDualDekProviderLegacyAlgo";
            dekProperties = await CreateLegacyDekAsync(dualDekProvider, dekId);
            Assert.AreEqual(
                new EncryptionKeyWrapMetadata(metadata1.Value + metadataUpdateSuffix),
                dekProperties.EncryptionKeyWrapMetadata);

            readProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dekProperties, readProperties);
        }

        [TestMethod]
        public async Task EncryptionCreateDekWithNonMdeAlgorithmFails()
        {
            string dekId = "oldDek";
            TestEncryptionKeyStoreProvider testKeyStoreProvider = new()
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.FromSeconds(3600)
            };

            CosmosDataEncryptionKeyProvider dekProvider = new(testKeyStoreProvider);
            try
            {
                await CreateDekAsync(dekProvider, dekId, CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized);
                Assert.Fail("CreateDataEncryptionKeyAsync should not have succeeded. ");
            }
            catch (InvalidOperationException ex)
            {
                Assert.AreEqual("For use of 'AEAes256CbcHmacSha256Randomized' algorithm, Encryptor or CosmosDataEncryptionKeyProvider needs to be initialized with EncryptionKeyWrapProvider.", ex.Message);
            }
        }

        [TestMethod]
        public async Task EncryptionCreateItemWithIncompatibleWrapProvider()
        {
            Container legacyEncryptionContainer;
            CosmosDataEncryptionKeyProvider legacydekProvider = new(new TestKeyWrapProvider());
            await legacydekProvider.InitializeAsync(database, keyContainer.Id);
            TestEncryptor legacyEncryptor = new(legacydekProvider);
            legacyEncryptionContainer = itemContainer.WithEncryptor(legacyEncryptor);
            TestDoc testDoc = TestDoc.Create(null);

            try
            {
                ItemResponse<TestDoc> createResponse = await legacyEncryptionContainer.CreateItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, TestDoc.PathsToEncrypt, legacyAlgo: true));
                Assert.Fail("CreateItemAsync should not have succeeded. ");
            }
            catch (InvalidOperationException ex)
            {
                Assert.AreEqual("For use of 'MdeAeadAes256CbcHmac256Randomized' algorithm based DEK, Encryptor or CosmosDataEncryptionKeyProvider needs to be initialized with EncryptionKeyStoreProvider.", ex.Message);
            }
        }

        [TestMethod]
        public async Task EncryptionCreateItemUsingLegacyAlgoWithMdeDek()
        {
            TestDoc testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt, legacyAlgo: true);
            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: dekId);
        }

        [TestMethod]
        public async Task EncryptionCreateItemUsingMDEAlgoWithLegacyDek()
        {
            CosmosDataEncryptionKeyProvider legacydekProvider = new(new TestKeyWrapProvider());
            await legacydekProvider.InitializeAsync(database, keyContainer.Id);

            TestDoc testDoc = TestDoc.Create(null);

            ItemResponse<TestDoc> createResponse = await encryptionContainer.CreateItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(legacydekId, TestDoc.PathsToEncrypt, legacyAlgo: false));

            VerifyExpectedDocResponse(testDoc, createResponse);

            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: legacydekId);
        }


        [TestMethod]
        public async Task EncryptionRewrapLegacyDekToMdeWrap()
        {
            string dekId = "rewrapLegacyAlgoDektoMdeAlgoDek";
            DataEncryptionKeyProperties dataEncryptionKeyProperties;

            dataEncryptionKeyProperties = await CreateLegacyDekAsync(dualDekProvider, dekId);

            Assert.AreEqual(
                metadata1.Value + metadataUpdateSuffix,
                dataEncryptionKeyProperties.EncryptionKeyWrapMetadata.Value);

            Assert.AreEqual(CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized, dataEncryptionKeyProperties.EncryptionAlgorithm);

            // use it to create item with Legacy Algo
            TestDoc testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt, legacyAlgo: true);

            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: dekId);

            // validate key with new Algo
            testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: dekId);

            ItemResponse<DataEncryptionKeyProperties> dekResponse = await MdeCustomEncryptionTests.dekProvider.DataEncryptionKeyContainer.RewrapDataEncryptionKeyAsync(
                dekId,
                metadata2,
                CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized);

            Assert.AreEqual(HttpStatusCode.OK, dekResponse.StatusCode);

            dataEncryptionKeyProperties = VerifyDekResponse(
                dekResponse,
                dekId);

            Assert.AreEqual(CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized, dataEncryptionKeyProperties.EncryptionAlgorithm);

            Assert.AreEqual(
                metadata2,
                dataEncryptionKeyProperties.EncryptionKeyWrapMetadata);

            // Use different DEK provider to avoid (unintentional) cache impact
            CosmosDataEncryptionKeyProvider dekProvider = new(new TestEncryptionKeyStoreProvider());
            await dekProvider.InitializeAsync(database, keyContainer.Id);
            DataEncryptionKeyProperties readProperties = await dekProvider.DataEncryptionKeyContainer.ReadDataEncryptionKeyAsync(dekId);
            Assert.AreEqual(dataEncryptionKeyProperties, readProperties);

            // validate key
            testDoc = await CreateItemAsync(encryptionContainer, dekId, TestDoc.PathsToEncrypt);

            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: dekId);

            // rewrap from Mde Algo to  Legacy algo should fail
            dekId = "rewrapMdeAlgoDekToLegacyAlgoDek";

            DataEncryptionKeyProperties dekProperties = await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, dekId);
            Assert.AreEqual(
                metadata1,
                dekProperties.EncryptionKeyWrapMetadata);

            try
            {
                await MdeCustomEncryptionTests.dekProvider.DataEncryptionKeyContainer.RewrapDataEncryptionKeyAsync(
                    dekId,
                    metadata2,
                    CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized);

                Assert.Fail("RewrapDataEncryptionKeyAsync should not have succeeded. ");
            }
            catch (InvalidOperationException ex)
            {
                Assert.AreEqual("Rewrap operation with EncryptionAlgorithm 'AEAes256CbcHmacSha256Randomized' is not supported on Data Encryption Keys which are configured with 'MdeAeadAes256CbcHmac256Randomized'. ", ex.Message);
            }

            // rewrap Mde to Mde with Option

            // rewrap from Mde Algo to  Legacy algo should fail
            dekId = "rewrapMdeAlgoDekToMdeAlgoDek";

            dekProperties = await CreateDekAsync(MdeCustomEncryptionTests.dekProvider, dekId);
            Assert.AreEqual(
                metadata1,
                dekProperties.EncryptionKeyWrapMetadata);

            dekResponse = await MdeCustomEncryptionTests.dekProvider.DataEncryptionKeyContainer.RewrapDataEncryptionKeyAsync(
               dekId,
               metadata2,
               CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized);

            Assert.AreEqual(HttpStatusCode.OK, dekResponse.StatusCode);

            dataEncryptionKeyProperties = VerifyDekResponse(
                dekResponse,
                dekId);

            Assert.AreEqual(CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized, dataEncryptionKeyProperties.EncryptionAlgorithm);

            Assert.AreEqual(
                metadata2,
                dataEncryptionKeyProperties.EncryptionKeyWrapMetadata);
        }


        [TestMethod]
        public async Task ReadLegacyEncryptedDataWithMdeProcessor()
        {
            // Setup the Container with a Dual Wrap Provider Container.
            encryptionContainer = itemContainer.WithEncryptor(encryptorWithDualWrapProvider);

            TestDoc testDoc = await CreateItemAsyncUsingLegacyAlgorithm(encryptionContainer, legacydekId, TestDoc.PathsToEncrypt);

            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: legacydekId);

            await VerifyItemByReadStreamAsync(encryptionContainer, testDoc);

            TestDoc expectedDoc = new(testDoc);

#if SDKPROJECTREF
            // FIXME Remove the above once the binary encoding issue is fixed.
            // Read feed (null query)
            await MdeCustomEncryptionTests.ValidateQueryResultsAsync(
                MdeCustomEncryptionTests.encryptionContainer,
                query: null,
                expectedDoc,
                legacyAlgo: true);
#endif

            await ValidateQueryResultsAsync(
                encryptionContainer,
                "SELECT * FROM c",
                expectedDoc,
                legacyAlgo: true);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                string.Format(
                    "SELECT * FROM c where c.PK = '{0}' and c.id = '{1}' and c.NonSensitive = '{2}'",
                    expectedDoc.PK,
                    expectedDoc.Id,
                    expectedDoc.NonSensitive),
                expectedDoc,
                legacyAlgo: true);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                string.Format("SELECT * FROM c where c.Sensitive_IntFormat = '{0}'", testDoc.Sensitive_StringFormat),
                expectedDoc: null,
                legacyAlgo: true);

            await ValidateQueryResultsAsync(
                encryptionContainer,
                queryDefinition: new QueryDefinition(
                    "select * from c where c.id = @theId and c.PK = @thePK")
                         .WithParameter("@theId", expectedDoc.Id)
                         .WithParameter("@thePK", expectedDoc.PK),
                expectedDoc: expectedDoc,
                legacyAlgo: true);

            expectedDoc.Sensitive_NestedObjectFormatL1 = null;
            expectedDoc.Sensitive_ArrayFormat = null;
            expectedDoc.Sensitive_DecimalFormat = 0;
            expectedDoc.Sensitive_IntFormat = 0;
            expectedDoc.Sensitive_FloatFormat = 0;
            expectedDoc.Sensitive_BoolFormat = false;
            expectedDoc.Sensitive_StringFormat = null;
            expectedDoc.Sensitive_DateFormat = new DateTime();

            await ValidateQueryResultsAsync(
                encryptionContainer,
                "SELECT c.id, c.PK, c.NonSensitive FROM c",
                expectedDoc);

            // create Items with New Algorithm
            await this.EncryptionCreateItem();

            // read back Data Items encrypted with Old Algorithm
            await VerifyItemByReadAsync(encryptionContainer, testDoc, dekId: legacydekId);

            await VerifyItemByReadStreamAsync(encryptionContainer, testDoc);

            // Create and read back Data Items encrypted with Old Algorithm
            TestDoc testDoc2 = await CreateItemAsyncUsingLegacyAlgorithm(encryptionContainer, legacydekId, TestDoc.PathsToEncrypt);

            await VerifyItemByReadAsync(encryptionContainer, testDoc2, dekId: legacydekId);

            await VerifyItemByReadStreamAsync(encryptionContainer, testDoc2);

            // create Items with New Algorithm
            await this.EncryptionCreateItem();

            // read back Data Items encrypted with Old Algorithm
            await VerifyItemByReadAsync(encryptionContainer, testDoc2, dekId: legacydekId);

            await VerifyItemByReadStreamAsync(encryptionContainer, testDoc2);

            // Reset the Container for Other Tests to be carried on regular Encryptor with Single Dek Provider.
            encryptionContainer = itemContainer.WithEncryptor(encryptor);
        }


        private static async Task<ItemResponse<TestDoc>> CreateItemAsyncUsingLegacyAlgorithm(
           Container container,
           string dekId,
           List<string> pathsToEncrypt,
           string partitionKey = null)
        {
            TestDoc testDoc = TestDoc.Create(partitionKey);
            ItemResponse<TestDoc> createResponse = await container.CreateItemAsync(
                testDoc,
                new PartitionKey(testDoc.PK),
                GetRequestOptions(dekId, pathsToEncrypt, legacyAlgo: true));
            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);

            VerifyExpectedDocResponse(testDoc, createResponse.Resource);

            return createResponse;
        }

        private static async Task LegacyClassInitializeAsync()
        {
            MdeCustomEncryptionTests.testKeyStoreProvider.DataEncryptionKeyCacheTimeToLive = TimeSpan.FromSeconds(3600);

            dekProvider = new CosmosDataEncryptionKeyProvider(new TestKeyWrapProvider(), MdeCustomEncryptionTests.testKeyStoreProvider);
            legacytestKeyWrapProvider = new TestKeyWrapProvider();

            TestEncryptionKeyStoreProvider testKeyStoreProvider = new()
            {
                DataEncryptionKeyCacheTimeToLive = TimeSpan.Zero
            };
            dualDekProvider = new CosmosDataEncryptionKeyProvider(legacytestKeyWrapProvider, testKeyStoreProvider);
            await dualDekProvider.InitializeAsync(database, keyContainer.Id);

            _ = await CreateLegacyDekAsync(MdeCustomEncryptionTests.dualDekProvider, MdeCustomEncryptionTests.legacydekId);
            encryptorWithDualWrapProvider = new TestEncryptor(dualDekProvider);
        }

        private static EncryptionOptions GetLegacyEncryptionOptions(
            string dekId,
            List<string> pathsToEncrypt)
        {
            return new EncryptionOptions()
            {
                DataEncryptionKeyId = dekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                PathsToEncrypt = pathsToEncrypt
            };
        }

        private static async Task<DataEncryptionKeyProperties> CreateLegacyDekAsync(CosmosDataEncryptionKeyProvider dekProvider, string dekId, string algorithm = null)
        {
            ItemResponse<DataEncryptionKeyProperties> dekResponse = await dekProvider.DataEncryptionKeyContainer.CreateDataEncryptionKeyAsync(
                dekId,
                algorithm ?? CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                metadata1);

            Assert.AreEqual(HttpStatusCode.Created, dekResponse.StatusCode);

            return VerifyDekResponse(dekResponse,
                dekId);
        }


        private class TestKeyWrapProvider : EncryptionKeyWrapProvider
        {
            public Dictionary<string, int> WrapKeyCallsCount { get; private set; }

            public TestKeyWrapProvider()
            {
                this.WrapKeyCallsCount = new Dictionary<string, int>();
            }

            public override Task<EncryptionKeyUnwrapResult> UnwrapKeyAsync(byte[] wrappedKey, EncryptionKeyWrapMetadata metadata, CancellationToken cancellationToken)
            {
                int moveBy = metadata.Value == metadata1.Value + metadataUpdateSuffix ? 1 : 2;
                return Task.FromResult(new EncryptionKeyUnwrapResult(wrappedKey.Select(b => (byte)(b - moveBy)).ToArray(), cacheTTL));
            }

            public override Task<EncryptionKeyWrapResult> WrapKeyAsync(byte[] key, EncryptionKeyWrapMetadata metadata, CancellationToken cancellationToken)
            {
                if (!this.WrapKeyCallsCount.ContainsKey(metadata.Value))
                {
                    this.WrapKeyCallsCount[metadata.Value] = 1;
                }
                else
                {
                    this.WrapKeyCallsCount[metadata.Value]++;
                }

                EncryptionKeyWrapMetadata responseMetadata = new(metadata.Value + metadataUpdateSuffix);
                int moveBy = metadata.Value == metadata1.Value ? 1 : 2;
                return Task.FromResult(new EncryptionKeyWrapResult(key.Select(b => (byte)(b + moveBy)).ToArray(), responseMetadata));
            }
        }

#pragma warning restore CS0618 // Type or member is obsolete
        #endregion
    }
}
