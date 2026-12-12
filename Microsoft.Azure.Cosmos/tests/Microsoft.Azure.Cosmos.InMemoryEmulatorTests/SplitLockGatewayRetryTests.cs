//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Gateway 1.x absorbs the partition-locked 410/1007 during Swapping and retries until the new topology is published.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class SplitLockGatewayRetryTests
    {
        // Explicit Gateway retry budget for split/merge-locked partitions; 0 surfaces the raw 410/1007.
        private const int SplitRetryBudgetMs = 30000;
        private const int SeedCount = 20;
        private const int PageSize = 10;
        private EmulatorControlFixture fixture;
        private string configPath;
        public TestContext TestContext { get; set; }

        [TestInitialize]
        public async Task InitializeAsync()
        {
            JObject config = JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "emulator-complex-config.json")));
            config["account"]["gatewaySplitRetryBudgetMs"] = SplitRetryBudgetMs;
            this.configPath = Path.Combine(Path.GetTempPath(), $"emulator-split-lock-{Guid.NewGuid():N}.json");
            File.WriteAllText(this.configPath, config.ToString());
            this.fixture = await EmulatorControlFixture.StartAsync(this.configPath, TimeSpan.FromSeconds(60));
        }

        [TestCleanup]
        public async Task CleanupAsync()
        {
            if (this.fixture != null)
            {
                await this.fixture.DisposeAsync();
            }

            if (this.configPath != null)
            {
                File.Delete(this.configPath);
            }
        }

        [TestMethod]
        [Timeout(90000)]
        public async Task RequestsInFlightDuringSplitSwappingSucceed()
        {
            CancellationToken cancellation = this.fixture.CancellationToken;
            Operation read = this.CreateOperation("read");
            Operation create = this.CreateOperation("create");
            Operation containerFeed = this.CreateOperation("change feed (container)");
            Operation rangeFeed = this.CreateOperation("change feed (feed range)");
            Operation query = this.CreateOperation("query");
            Operation[] operations = new[] { read, create, containerFeed, rangeFeed, query };

            string[] seeds = Enumerable.Range(0, SeedCount).Select(index => "seed-" + index).ToArray();
            foreach (string id in seeds)
            {
                await read.Container.CreateItemAsync(Item(id), new PartitionKey("pk-" + id), cancellationToken: cancellation);
            }

            IReadOnlyList<FeedRange> ranges = await rangeFeed.Container.GetFeedRangesAsync(cancellation);
            Assert.AreEqual(1, ranges.Count);
            foreach (Operation operation in operations)
            {
                // Warm the collection and routing caches so the locked request is the operation's own data request.
                await operation.Container.ReadItemAsync<JObject>("seed-0", new PartitionKey("pk-seed-0"), cancellationToken: cancellation);
                operation.Observer.Clear();
                operation.Observer.BeforeSend = (request, _) =>
                {
                    operation.Sent.Enqueue(Classify(request));
                    return Task.CompletedTask;
                };
            }

            Task<ItemResponse<JObject>> readTask = null;
            Task<ItemResponse<JObject>> createTask = null;
            using FeedIterator<JObject> containerIterator = Incremental(containerFeed.Container, ChangeFeedStartFrom.Beginning());
            using FeedIterator<JObject> rangeIterator = Incremental(rangeFeed.Container, ChangeFeedStartFrom.Beginning(ranges[0]));
            Task<FeedResponse<JObject>> containerFeedTask = null;
            Task<FeedResponse<JObject>> rangeFeedTask = null;
            Task<List<JObject>> queryTask = null;
            (string parent, string[] children) = await this.fixture.SplitAsync(async phase =>
            {
                if (phase != "Swapping")
                {
                    return;
                }

                readTask = read.Container.ReadItemAsync<JObject>("seed-5", new PartitionKey("pk-seed-5"), cancellationToken: cancellation);
                createTask = create.Container.CreateItemAsync(Item("during-split"), new PartitionKey("pk-during-split"),
                    cancellationToken: cancellation);
                containerFeedTask = containerIterator.ReadNextAsync(cancellation);
                rangeFeedTask = rangeIterator.ReadNextAsync(cancellation);
                queryTask = DrainQueryAsync(query.Container, cancellation);

                await WaitUntilSentAsync(read, "GET docs/seed-5", cancellation);
                await WaitUntilSentAsync(create, "POST docs", cancellation);
                await WaitUntilSentAsync(containerFeed, "GET change feed", cancellation);
                await WaitUntilSentAsync(rangeFeed, "GET change feed", cancellation);
                await WaitUntilSentAsync(query, "POST query", cancellation);
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation);
                Task[] inFlight = new Task[] { readTask, createTask, containerFeedTask, rangeFeedTask, queryTask };
                Assert.IsTrue(inFlight.All(task => !task.IsCompleted),
                    "Every request must be held by the locked partition until the split publishes its children: " +
                    string.Join("; ", operations.Zip(inFlight, (operation, task) => $"{operation.Name}={Describe(task)}")));
            });

            ItemResponse<JObject> readResponse = await Capture(read, readTask);
            ItemResponse<JObject> createResponse = await Capture(create, createTask);
            FeedResponse<JObject> containerPage = await Capture(containerFeed, containerFeedTask);
            FeedResponse<JObject> rangePage = await Capture(rangeFeed, rangeFeedTask);
            List<JObject> queryItems = await Capture(query, queryTask);
            Assert.IsTrue(operations.All(operation => operation.Failure == null),
                "No request may fail while the split lock is held: " + string.Join("; ", operations
                    .Where(operation => operation.Failure != null)
                    .Select(operation => $"{operation.Name}={(int)operation.Failure.StatusCode}/{operation.Failure.SubStatusCode}")));

            Assert.AreEqual(HttpStatusCode.OK, readResponse.StatusCode);
            Assert.AreEqual("seed-5", (string)readResponse.Resource["id"]);
            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
            Assert.AreEqual("during-split", (string)createResponse.Resource["id"]);
            // The held page may come from one child; continuing the same iterator must deliver every item exactly once.
            string[] expectedFeed = seeds.Append("during-split").ToArray();
            CollectionAssert.AreEquivalent(expectedFeed, await DrainAfterAsync(containerPage, containerIterator, expectedFeed, cancellation));
            CollectionAssert.AreEquivalent(expectedFeed, await DrainAfterAsync(rangePage, rangeIterator, expectedFeed, cancellation));
            CollectionAssert.AreEquivalent(seeds, queryItems.Select(item => (string)item["id"]).ToArray());

            foreach (Operation operation in operations)
            {
                // A later read on the retired parent still gets 410/1002; only the partition-locked 410/1007 is absorbed.
                ObservedRequest[] gone = operation.Observer.Documents(EmulatorControlFixture.ContainerId)
                    .Where(request => request.Status == HttpStatusCode.Gone).ToArray();
                Assert.IsTrue(gone.All(request => request.SubStatus == 1002), $"{operation.Name} must not see 410/1007: " +
                    string.Join(",", gone.Select(request => request.SubStatus)));
            }

            // The create held across the swap is durable on the published topology.
            (CosmosClient verifier, _) = this.fixture.CreateClient();
            ItemResponse<JObject> persisted = await verifier.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId)
                .ReadItemAsync<JObject>("during-split", new PartitionKey("pk-during-split"), cancellationToken: cancellation);
            Assert.AreEqual(HttpStatusCode.OK, persisted.StatusCode);
            this.TestContext.WriteLine($"Split {parent} -> [{string.Join(",", children)}]: read, create, container and " +
                $"feed-range change feed, and query sent during Swapping all completed after the swap without a 410/1007.");
        }

        [TestMethod]
        [Timeout(90000)]
        public async Task RequestsInFlightDuringMergeSwappingSucceed()
        {
            CancellationToken cancellation = this.fixture.CancellationToken;
            (_, string[] children) = await this.fixture.SplitAsync();
            Operation read = this.CreateOperation("read");
            Operation create = this.CreateOperation("create");
            Operation containerFeed = this.CreateOperation("change feed (container)");
            Operation rangeFeed = this.CreateOperation("change feed (feed range)");
            Operation query = this.CreateOperation("query");
            Operation[] operations = new[] { read, create, containerFeed, rangeFeed, query };

            Dictionary<string, string> rangeBySeed = new Dictionary<string, string>();
            foreach (string id in Enumerable.Range(0, SeedCount).Select(index => "seed-" + index))
            {
                ItemResponse<JObject> seed = await read.Container.CreateItemAsync(
                    Item(id), new PartitionKey("pk-" + id), cancellationToken: cancellation);
                rangeBySeed.Add(id, seed.Headers.Session.Split(':')[0]);
            }

            CollectionAssert.AreEquivalent(children, rangeBySeed.Values.Distinct().ToArray());
            foreach (Operation operation in operations)
            {
                Assert.AreEqual(2, (await operation.Container.GetFeedRangesAsync(cancellation)).Count);
                operation.Observer.Clear();
                operation.Observer.BeforeSend = (request, _) =>
                {
                    operation.Sent.Enqueue(Classify(request));
                    return Task.CompletedTask;
                };
            }

            FeedRange scope = (await rangeFeed.Container.GetFeedRangesAsync(cancellation))[0];
            string min = (string)JObject.Parse(scope.ToJsonString()).SelectToken("Range.min");
            string scopedChild = (string)(await this.fixture.ReadTopologyAsync()).Single(range => (string)range["minInclusive"] == min)["id"];
            string[] scopedSeeds = rangeBySeed.Where(pair => pair.Value == scopedChild).Select(pair => pair.Key).ToArray();
            string readId = scopedSeeds[0];
            string createKey = "pk-" + rangeBySeed.First(pair => pair.Value != scopedChild).Key;
            const string createId = "during-merge";
            using FeedIterator<JObject> containerIterator = Incremental(containerFeed.Container, ChangeFeedStartFrom.Beginning());
            using FeedIterator<JObject> rangeIterator = Incremental(rangeFeed.Container, ChangeFeedStartFrom.Beginning(scope));
            Task<ItemResponse<JObject>> readTask = null;
            Task<ItemResponse<JObject>> createTask = null;
            Task<FeedResponse<JObject>> containerFeedTask = null;
            Task<FeedResponse<JObject>> rangeFeedTask = null;
            Task<List<JObject>> queryTask = null;

            string mergedId = await this.fixture.MergeAsync(children, async () =>
            {
                readTask = read.Container.ReadItemAsync<JObject>(readId, new PartitionKey("pk-" + readId), cancellationToken: cancellation);
                createTask = create.Container.CreateItemAsync(
                    new JObject { ["id"] = createId, ["pk"] = createKey }, new PartitionKey(createKey), cancellationToken: cancellation);
                containerFeedTask = containerIterator.ReadNextAsync(cancellation);
                rangeFeedTask = rangeIterator.ReadNextAsync(cancellation);
                queryTask = DrainQueryAsync(query.Container, cancellation);

                await Task.WhenAll(
                    WaitUntilSentAsync(read, "GET docs/" + readId, cancellation),
                    WaitUntilSentAsync(create, "POST docs", cancellation),
                    WaitUntilSentAsync(containerFeed, "GET change feed", cancellation),
                    WaitUntilSentAsync(rangeFeed, "GET change feed", cancellation),
                    WaitUntilSentAsync(query, "POST query", cancellation));
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation);
                Task[] inFlight = new Task[] { readTask, createTask, containerFeedTask, rangeFeedTask, queryTask };
                Assert.IsTrue(inFlight.All(task => !task.IsCompleted), "Both input ranges must stay locked until the merge publishes: " +
                    string.Join("; ", operations.Zip(inFlight, (operation, task) => $"{operation.Name}={Describe(task)}")));
            });

            ItemResponse<JObject> readResponse = await readTask;
            ItemResponse<JObject> createResponse = await createTask;
            Assert.AreEqual(HttpStatusCode.OK, readResponse.StatusCode);
            Assert.AreEqual(readId, (string)readResponse.Resource["id"]);
            Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
            Assert.AreEqual(mergedId, createResponse.Headers.Session.Split(':')[0]);

            string[] expected = rangeBySeed.Keys.Append(createId).ToArray();
            CollectionAssert.AreEquivalent(expected, await DrainAfterAsync(await containerFeedTask, containerIterator, expected, cancellation));
            CollectionAssert.AreEquivalent(scopedSeeds, await DrainAfterAsync(await rangeFeedTask, rangeIterator, scopedSeeds, cancellation));
            CollectionAssert.AreEquivalent(rangeBySeed.Keys.ToArray(), (await queryTask).Select(item => (string)item["id"]).ToArray());
            foreach (Operation operation in operations)
            {
                Assert.IsTrue(operation.Observer.Documents(EmulatorControlFixture.ContainerId)
                    .Where(request => request.Status == HttpStatusCode.Gone).All(request => request.SubStatus == 1002),
                    $"{operation.Name} may see a retired range (410/1002), but never a lock (410/1007).");
            }

            Assert.IsTrue(rangeFeed.Observer.ChangeFeedReads(EmulatorControlFixture.ContainerId).Any(request =>
                request.Status == HttpStatusCode.Gone && request.SubStatus == 1002
                && request.Header("x-ms-documentdb-partitionkeyrangeid") == scopedChild),
                "The scoped iterator must have sent a read against the old range during the merge.");
            ItemResponse<JObject> persisted = await read.Container.ReadItemAsync<JObject>(
                createId, new PartitionKey(createKey), cancellationToken: cancellation);
            Assert.AreEqual(createId, (string)persisted.Resource["id"]);
            this.TestContext.WriteLine($"Merge [{string.Join(",", children)}] -> {mergedId}: all held operations completed without a 410/1007.");
        }

        private Operation CreateOperation(string name)
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            return new Operation(name, client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId), observer);
        }

        private static JObject Item(string id)
        {
            return new JObject { ["id"] = id, ["pk"] = "pk-" + id };
        }

        private static string Classify(HttpRequestMessage request)
        {
            string path = request.RequestUri.AbsolutePath;
            if (!path.Contains("/colls/" + EmulatorControlFixture.ContainerId + "/docs"))
            {
                return request.Method + " " + path;
            }

            if (request.Method == HttpMethod.Get)
            {
                return request.Headers.Contains("A-IM") ? "GET change feed" : "GET docs/" + path.Split('/').Last();
            }

            if (request.Headers.Contains("x-ms-cosmos-is-query-plan-request"))
            {
                return "POST query plan";
            }

            return request.Content?.Headers.ContentType?.MediaType == "application/query+json" ? "POST query" : "POST docs";
        }

        private static async Task WaitUntilSentAsync(Operation operation, string expected, CancellationToken cancellation)
        {
            while (!operation.Sent.Contains(expected))
            {
                await Task.Delay(10, cancellation);
            }
        }

        private static FeedIterator<JObject> Incremental(Container container, ChangeFeedStartFrom start)
        {
            return container.GetChangeFeedIterator<JObject>(start, ChangeFeedMode.Incremental,
                new ChangeFeedRequestOptions { PageSizeHint = PageSize });
        }

        private static async Task<string[]> DrainAfterAsync(
            FeedResponse<JObject> heldPage, FeedIterator<JObject> iterator, string[] expected, CancellationToken cancellation)
        {
            Assert.AreEqual(HttpStatusCode.OK, heldPage.StatusCode);
            Assert.IsTrue(heldPage.Count > 0 && heldPage.Count <= PageSize, $"Held page returned {heldPage.Count} items.");
            Assert.IsTrue(heldPage.All(item => expected.Contains((string)item["id"])), "The held page must serve expected items.");
            List<string> delivered = heldPage.Select(item => (string)item["id"]).ToList();
            for (int page = 0; page < 30; page++)
            {
                FeedResponse<JObject> response = await iterator.ReadNextAsync(cancellation);
                delivered.AddRange(response.Select(item => (string)item["id"]));
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    Assert.AreEqual(delivered.Count, delivered.Distinct().Count(), "No change feed item may be delivered twice.");
                    return delivered.ToArray();
                }

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            throw new AssertFailedException("The change feed did not reach 304 within 30 pages.");
        }

        private static async Task<List<JObject>> DrainQueryAsync(Container container, CancellationToken cancellation)
        {
            List<JObject> items = new List<JObject>();
            using FeedIterator<JObject> iterator = container.GetItemQueryIterator<JObject>(
                "SELECT * FROM c WHERE STARTSWITH(c.id, 'seed-')", requestOptions: new QueryRequestOptions { MaxItemCount = 100 });
            while (iterator.HasMoreResults)
            {
                items.AddRange(await iterator.ReadNextAsync(cancellation));
            }

            return items;
        }

        private static string Describe(Task task)
        {
            return task.Exception?.InnerException is CosmosException exception
                ? $"{(int)exception.StatusCode}/{exception.SubStatusCode}"
                : task.Status.ToString();
        }

        private static async Task<T> Capture<T>(Operation operation, Task<T> task)
        {
            try
            {
                return await task;
            }
            catch (CosmosException exception)
            {
                operation.Failure = exception;
                return default;
            }
        }

        private sealed class Operation
        {
            internal Operation(string name, Container container, ObservingHttpHandler observer)
            {
                this.Name = name;
                this.Container = container;
                this.Observer = observer;
            }

            internal string Name { get; }
            internal Container Container { get; }
            internal ObservingHttpHandler Observer { get; }
            internal ConcurrentQueue<string> Sent { get; } = new ConcurrentQueue<string>();
            internal CosmosException Failure { get; set; }
        }
    }
}
