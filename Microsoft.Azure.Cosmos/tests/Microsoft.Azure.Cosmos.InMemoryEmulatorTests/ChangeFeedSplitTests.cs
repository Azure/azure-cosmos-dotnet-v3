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

    // Pull-model change feed across a real partition split on the owned host. A split answers the parent range with
    // 410/1002; the SDK must fan out to both children, each starting from the parent's continuation.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ChangeFeedSplitTests
    {
        private const int PageSize = 10;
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

        // G-CF-002-1
        [TestMethod]
        [Timeout(60000)]
        public async Task SplitDuringPullDrainFansOutWithParentContinuation()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            await this.CreateAsync(container, 0, 60);

            using FeedIterator<JObject> iterator = Incremental(container, ChangeFeedStartFrom.Beginning());
            HashSet<string> seen = new HashSet<string>();
            for (int page = 0; page < 2; page++)
            {
                FeedResponse<JObject> response = await iterator.ReadNextAsync(this.fixture.CancellationToken);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(PageSize, response.Count);
                AddUnique(seen, response);
            }

            HashSet<string> beforeSplit = new HashSet<string>(seen);
            (string parent, string[] children) = await this.fixture.SplitAsync();
            await this.CreateAsync(container, 60, 20);
            FeedResponse<JObject> last = await this.DrainAsync(iterator, seen);

            Assert.AreEqual(HttpStatusCode.NotModified, last.StatusCode);
            CollectionAssert.AreEquivalent(Ids(0, 80), seen.ToArray(), "Every write must be delivered exactly once.");
            IReadOnlyList<ObservedRequest> reads = observer.ChangeFeedReads(EmulatorControlFixture.ContainerId);
            ObservedRequest gone = reads.Single(request => request.Status == HttpStatusCode.Gone);
            Assert.AreEqual(1002, gone.SubStatus);
            Assert.AreEqual(parent, gone.Header("x-ms-documentdb-partitionkeyrangeid"));
            string parentContinuation = gone.Header("If-None-Match");
            Assert.IsFalse(string.IsNullOrEmpty(parentContinuation), "The parent read must resume from a continuation.");
            foreach (string child in children)
            {
                ObservedRequest[] childReads = reads
                    .Where(request => request.Header("x-ms-documentdb-partitionkeyrangeid") == child).ToArray();
                Assert.AreEqual(parentContinuation, childReads.First().Header("If-None-Match"),
                    $"Child {child} must start from the parent's continuation.");
                Assert.IsTrue(childReads.Any(request => request.Status == HttpStatusCode.OK), $"Child {child} must serve changes.");
            }

            // Negative control: starting the children from Beginning instead would redeliver the pre-split pages.
            (CosmosClient fresh, _) = this.fixture.CreateClient();
            HashSet<string> fromBeginning = new HashSet<string>();
            await this.DrainAsync(Incremental(fresh.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId),
                ChangeFeedStartFrom.Beginning()), fromBeginning);
            Assert.IsTrue(beforeSplit.IsSubsetOf(fromBeginning));
            this.TestContext.WriteLine($"Split {parent} -> [{string.Join(",", children)}]; 410/1002 on parent; " +
                $"children resumed from {parentContinuation}; delivered {seen.Count} unique items.");
        }

        // G-CF-001-2
        [TestMethod]
        [Timeout(60000)]
        public async Task TokenTakenBeforeSplitResumesAfterSplitWithoutLossOrDuplicates()
        {
            (CosmosClient client, ObservingHttpHandler warmObserver) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            await this.CreateAsync(container, 0, 50);

            HashSet<string> firstPages = new HashSet<string>();
            string firstPageToken = null;
            string token = null;
            using (FeedIterator<JObject> iterator = Incremental(container, ChangeFeedStartFrom.Beginning()))
            {
                for (int page = 0; page < 2; page++)
                {
                    FeedResponse<JObject> response = await iterator.ReadNextAsync(this.fixture.CancellationToken);
                    Assert.AreEqual(PageSize, response.Count);
                    AddUnique(firstPages, response);
                    firstPageToken ??= response.ContinuationToken;
                    token = response.ContinuationToken;
                }
            }

            string tokenContinuation = (string)JObject.Parse(token).SelectToken("Continuation[0].State.value");
            Assert.IsFalse(string.IsNullOrEmpty(tokenContinuation), token);
            (string parent, string[] children) = await this.fixture.SplitAsync();
            await this.CreateAsync(container, 50, 20);

            // A new client loads the post-split topology and resolves the token's range straight to the children.
            (CosmosClient resumed, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container resumedContainer = resumed.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            HashSet<string> rest = new HashSet<string>();
            FeedResponse<JObject> last = await this.DrainAsync(
                Incremental(resumedContainer, ChangeFeedStartFrom.ContinuationToken(token)), rest);

            Assert.AreEqual(HttpStatusCode.NotModified, last.StatusCode);
            Assert.IsFalse(firstPages.Overlaps(rest), "The resumed feed must not redeliver items before the token.");
            CollectionAssert.AreEquivalent(Ids(0, 70), firstPages.Concat(rest).ToArray());
            AssertChildrenStartFrom(observer.ChangeFeedReads(EmulatorControlFixture.ContainerId), parent, children, tokenContinuation);

            // The pre-split client still caches the parent, so it must take the real 410/1002 path to the same result.
            warmObserver.Clear();
            HashSet<string> warmRest = new HashSet<string>();
            await this.DrainAsync(Incremental(container, ChangeFeedStartFrom.ContinuationToken(token)), warmRest);
            CollectionAssert.AreEquivalent(rest.ToArray(), warmRest.ToArray());
            IReadOnlyList<ObservedRequest> warmReads = warmObserver.ChangeFeedReads(EmulatorControlFixture.ContainerId);
            ObservedRequest gone = warmReads.Single(request => request.Status == HttpStatusCode.Gone);
            Assert.AreEqual(1002, gone.SubStatus);
            Assert.AreEqual(parent, gone.Header("x-ms-documentdb-partitionkeyrangeid"));
            Assert.AreEqual(tokenContinuation, gone.Header("If-None-Match"));
            AssertChildrenStartFrom(warmReads.Where(request => request != gone).ToArray(), parent, children, tokenContinuation);

            // Negative control: an earlier token must yield the second page again, so the assertions above discriminate.
            HashSet<string> fromFirstPage = new HashSet<string>();
            await this.DrainAsync(Incremental(resumedContainer, ChangeFeedStartFrom.ContinuationToken(firstPageToken)), fromFirstPage);
            Assert.AreEqual(60, fromFirstPage.Count);
            Assert.IsTrue(firstPages.Overlaps(fromFirstPage));
            this.TestContext.WriteLine($"Pre-split token {tokenContinuation} resumed across split of {parent}: {rest.Count} new items " +
                "on a new client and via 410/1002 on the warm client.");
        }

        private static void AssertChildrenStartFrom(
            IReadOnlyList<ObservedRequest> reads, string parent, string[] children, string continuation)
        {
            Assert.IsFalse(reads.Any(request => request.Header("x-ms-documentdb-partitionkeyrangeid") == parent),
                "No read may target the retired parent.");
            foreach (string child in children)
            {
                ObservedRequest[] childReads = reads
                    .Where(request => request.Header("x-ms-documentdb-partitionkeyrangeid") == child).ToArray();
                Assert.IsTrue(childReads.Length > 0, $"Child {child} must be read.");
                Assert.AreEqual(continuation, childReads.First().Header("If-None-Match"),
                    $"Child {child} must start from the parent's continuation.");
            }
        }

        internal static FeedIterator<JObject> Incremental(Container container, ChangeFeedStartFrom start)
        {
            return container.GetChangeFeedIterator<JObject>(start, ChangeFeedMode.Incremental,
                new ChangeFeedRequestOptions { PageSizeHint = PageSize });
        }

        internal static string[] Ids(int start, int count)
        {
            return Enumerable.Range(start, count).Select(index => "cf-" + index).ToArray();
        }

        internal static void AddUnique(HashSet<string> seen, FeedResponse<JObject> response)
        {
            foreach (JObject item in response)
            {
                Assert.IsTrue(seen.Add((string)item["id"]), $"Duplicate change feed item {item["id"]}.");
            }
        }

        private async Task<FeedResponse<JObject>> DrainAsync(FeedIterator<JObject> iterator, HashSet<string> seen)
        {
            using (iterator)
            {
                for (int page = 0; page < 30; page++)
                {
                    FeedResponse<JObject> response = await iterator.ReadNextAsync(this.fixture.CancellationToken);
                    AddUnique(seen, response);
                    if (response.StatusCode == HttpStatusCode.NotModified)
                    {
                        return response;
                    }

                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
            }

            throw new AssertFailedException("The change feed did not reach 304 within 30 pages.");
        }

        private async Task CreateAsync(Container container, int start, int count)
        {
            foreach (string id in Ids(start, count))
            {
                await container.CreateItemAsync(new JObject { ["id"] = id, ["pk"] = "pk-" + id }, new PartitionKey("pk-" + id),
                    cancellationToken: this.fixture.CancellationToken);
            }
        }
    }
}
