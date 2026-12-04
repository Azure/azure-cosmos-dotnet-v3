//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class PartitionTopologyTests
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
        [DataRow("midpoint")]
        [DataRow("epk")]
        [DataRow("storage")]
        [Timeout(60000)]
        public async Task ManualSplitMergePreservesPartitionScopedContinuation(string mode)
        {
            (CosmosClient client, _) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            Dictionary<string, (string Key, int Value, string ETag)> expected = new Dictionary<string, (string, int, string)>();
            for (int index = 0; index < 32; index++)
            {
                await CreateAsync("varied-" + index, "key-" + index, index);
            }

            HashSet<string> sharedIds = new HashSet<string>();
            for (int index = 0; index < 6; index++)
            {
                string id = "shared-" + index;
                await CreateAsync(id, "shared", index);
                sharedIds.Add(id);
            }

            JArray original = await this.fixture.ReadTopologyAsync();
            Assert.AreEqual(1, original.Count);
            string parent = (string)original[0]["id"];
            using FeedIterator<JObject> firstIterator = ReadShared(container);
            FeedResponse<JObject> firstPage = await firstIterator.ReadNextAsync(this.fixture.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, firstPage.StatusCode);
            Assert.AreEqual(2, firstPage.Count);
            string continuation = firstPage.ContinuationToken;
            Assert.IsFalse(string.IsNullOrEmpty(continuation));
            HashSet<string> firstIds = firstPage.Select(item => (string)item["id"]).ToHashSet();
            Assert.AreEqual(2, firstIds.Count);

            JObject request = new JObject { ["mode"] = mode, ["progressionMode"] = "manual" };
            if (mode == "epk")
            {
                request["epk"] = "10000000000000000000000000000000";
            }

            JObject operation = await this.fixture.SendAsync(HttpMethod.Post,
                $"databases/complexdb/containers/items/partitions/{parent}/split", request, HttpStatusCode.Accepted);
            Assert.AreEqual("Preparing", (string)operation["phase"]);
            CollectionAssert.AreEquivalent(Ids(original), Ids(await this.fixture.ReadTopologyAsync()));
            string operationId = (string)operation["operationId"];
            Assert.AreEqual("Swapping", (string)(await this.fixture.AdvanceAsync(operationId))["phase"]);
            CollectionAssert.AreEquivalent(Ids(original), Ids(await this.fixture.ReadTopologyAsync()));
            await this.fixture.AdvanceAsync(operationId);
            JObject split = await this.fixture.WaitForSuccessAsync(operationId);
            Assert.AreEqual(int.Parse(parent), (int)split["parent"]);
            Assert.AreEqual(mode, (string)split["mode"]);
            Assert.IsFalse(string.IsNullOrEmpty((string)split["splitEpk"]));
            if (mode == "epk")
            {
                Assert.AreEqual((string)request["epk"], (string)split["splitEpk"]);
            }

            string[] children = split["children"].Select(value => value.ToString()).ToArray();
            Assert.AreEqual(2, children.Length);
            Assert.AreEqual(2, children.Distinct().Count());
            Assert.IsFalse(children.Contains(parent));
            CollectionAssert.AreEquivalent(children, Ids(await this.fixture.ReadTopologyAsync()));
            HashSet<string> tail = await DrainSharedAsync(container, continuation);
            Assert.IsFalse(firstIds.Overlaps(tail));
            CollectionAssert.AreEquivalent(sharedIds.ToArray(), firstIds.Concat(tail).ToArray());
            (CosmosClient fresh, _) = this.fixture.CreateClient();
            Container freshContainer = fresh.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            CollectionAssert.AreEquivalent(tail.ToArray(), (await DrainSharedAsync(freshContainer, continuation)).ToArray());
            await VerifyItemsAsync(children);

            JObject merge = await this.fixture.SendAsync(HttpMethod.Post,
                "databases/complexdb/containers/items/partitions/merge",
                new JObject { ["partitionIds"] = split["children"], ["progressionMode"] = "manual" },
                HttpStatusCode.Accepted);
            Assert.AreEqual("Preparing", (string)merge["phase"]);
            CollectionAssert.AreEquivalent(children, Ids(await this.fixture.ReadTopologyAsync()));
            string mergeId = (string)merge["operationId"];
            Assert.AreEqual("Swapping", (string)(await this.fixture.AdvanceAsync(mergeId))["phase"]);
            CollectionAssert.AreEquivalent(children, Ids(await this.fixture.ReadTopologyAsync()));
            await this.fixture.AdvanceAsync(mergeId);
            JObject merged = await this.fixture.WaitForSuccessAsync(mergeId);
            string mergedId = merged["into"].ToString();
            Assert.IsFalse(children.Contains(mergedId));
            CollectionAssert.AreEquivalent(new[] { mergedId }, Ids(await this.fixture.ReadTopologyAsync()));
            CollectionAssert.AreEquivalent(sharedIds.ToArray(), (await DrainSharedAsync(freshContainer, null)).ToArray());
            CollectionAssert.AreEquivalent(tail.ToArray(), (await DrainSharedAsync(freshContainer, continuation)).ToArray());
            await VerifyItemsAsync(new[] { mergedId });
            this.TestContext.WriteLine(
                $"Mode={mode}; topology={parent} -> [{string.Join(",", children)}] -> {mergedId}; " +
                $"preserved items={expected.Count}; logical-PK continuation rows={sharedIds.Count}; no duplicates.");

            async Task CreateAsync(string id, string key, int value)
            {
                ItemResponse<JObject> created = await container.CreateItemAsync(
                    new JObject { ["id"] = id, ["pk"] = key, ["value"] = value },
                    new PartitionKey(key), cancellationToken: this.fixture.CancellationToken);
                expected.Add(id, (key, value, created.ETag));
            }

            async Task VerifyItemsAsync(string[] activeRanges)
            {
                HashSet<string> observedRanges = new HashSet<string>();
                foreach (KeyValuePair<string, (string Key, int Value, string ETag)> entry in expected)
                {
                    ItemResponse<JObject> read = await container.ReadItemAsync<JObject>(
                        entry.Key, new PartitionKey(entry.Value.Key), cancellationToken: this.fixture.CancellationToken);
                    Assert.AreEqual(entry.Key, (string)read.Resource["id"]);
                    Assert.AreEqual(entry.Value.Key, (string)read.Resource["pk"]);
                    Assert.AreEqual(entry.Value.Value, (int)read.Resource["value"]);
                    Assert.AreEqual(entry.Value.ETag, read.ETag);
                    observedRanges.Add(read.Headers.Session.Split(':')[0]);
                }

                CollectionAssert.AreEquivalent(activeRanges, observedRanges.ToArray());
            }
        }

        // G-PART-007-1: after split then merge, a forced routing-map refresh resumes the pkranges change feed from
        // the etag of the previous refresh and combines the merged range, whose parents are both split children.
        [TestMethod]
        [Timeout(60000)]
        public async Task IncrementalRefresh_AfterMerge_ProducesMergedRange()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            Assert.AreEqual("[\"\",\"FF\")", Describe(await container.GetFeedRangesAsync(this.fixture.CancellationToken)));
            string warmETag = LastFeedETag(observer.PartitionKeyRangeReads());

            (_, string[] children) = await this.fixture.SplitAsync();
            observer.Clear();
            Assert.AreEqual(2, (await container.GetFeedRangesAsync(this.fixture.CancellationToken)).Count);
            ObservedRequest[] splitRefresh = observer.PartitionKeyRangeReads().ToArray();
            Assert.AreEqual(warmETag, splitRefresh[0].Header("If-None-Match"));
            string splitETag = LastFeedETag(splitRefresh);
            Assert.AreNotEqual(warmETag, splitETag);

            JObject merge = await this.fixture.SendAsync(HttpMethod.Post,
                "databases/complexdb/containers/items/partitions/merge",
                new JObject { ["partitionIds"] = new JArray(children.Select(int.Parse)), ["progressionMode"] = "manual" },
                HttpStatusCode.Accepted);
            string mergeId = (string)merge["operationId"];
            await this.fixture.AdvanceAsync(mergeId);
            await this.fixture.AdvanceAsync(mergeId);
            string mergedId = (await this.fixture.WaitForSuccessAsync(mergeId))["into"].ToString();
            CollectionAssert.AreEquivalent(new[] { mergedId }, Ids(await this.fixture.ReadTopologyAsync()));

            observer.Clear();
            IReadOnlyList<FeedRange> mergedRanges = await container.GetFeedRangesAsync(this.fixture.CancellationToken);
            ObservedRequest[] mergeRefresh = observer.PartitionKeyRangeReads().ToArray();
            Assert.AreEqual(1, mergedRanges.Count);
            Assert.AreEqual("[\"\",\"FF\")", Describe(mergedRanges));
            Assert.IsTrue(mergeRefresh.Length >= 2, "The refresh must drain the feed to a 304.");
            Assert.AreEqual(splitETag, mergeRefresh[0].Header("If-None-Match"),
                "The post-merge refresh must resume from the previous feed etag rather than rebuild the map.");
            Assert.AreEqual(HttpStatusCode.OK, mergeRefresh[0].Status);
            Assert.AreEqual(HttpStatusCode.NotModified, mergeRefresh[mergeRefresh.Length - 1].Status);
            JObject mergedRange = mergeRefresh
                .Where(request => request.ResponseBody != null)
                .SelectMany(request => (JArray)JObject.Parse(request.ResponseBody)["PartitionKeyRanges"])
                .Cast<JObject>()
                .Single(range => (string)range["id"] == mergedId);
            Assert.AreEqual(string.Empty, (string)mergedRange["minInclusive"]);
            Assert.AreEqual("FF", (string)mergedRange["maxExclusive"]);
            string[] parents = mergedRange["parents"].Select(value => value.ToString()).ToArray();
            foreach (string child in children)
            {
                CollectionAssert.Contains(parents, child);
            }

            this.TestContext.WriteLine(
                $"pkranges etags: warm={warmETag}, split={splitETag}; merged {string.Join(",", children)} -> {mergedId} " +
                $"(parents {string.Join(",", parents)}); refresh statuses {string.Join(",", mergeRefresh.Select(r => (int)r.Status))}.");

            static string LastFeedETag(IReadOnlyList<ObservedRequest> reads)
            {
                Assert.IsTrue(reads.Count > 0, "The client must read the pkranges feed.");
                ObservedRequest last = reads[reads.Count - 1];
                Assert.AreEqual(HttpStatusCode.NotModified, last.Status);
                Assert.IsFalse(string.IsNullOrEmpty(last.ResponseETag));
                return last.ResponseETag;
            }

            static string Describe(IReadOnlyList<FeedRange> ranges)
            {
                Assert.AreEqual(1, ranges.Count);
                JObject range = (JObject)JObject.Parse(ranges[0].ToJsonString())["Range"];
                return $"[\"{(string)range["min"]}\",\"{(string)range["max"]}\")";
            }
        }

        // G-PART-007-1 (cache level): Gateway reads resolve the target range from the cached routing map without a
        // refresh and, lacking a token for that range, send one built from the cached range's Parents. Each child
        // client holds a token for only one split child, so its read of the merged range can carry that token only
        // if the cached merged range lists that child as a parent. The control client holds only a pre-split token.
        [TestMethod]
        [Timeout(60000)]
        public async Task IncrementalRefresh_AfterMerge_CachedRangeKeepsBothChildParents()
        {
            (CosmosClient seeder, _) = this.fixture.CreateClient();
            Container seed = seeder.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            await seed.CreateItemAsync(new JObject { ["id"] = "control", ["pk"] = "control" },
                new PartitionKey("control"), cancellationToken: this.fixture.CancellationToken);
            RangeClient control = await this.CreateRangeClientAsync("control", "0");

            (_, string[] children) = await this.fixture.SplitAsync();
            Dictionary<string, string> itemByChild = new Dictionary<string, string>();
            for (int index = 0; index < 64 && itemByChild.Count < children.Length; index++)
            {
                string id = "probe-" + index;
                ItemResponse<JObject> created = await seed.CreateItemAsync(new JObject { ["id"] = id, ["pk"] = id },
                    new PartitionKey(id), cancellationToken: this.fixture.CancellationToken);
                itemByChild.TryAdd(created.Headers.Session.Split(':')[0], id);
            }

            CollectionAssert.AreEquivalent(children, itemByChild.Keys.ToArray());
            Assert.AreEqual(2, (await control.Container.GetFeedRangesAsync(this.fixture.CancellationToken)).Count);
            control.WarmETag = LastNotModifiedETag(control.Observer.PartitionKeyRangeReads());
            RangeClient[] childClients = new RangeClient[children.Length];
            for (int index = 0; index < children.Length; index++)
            {
                childClients[index] = await this.CreateRangeClientAsync(itemByChild[children[index]], children[index]);
            }

            string mergedId = await this.MergeAsync(children);
            foreach (RangeClient client in childClients.Append(control))
            {
                client.Observer.Clear();
                IReadOnlyList<FeedRange> ranges = await client.Container.GetFeedRangesAsync(this.fixture.CancellationToken);
                ItemResponse<JObject> read = await client.Container.ReadItemAsync<JObject>(
                    client.ItemId, new PartitionKey(client.ItemId), cancellationToken: this.fixture.CancellationToken);
                ObservedRequest firstRead = client.Observer.ItemReads(client.ItemId).First();
                string expected = client.TokenRange == "0" ? null : mergedId + ":" + client.Token;
                Assert.AreEqual(expected, firstRead.SessionToken,
                    $"Client holding only a range {client.TokenRange} token must derive the merged range token from cached Parents.");
                Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
                Assert.AreEqual(mergedId, read.Headers.Session.Split(':')[0]);
                Assert.AreEqual(1, ranges.Count);
                ObservedRequest[] refresh = client.Observer.PartitionKeyRangeReads().ToArray();
                Assert.IsTrue(refresh.Length >= 2, "The refresh must drain the feed to a 304.");
                Assert.AreEqual(client.WarmETag, refresh[0].Header("If-None-Match"),
                    "The post-merge refresh must resume from the client's cached feed etag.");
                Assert.AreEqual(HttpStatusCode.NotModified, refresh[refresh.Length - 1].Status);
                this.TestContext.WriteLine(
                    $"Range {client.TokenRange} token {client.Token} -> merged {mergedId} read token {firstRead.SessionToken ?? "(none)"}.");
            }
        }

        private async Task<RangeClient> CreateRangeClientAsync(string itemId, string expectedRange)
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            await container.GetFeedRangesAsync(this.fixture.CancellationToken);
            string warmETag = LastNotModifiedETag(observer.PartitionKeyRangeReads());
            ItemResponse<JObject> read = await container.ReadItemAsync<JObject>(
                itemId, new PartitionKey(itemId), cancellationToken: this.fixture.CancellationToken);
            string[] session = read.Headers.Session.Split(new[] { ':' }, 2);
            Assert.AreEqual(expectedRange, session[0]);
            return new RangeClient(container, observer, itemId, session[0], session[1]) { WarmETag = warmETag };
        }

        private async Task<string> MergeAsync(string[] children)
        {
            JObject merge = await this.fixture.SendAsync(HttpMethod.Post,
                "databases/complexdb/containers/items/partitions/merge",
                new JObject { ["partitionIds"] = new JArray(children.Select(int.Parse)), ["progressionMode"] = "manual" },
                HttpStatusCode.Accepted);
            string mergeId = (string)merge["operationId"];
            await this.fixture.AdvanceAsync(mergeId);
            await this.fixture.AdvanceAsync(mergeId);
            string mergedId = (await this.fixture.WaitForSuccessAsync(mergeId))["into"].ToString();
            CollectionAssert.AreEquivalent(new[] { mergedId }, Ids(await this.fixture.ReadTopologyAsync()));
            return mergedId;
        }

        private static string LastNotModifiedETag(IReadOnlyList<ObservedRequest> reads)
        {
            Assert.IsTrue(reads.Count > 0, "The client must read the pkranges feed.");
            ObservedRequest last = reads[reads.Count - 1];
            Assert.AreEqual(HttpStatusCode.NotModified, last.Status);
            Assert.IsFalse(string.IsNullOrEmpty(last.ResponseETag));
            return last.ResponseETag;
        }

        private sealed record RangeClient(
            Container Container, ObservingHttpHandler Observer, string ItemId, string TokenRange, string Token)
        {
            internal string WarmETag { get; set; }
        }

        private static string[] Ids(JArray ranges) => ranges.Select(range => (string)range["id"]).ToArray();

        private static FeedIterator<JObject> ReadShared(Container container, string continuation = null)
        {
            return container.GetItemQueryIterator<JObject>(continuationToken: continuation,
                requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey("shared"), MaxItemCount = 2 });
        }

        private async Task<HashSet<string>> DrainSharedAsync(Container container, string continuation)
        {
            HashSet<string> ids = new HashSet<string>();
            using FeedIterator<JObject> iterator = ReadShared(container, continuation);
            int pages = 0;
            while (iterator.HasMoreResults)
            {
                Assert.IsTrue(++pages <= 6, "The continuation must finish within six pages.");
                foreach (JObject item in await iterator.ReadNextAsync(this.fixture.CancellationToken))
                {
                    Assert.AreEqual("shared", (string)item["pk"]);
                    Assert.IsTrue(ids.Add((string)item["id"]), "A continuation returned a duplicate item.");
                }
            }

            return ids;
        }
    }
}
