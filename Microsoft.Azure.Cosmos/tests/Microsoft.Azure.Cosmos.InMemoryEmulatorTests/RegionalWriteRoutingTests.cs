//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Multi-region routing of writes on the single-write host (East US writes, West US reads).
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class RegionalWriteRoutingTests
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

        [TestMethod]
        [Timeout(60000)]
        public async Task SingleMasterWriteIgnoresExcludeRegions()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(
                options: new CosmosClientOptions { ApplicationPreferredRegions = new[] { "East US", "West US" } },
                limitToEndpoint: false);
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            ItemRequestOptions excludeEast = new ItemRequestOptions { ExcludeRegions = new List<string> { "East US" } };

            ItemResponse<JObject> created = await container.CreateItemAsync(
                new JObject { ["id"] = "excluded", ["pk"] = "excluded" }, new PartitionKey("excluded"),
                excludeEast, this.fixture.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            ObservedRequest write = observer.Documents(EmulatorControlFixture.ContainerId).Single();
            Assert.AreEqual(HttpMethod.Post, write.Method);
            Assert.AreEqual(this.fixture.Regions["East US"].Authority, write.Endpoint.Authority,
                "A single-write account must route writes to the write region even when it is excluded.");

            // A separate reader: this pin stamps West's own region id into single-write session tokens, which the
            // SDK correctly refuses to merge with the East token captured above.
            (CosmosClient readerClient, ObservingHttpHandler readerObserver) = this.fixture.CreateClient(
                options: new CosmosClientOptions { ApplicationPreferredRegions = new[] { "East US", "West US" } },
                limitToEndpoint: false);
            Container reader = readerClient.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            ItemRequestOptions readExcludingEast = new ItemRequestOptions
            {
                ExcludeRegions = new List<string> { "East US" },
                ConsistencyLevel = ConsistencyLevel.Eventual,
            };
            HttpStatusCode readStatus = HttpStatusCode.NotFound;
            for (int attempt = 0; attempt < 50 && readStatus == HttpStatusCode.NotFound; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(20, this.fixture.CancellationToken);
                }

                using ResponseMessage read = await reader.ReadItemStreamAsync("excluded", new PartitionKey("excluded"),
                    readExcludingEast, this.fixture.CancellationToken);
                readStatus = read.StatusCode;
            }

            Assert.AreEqual(HttpStatusCode.OK, readStatus, "The replicated item must become readable in West.");
            string[] readRegions = readerObserver.ItemReads("excluded").Select(request => request.Endpoint.Authority).Distinct().ToArray();
            CollectionAssert.AreEqual(new[] { this.fixture.Regions["West US"].Authority }, readRegions,
                "Control: reads must honor the same exclusion.");
            this.TestContext.WriteLine($"Write with East excluded -> {write.Endpoint.Authority} {(int)write.Status}; " +
                $"read with East excluded -> [{string.Join(", ", readRegions)}].");
        }

        [TestMethod]
        [Timeout(60000)]
        public async Task SingleMasterWritesAreNotHedged()
        {
            // A one-tick threshold makes every eligible request hedge to the next region immediately.
            CosmosClientOptions options = new CosmosClientOptions
            {
                ApplicationPreferredRegions = new[] { "East US", "West US" },
                AvailabilityStrategy = AvailabilityStrategy.CrossRegionHedgingStrategy(
                    TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), enableMultiWriteRegionHedge: true),
            };
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(options: options, limitToEndpoint: false);
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            PartitionKey key = new PartitionKey("hedge");
            string east = this.fixture.Regions["East US"].Authority;

            await container.CreateItemAsync(new JObject { ["id"] = "hedge", ["pk"] = "hedge", ["value"] = 1 }, key,
                cancellationToken: this.fixture.CancellationToken);
            await container.UpsertItemAsync(new JObject { ["id"] = "hedge", ["pk"] = "hedge", ["value"] = 2 }, key,
                cancellationToken: this.fixture.CancellationToken);
            await container.ReplaceItemAsync(new JObject { ["id"] = "hedge", ["pk"] = "hedge", ["value"] = 3 }, "hedge", key,
                cancellationToken: this.fixture.CancellationToken);
            await container.PatchItemAsync<JObject>("hedge", key, new[] { PatchOperation.Set("/value", 4) },
                cancellationToken: this.fixture.CancellationToken);
            await container.DeleteItemAsync<JObject>("hedge", key, cancellationToken: this.fixture.CancellationToken);

            (HttpMethod Method, Uri Endpoint)[] writes = observer.Sent
                .Where(sent => sent.Endpoint.AbsolutePath.Contains("/docs") && sent.Method != HttpMethod.Get).ToArray();
            Assert.AreEqual(5, writes.Length, "Each single-master write must be sent exactly once: " +
                string.Join(", ", writes.Select(write => $"{write.Method} {write.Endpoint.Authority}")));
            Assert.IsTrue(writes.All(write => write.Endpoint.Authority == east));
            CollectionAssert.AreEqual(
                new[] { HttpMethod.Post, HttpMethod.Post, HttpMethod.Put, new HttpMethod("PATCH"), HttpMethod.Delete },
                writes.Select(write => write.Method).ToArray());

            await container.CreateItemAsync(new JObject { ["id"] = "control", ["pk"] = "hedge" }, key,
                cancellationToken: this.fixture.CancellationToken);
            observer.Clear();
            string west = this.fixture.Regions["West US"].Authority;
            TaskCompletionSource<bool> hedged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            observer.BeforeSend = async (request, cancellationToken) =>
            {
                if (request.Method != HttpMethod.Get || !request.RequestUri.AbsolutePath.EndsWith("/docs/control"))
                {
                    return;
                }

                if (request.RequestUri.Authority == west)
                {
                    hedged.TrySetResult(true);
                }
                else
                {
                    // Keep the primary pending so the hedge timer, not loopback speed, decides the outcome.
                    await Task.WhenAny(hedged.Task, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken));
                }
            };
            ItemResponse<JObject> read = await container.ReadItemAsync<JObject>("control", key,
                new ItemRequestOptions { ConsistencyLevel = ConsistencyLevel.Eventual }, this.fixture.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
            string[] readRegions = observer.Sent.Where(sent => sent.Endpoint.AbsolutePath.EndsWith("/docs/control"))
                .Select(sent => sent.Endpoint.Authority).ToArray();
            CollectionAssert.AreEquivalent(new[] { east, west }, readRegions,
                "Control: the same strategy must hedge a read to both regions.");
            this.TestContext.WriteLine($"Writes sent once each to {east}; control read hedged to [{string.Join(", ", readRegions)}].");
        }
    }
}
