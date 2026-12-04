//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Session tokens are scoped per container: one client writing to container A must never stamp A's token on
    // requests to container B on the same Session account.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class SessionIsolationTests
    {
        private const string OtherContainerId = "other";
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

        // B-SESSION-005-G1
        [TestMethod]
        [Timeout(60000)]
        public async Task TokenFromContainerANotSentToContainerB()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container a = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            Container b = client.GetContainer(EmulatorControlFixture.DatabaseId, OtherContainerId);
            string aToken = null;
            for (int index = 0; index < 3; index++)
            {
                ItemResponse<JObject> created = await a.CreateItemAsync(new JObject { ["id"] = "a-" + index, ["pk"] = "a" },
                    new PartitionKey("a"), cancellationToken: this.fixture.CancellationToken);
                aToken = created.Headers.Session;
            }

            Assert.IsFalse(string.IsNullOrEmpty(aToken));
            using (ResponseMessage missing = await b.ReadItemStreamAsync("b-0", new PartitionKey("b"),
                cancellationToken: this.fixture.CancellationToken))
            {
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            }

            string firstOnB = observer.ItemReads("b-0").Single().SessionToken;
            Assert.IsTrue(string.IsNullOrEmpty(firstOnB),
                $"The first read on {OtherContainerId} must not carry a session token; sent '{firstOnB}' (A's is '{aToken}').");

            ItemResponse<JObject> bCreated = await b.CreateItemAsync(new JObject { ["id"] = "b-0", ["pk"] = "b" },
                new PartitionKey("b"), cancellationToken: this.fixture.CancellationToken);
            string bToken = bCreated.Headers.Session;
            Assert.IsFalse(string.IsNullOrEmpty(bToken));
            Assert.AreNotEqual(aToken, bToken, "Each container's write must yield its own token.");

            // Negative controls: the client does attach tokens, and each container receives exactly its own.
            observer.Clear();
            await b.ReadItemAsync<JObject>("b-0", new PartitionKey("b"), cancellationToken: this.fixture.CancellationToken);
            await a.ReadItemAsync<JObject>("a-2", new PartitionKey("a"), cancellationToken: this.fixture.CancellationToken);
            Assert.AreEqual(bToken, observer.ItemReads("b-0").Single().SessionToken);
            Assert.AreEqual(aToken, observer.ItemReads("a-2").Single().SessionToken);
            this.TestContext.WriteLine($"A token '{aToken}', B token '{bToken}', first B read sent '{firstOnB ?? "<none>"}'.");
        }
    }
}
