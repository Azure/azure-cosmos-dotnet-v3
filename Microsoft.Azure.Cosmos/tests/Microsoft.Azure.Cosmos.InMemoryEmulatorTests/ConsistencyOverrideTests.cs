//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Consistency-override validation against the Session-consistency, single-write host.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ConsistencyOverrideTests
    {
        private EmulatorControlFixture fixture;
        public TestContext TestContext { get; set; }

        [TestInitialize]
        public async Task InitializeAsync()
        {
            this.fixture = await EmulatorControlFixture.StartAsync();
        }

        [TestCleanup]
        public async Task CleanupAsync()
        {
            if (this.fixture != null)
            {
                await this.fixture.DisposeAsync();
            }
        }

        [DataTestMethod]
        [DataRow("request", ConsistencyLevel.Strong, false)]
        [DataRow("request", ConsistencyLevel.BoundedStaleness, false)]
        [DataRow("request", ConsistencyLevel.Session, true)]
        [DataRow("request", ConsistencyLevel.ConsistentPrefix, true)]
        [DataRow("request", ConsistencyLevel.Eventual, true)]
        [DataRow("client", ConsistencyLevel.Strong, false)]
        [DataRow("client", ConsistencyLevel.Eventual, true)]
        [Timeout(60000)]
        public async Task ConsistencyOverrideIsValidatedAgainstAccount(string scope, ConsistencyLevel level, bool allowed)
        {
            (CosmosClient seed, _) = this.fixture.CreateClient();
            await seed.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId).CreateItemAsync(
                new JObject { ["id"] = "level", ["pk"] = "level" }, new PartitionKey("level"),
                cancellationToken: this.fixture.CancellationToken);
            CosmosClientOptions options = scope == "client" ? new CosmosClientOptions { ConsistencyLevel = level } : null;
            ItemRequestOptions requestOptions = scope == "request" ? new ItemRequestOptions { ConsistencyLevel = level } : null;
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(options: options);
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);

            if (allowed)
            {
                ItemResponse<JObject> read = await container.ReadItemAsync<JObject>(
                    "level", new PartitionKey("level"), requestOptions, this.fixture.CancellationToken);
                Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
                ObservedRequest wire = observer.ItemReads("level").Single();
                Assert.AreEqual(level.ToString(), wire.ConsistencyLevel);
            }
            else
            {
                ArgumentException error = await Assert.ThrowsExceptionAsync<ArgumentException>(() => container.ReadItemAsync<JObject>(
                    "level", new PartitionKey("level"), requestOptions, this.fixture.CancellationToken));
                StringAssert.Contains(error.Message, level.ToString());
                Assert.AreEqual(0, observer.ItemReads("level").Count, "An invalid override must fail before the request is sent.");
            }

            this.TestContext.WriteLine($"Session account; {scope} {level}: allowed={allowed}; item requests={observer.ItemReads("level").Count}.");
        }
    }
}
