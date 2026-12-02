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

    // The 304 continuation contract of the pull-model change feed on the owned host: a drained feed ends in an explicit
    // 304 whose token resumes exactly after the last delivered change, across one or several physical ranges.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ChangeFeedContinuationTests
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

        // G-CF-007-1
        [TestMethod]
        [Timeout(60000)]
        public async Task NotModifiedCarriesResumableContinuation()
        {
            Container container = this.NewContainer();
            await this.CreateAsync(container, 0, 25);
            HashSet<string> seen = new HashSet<string>();
            using FeedIterator<JObject> iterator = ChangeFeedSplitTests.Incremental(container, ChangeFeedStartFrom.Beginning());
            FeedResponse<JObject> notModified = await this.DrainToNotModifiedAsync(iterator, seen);

            Assert.AreEqual(HttpStatusCode.NotModified, notModified.StatusCode);
            Assert.AreEqual(0, notModified.Count);
            Assert.IsFalse(string.IsNullOrEmpty(notModified.ContinuationToken));
            Assert.IsTrue(iterator.HasMoreResults);
            CollectionAssert.AreEquivalent(ChangeFeedSplitTests.Ids(0, 25), seen.ToArray());

            Container resumedContainer = this.NewContainer();
            using (FeedIterator<JObject> resumed = ChangeFeedSplitTests.Incremental(resumedContainer,
                ChangeFeedStartFrom.ContinuationToken(notModified.ContinuationToken)))
            {
                FeedResponse<JObject> again = await resumed.ReadNextAsync(this.fixture.CancellationToken);
                Assert.AreEqual(HttpStatusCode.NotModified, again.StatusCode);
                Assert.AreEqual(0, again.Count);
                Assert.IsFalse(string.IsNullOrEmpty(again.ContinuationToken));
            }

            // Negative control: one write after the 304 must make the same token return exactly that item.
            await this.CreateAsync(container, 25, 1);
            HashSet<string> after = new HashSet<string>();
            await this.DrainToNotModifiedAsync(ChangeFeedSplitTests.Incremental(resumedContainer,
                ChangeFeedStartFrom.ContinuationToken(notModified.ContinuationToken)), after);
            CollectionAssert.AreEquivalent(ChangeFeedSplitTests.Ids(25, 1), after.ToArray());
            this.TestContext.WriteLine($"304 token {notModified.ContinuationToken}");
        }

        // G-CF-007-2
        [TestMethod]
        [Timeout(60000)]
        public async Task BeginningDrainOverSplitContainerEndsInNotModifiedCoveringEveryRange()
        {
            Container writer = this.NewContainer();
            await this.CreateAsync(writer, 0, 20);
            (_, string[] children) = await this.fixture.SplitAsync();
            await this.CreateAsync(writer, 20, 20);

            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            HashSet<string> seen = new HashSet<string>();
            FeedResponse<JObject> notModified = await this.DrainToNotModifiedAsync(
                ChangeFeedSplitTests.Incremental(container, ChangeFeedStartFrom.Beginning()), seen);

            Assert.AreEqual(HttpStatusCode.NotModified, notModified.StatusCode);
            CollectionAssert.AreEquivalent(ChangeFeedSplitTests.Ids(0, 40), seen.ToArray());
            IReadOnlyList<ObservedRequest> reads = observer.ChangeFeedReads(EmulatorControlFixture.ContainerId);
            foreach (string child in children)
            {
                Assert.IsTrue(reads.Any(request => request.Header("x-ms-documentdb-partitionkeyrangeid") == child
                    && request.Status == HttpStatusCode.NotModified), $"Range {child} must report its own 304.");
            }

            JArray ranges = (JArray)JObject.Parse(notModified.ContinuationToken)["Continuation"];
            Assert.AreEqual(children.Length, ranges.Count, notModified.ContinuationToken);
            string[] bounds = ranges.SelectMany(range => new[] { (string)range.SelectToken("FeedRange.value.min"),
                (string)range.SelectToken("FeedRange.value.max") }).OrderBy(bound => bound, System.StringComparer.Ordinal).ToArray();
            Assert.AreEqual(string.Empty, bounds.First());
            Assert.AreEqual("FF", bounds.Last());
            Assert.AreEqual(bounds[1], bounds[2], "The token's ranges must be contiguous: " + string.Join(",", bounds));
            Assert.IsTrue(ranges.All(range => !string.IsNullOrEmpty((string)range.SelectToken("State.value"))),
                "Every range must carry its own etag state: " + notModified.ContinuationToken);

            Container fresh = this.NewContainer();
            using (FeedIterator<JObject> resumed = ChangeFeedSplitTests.Incremental(fresh,
                ChangeFeedStartFrom.ContinuationToken(notModified.ContinuationToken)))
            {
                FeedResponse<JObject> again = await resumed.ReadNextAsync(this.fixture.CancellationToken);
                Assert.AreEqual(HttpStatusCode.NotModified, again.StatusCode);
                Assert.AreEqual(0, again.Count);
            }

            // Negative control: a fresh Beginning iterator over the same ranges must return data, not 304.
            using FeedIterator<JObject> beginning = ChangeFeedSplitTests.Incremental(fresh, ChangeFeedStartFrom.Beginning());
            FeedResponse<JObject> first = await beginning.ReadNextAsync(this.fixture.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            Assert.IsTrue(first.Count > 0);
            this.TestContext.WriteLine($"304 token over [{string.Join(",", children)}]: {notModified.ContinuationToken}");
        }

        // G-CF-008-1
        [TestMethod]
        [Timeout(60000)]
        public async Task ResumeFromNotModifiedOverSplitContainerReturnsExactlyNewIds()
        {
            Container container = this.NewContainer();
            await this.CreateAsync(container, 0, 20);
            (_, string[] children) = await this.fixture.SplitAsync();

            HashSet<string> initial = new HashSet<string>();
            FeedResponse<JObject> notModified = await this.DrainToNotModifiedAsync(
                ChangeFeedSplitTests.Incremental(container, ChangeFeedStartFrom.Beginning()), initial);
            CollectionAssert.AreEquivalent(ChangeFeedSplitTests.Ids(0, 20), initial.ToArray());
            string token = notModified.ContinuationToken;

            for (int round = 0; round < 2; round++)
            {
                int start = 20 + (round * 15);
                await this.CreateAsync(container, start, 15);
                (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
                HashSet<string> resumed = new HashSet<string>();
                notModified = await this.DrainToNotModifiedAsync(ChangeFeedSplitTests.Incremental(
                    client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId),
                    ChangeFeedStartFrom.ContinuationToken(token)), resumed);

                CollectionAssert.AreEquivalent(ChangeFeedSplitTests.Ids(start, 15), resumed.ToArray(),
                    $"Round {round} must return exactly the ids written after the 304.");
                CollectionAssert.IsSubsetOf(children, observer.ChangeFeedReads(EmulatorControlFixture.ContainerId)
                    .Where(request => request.Status == HttpStatusCode.OK)
                    .Select(request => request.Header("x-ms-documentdb-partitionkeyrangeid")).Distinct().ToArray(),
                    "The new ids must come from both ranges.");
                Assert.AreNotEqual(token, notModified.ContinuationToken);
                token = notModified.ContinuationToken;
            }

            // Negative control: a Beginning drain replays every earlier id, which the resumed rounds must not.
            HashSet<string> replay = new HashSet<string>();
            await this.DrainToNotModifiedAsync(ChangeFeedSplitTests.Incremental(this.NewContainer(), ChangeFeedStartFrom.Beginning()), replay);
            CollectionAssert.AreEquivalent(ChangeFeedSplitTests.Ids(0, 50), replay.ToArray());
            this.TestContext.WriteLine($"Two exact-id resumes over [{string.Join(",", children)}]; final token {token}");
        }

        private Container NewContainer()
        {
            (CosmosClient client, _) = this.fixture.CreateClient();
            return client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
        }

        private async Task<FeedResponse<JObject>> DrainToNotModifiedAsync(FeedIterator<JObject> iterator, HashSet<string> seen)
        {
            for (int page = 0; page < 30; page++)
            {
                FeedResponse<JObject> response = await iterator.ReadNextAsync(this.fixture.CancellationToken);
                ChangeFeedSplitTests.AddUnique(seen, response);
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return response;
                }

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }

            throw new AssertFailedException("The change feed did not reach 304 within 30 pages.");
        }

        private async Task CreateAsync(Container container, int start, int count)
        {
            foreach (string id in ChangeFeedSplitTests.Ids(start, count))
            {
                await container.CreateItemAsync(new JObject { ["id"] = id, ["pk"] = "pk-" + id }, new PartitionKey("pk-" + id),
                    cancellationToken: this.fixture.CancellationToken);
            }
        }
    }
}
