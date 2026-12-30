//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // ReadConsistencyStrategy precedence as sent on the Gateway wire to the single-write host.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ReadConsistencyStrategyWireTests
    {
        private const string StrategyHeader = "x-ms-cosmos-read-consistency-strategy";
        private const string HubRegionHeader = "x-ms-cosmos-hub-region-processing-only";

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

        [TestMethod]
        [Timeout(60000)]
        public async Task RequestReadConsistencyStrategyOverridesClientOnGatewayWire()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(
                options: new CosmosClientOptions { ReadConsistencyStrategy = ReadConsistencyStrategy.Eventual });
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            await container.CreateItemAsync(
                new JObject { ["id"] = "strategy", ["pk"] = "strategy" }, new PartitionKey("strategy"),
                cancellationToken: this.fixture.CancellationToken);

            (ReadConsistencyStrategy? Requested, string Strategy, string HubRegion)[] cases =
            {
                (ReadConsistencyStrategy.Session, "Session", null),
                (ReadConsistencyStrategy.LastCommittedSingleWriteRegion, "LatestCommitted", "True"),
                (null, "Eventual", null),
            };

            List<string> summary = new List<string>();
            foreach ((ReadConsistencyStrategy? requested, string strategy, string hubRegion) in cases)
            {
                observer.Clear();
                ItemRequestOptions options = requested.HasValue
                    ? new ItemRequestOptions { ReadConsistencyStrategy = requested }
                    : null;

                ItemResponse<JObject> read = await container.ReadItemAsync<JObject>(
                    "strategy", new PartitionKey("strategy"), options, this.fixture.CancellationToken);

                string label = requested?.ToString() ?? "client default";
                Assert.AreEqual(HttpStatusCode.OK, read.StatusCode, label);
                Assert.AreEqual("strategy", read.Resource["id"]?.ToString(), label);
                ObservedRequest wire = observer.ItemReads("strategy").Single();
                Assert.AreEqual(strategy, wire.Header(StrategyHeader), $"{label}: strategy header on the wire.");
                Assert.AreEqual(hubRegion, wire.Header(HubRegionHeader), $"{label}: hub-region header on the wire.");
                summary.Add($"{label} -> {wire.Header(StrategyHeader)}/{wire.Header(HubRegionHeader) ?? "-"}");
            }

            this.TestContext.WriteLine("Client Eventual; " + string.Join("; ", summary) + ".");
        }
    }
}
