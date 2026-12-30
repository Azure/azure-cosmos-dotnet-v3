//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Azure.Cosmos.Encryption.Custom.Tests;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json.Linq;
    using TestDoc = TestCommon.TestDoc;

    [TestClass]
    public class EncryptionIntegrityPolicyContainerTests
    {
        private const string DekId = "dekId";

        private static TestEncryptorFactory.MdeConcreteEncryptor encryptor;
        private static JObject legacyDoc;
        private static JObject authenticatedDoc;

        private Mock<Container> innerContainer;
        private EncryptionContainer container;

        [ClassInitialize]
        public static async Task ClassInitialize(TestContext testContext)
        {
            _ = testContext;
            encryptor = TestEncryptorFactory.CreateMde(DekId);
            legacyDoc = await EncryptAsync(useAuthenticatedTypeMarkers: false);
            authenticatedDoc = await EncryptAsync(useAuthenticatedTypeMarkers: true);
        }

        [TestInitialize]
        public void TestInitialize()
        {
            Mock<CosmosClient> client = new ();
            client.SetupGet(c => c.ClientOptions).Returns(new CosmosClientOptions { Serializer = new NewtonsoftSerializer() });
            client.SetupGet(c => c.ResponseFactory).Returns(new Mock<CosmosResponseFactory>().Object);

            Mock<Database> database = new ();
            database.SetupGet(d => d.Client).Returns(client.Object);

            this.innerContainer = new Mock<Container>();
            this.innerContainer.SetupGet(c => c.Database).Returns(database.Object);
            this.container = new EncryptionContainer(this.innerContainer.Object, encryptor.Object);
        }

        public static IEnumerable<object[]> Processors()
        {
            yield return new object[] { (int)JsonProcessor.Newtonsoft };
#if NET8_0_OR_GREATER
            yield return new object[] { (int)JsonProcessor.Stream };
#endif
        }

        [TestMethod]
        public void RequireAuthenticatedTypeMarkers_ReturnsNewContainer()
        {
            Container required = this.container.RequireAuthenticatedTypeMarkers();

            Assert.AreNotSame(this.container, required);
            Assert.AreSame(EncryptionIntegrityPolicy.Default, this.container.IntegrityPolicy);
            Assert.IsTrue(((EncryptionContainer)required).IntegrityPolicy.RequiresAuthenticatedTypeMarkers);
            Assert.AreSame(this.container.Encryptor, ((EncryptionContainer)required).Encryptor);
            Assert.AreEqual(this.container.DefaultJsonProcessor, ((EncryptionContainer)required).DefaultJsonProcessor);

            EncryptionContainer withPaths = (EncryptionContainer)this.container.RequireAuthenticatedTypeMarkers(new[] { "/SensitiveStr" });
            CollectionAssert.AreEqual(new[] { "/SensitiveStr" }, withPaths.IntegrityPolicy.RequiredEncryptedPaths.ToArray());
            Assert.ThrowsException<ArgumentException>(() => this.container.RequireAuthenticatedTypeMarkers(new[] { "/a/b" }));
        }

        [TestMethod]
        [DynamicData(nameof(Processors), DynamicDataSourceType.Method)]
        public async Task QueryStreamIterator_RequiredRejectsLegacyDocument(int processor)
        {
            QueryRequestOptions options = new () { Properties = PropertyBag((JsonProcessor)processor) };
            this.innerContainer
                .Setup(c => c.GetItemQueryStreamIterator(It.IsAny<QueryDefinition>(), null, options))
                .Returns(() => FeedOf(legacyDoc));

            await AssertDefaultAcceptsRequiredRejectsAsync(c => c.GetItemQueryStreamIterator(new QueryDefinition("SELECT * FROM c"), null, options).ReadNextAsync());
        }

        [TestMethod]
        [DynamicData(nameof(Processors), DynamicDataSourceType.Method)]
        public async Task ChangeFeedStreamIterator_RequiredRejectsLegacyDocument(int processor)
        {
            ChangeFeedRequestOptions options = new () { Properties = PropertyBag((JsonProcessor)processor) };
            this.innerContainer
                .Setup(c => c.GetChangeFeedStreamIterator(It.IsAny<ChangeFeedStartFrom>(), It.IsAny<ChangeFeedMode>(), options))
                .Returns(() => FeedOf(legacyDoc));

            await AssertDefaultAcceptsRequiredRejectsAsync(c => c.GetChangeFeedStreamIterator(ChangeFeedStartFrom.Beginning(), ChangeFeedMode.LatestVersion, options).ReadNextAsync());
        }

        [TestMethod]
        [DynamicData(nameof(Processors), DynamicDataSourceType.Method)]
        public async Task ReadManyItemsStream_RequiredRejectsLegacyDocument(int processor)
        {
            ReadManyRequestOptions options = new () { Properties = PropertyBag((JsonProcessor)processor) };
            this.innerContainer
                .Setup(c => c.ReadManyItemsStreamAsync(It.IsAny<IReadOnlyList<(string, PartitionKey)>>(), options, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Ok(FeedPayload(legacyDoc)));

            await AssertDefaultAcceptsRequiredRejectsAsync(c => c.ReadManyItemsStreamAsync(new[] { ("id", new PartitionKey("pk")) }, options));
        }

        [TestMethod]
        public async Task TypedQueryIterator_RequiredRejectsLegacyDocumentOnGetItem()
        {
            this.innerContainer
                .Setup(c => c.GetItemQueryStreamIterator(It.IsAny<QueryDefinition>(), null, null))
                .Returns(() => FeedOf(legacyDoc, authenticatedDoc));

            async Task<List<DecryptableItem>> ReadAsync(Container c)
            {
                FeedResponse<DecryptableItem> page = await c.GetItemQueryIterator<DecryptableItem>(new QueryDefinition("SELECT * FROM c")).ReadNextAsync();
                return page.ToList();
            }

            foreach (DecryptableItem item in await ReadAsync(this.container))
            {
                (JObject value, _) = await item.GetItemAsync<JObject>();
                Assert.IsNotNull(value["SensitiveStr"]);
            }

            List<DecryptableItem> requiredItems = await ReadAsync(this.container.RequireAuthenticatedTypeMarkers());
            await Assert.ThrowsExceptionAsync<EncryptionException>(() => requiredItems[0].GetItemAsync<JObject>());
            (JObject authenticated, _) = await requiredItems[1].GetItemAsync<JObject>();
            Assert.IsNotNull(authenticated["SensitiveStr"]);
        }

        [TestMethod]
        [DynamicData(nameof(Processors), DynamicDataSourceType.Method)]
        public void TransactionalBatch_RequiredWritesAuthenticatedFormat(int processor)
        {
            List<Stream> written = new ();
            Mock<TransactionalBatch> innerBatch = new ();
            innerBatch
                .Setup(b => b.CreateItemStream(It.IsAny<Stream>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
                .Callback<Stream, TransactionalBatchItemRequestOptions>((s, _) => written.Add(s))
                .Returns(innerBatch.Object);
            this.innerContainer.Setup(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>())).Returns(innerBatch.Object);

            EncryptionTransactionalBatchItemRequestOptions options = new ()
            {
                EncryptionOptions = Options(useAuthenticatedTypeMarkers: false),
                Properties = PropertyBag((JsonProcessor)processor),
            };

            this.container.CreateTransactionalBatch(new PartitionKey("pk")).CreateItemStream(TestDoc.Create().ToStream(), options);
            this.container.RequireAuthenticatedTypeMarkers().CreateTransactionalBatch(new PartitionKey("pk")).CreateItemStream(TestDoc.Create().ToStream(), options);

            Assert.AreEqual(2, written.Count);
            Assert.AreEqual(EncryptionFormatVersion.Mde, FormatOf(written[0]));
            Assert.AreEqual(EncryptionFormatVersion.MdeAuthenticatedTypeMarker, FormatOf(written[1]));
            Assert.IsFalse(options.EncryptionOptions.UseAuthenticatedTypeMarkers, "Caller options must not be mutated.");
        }

        private async Task AssertDefaultAcceptsRequiredRejectsAsync(Func<Container, Task<ResponseMessage>> read)
        {
            using (ResponseMessage response = await read(this.container))
            {
                JObject page = EncryptionProcessor.BaseSerializer.FromStream<JObject>(response.Content);
                Assert.IsNull(page[Constants.DocumentsResourcePropertyName][0][Constants.EncryptedInfo]);
            }

            Exception ex = null;
            try
            {
                using ResponseMessage response = await read(this.container.RequireAuthenticatedTypeMarkers());
            }
            catch (Exception e)
            {
                ex = e;
            }

            Assert.IsNotNull(ex, "Required container should reject a legacy-format document.");
            StringAssert.Contains(ex.ToString(), "authenticated type markers are required");
        }

        private static EncryptionOptions Options(bool useAuthenticatedTypeMarkers)
        {
            return new EncryptionOptions
            {
                DataEncryptionKeyId = DekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                PathsToEncrypt = TestDoc.PathsToEncrypt,
                UseAuthenticatedTypeMarkers = useAuthenticatedTypeMarkers,
            };
        }

        private static async Task<JObject> EncryptAsync(bool useAuthenticatedTypeMarkers)
        {
            Stream stream = await EncryptionProcessor.EncryptAsync(
                TestDoc.Create().ToStream(),
                encryptor.Object,
                RequestOptionsOverrideHelper.Create(Options(useAuthenticatedTypeMarkers), JsonProcessor.Newtonsoft),
                new CosmosDiagnosticsContext(),
                CancellationToken.None);
            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(stream);
        }

        private static int FormatOf(Stream stream)
        {
            stream.Position = 0;
            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(stream)[Constants.EncryptedInfo].Value<int>("_ef");
        }

        private static Dictionary<string, object> PropertyBag(JsonProcessor processor)
        {
            return new Dictionary<string, object> { { JsonProcessorRequestOptionsExtensions.JsonProcessorPropertyBagKey, processor.ToString() } };
        }

        private static string FeedPayload(params JObject[] documents)
        {
            return new JObject { [Constants.DocumentsResourcePropertyName] = new JArray(documents.Select(d => d.DeepClone())) }.ToString();
        }

        private static ResponseMessage Ok(string payload)
        {
            return new ResponseMessage(HttpStatusCode.OK) { Content = new MemoryStream(Encoding.UTF8.GetBytes(payload)) };
        }

        private static FeedIterator FeedOf(params JObject[] documents)
        {
            Mock<FeedIterator> iterator = new ();
            iterator.SetupGet(i => i.HasMoreResults).Returns(true);
            iterator.Setup(i => i.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => Ok(FeedPayload(documents)));
            return iterator.Object;
        }

        private sealed class NewtonsoftSerializer : CosmosSerializer
        {
            public override T FromStream<T>(Stream stream)
            {
                using (stream)
                {
                    return EncryptionProcessor.BaseSerializer.FromStream<T>(stream);
                }
            }

            public override Stream ToStream<T>(T input)
            {
                return EncryptionProcessor.BaseSerializer.ToStream(input);
            }
        }
    }
}
