//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ThrottlingRetryTests
    {
        // The host charges about 372 RU for this write: too much for either 200-RU child,
        // but less than the merged range's 400-RU budget even in a fresh window.
        private const int PayloadSize = 40 * 1024;
        private const string ItemId = "large-item";
        private EmulatorControlFixture fixture;
        public TestContext TestContext { get; set; }

        [TestInitialize]
        public async Task InitializeAsync()
        {
            this.fixture = await EmulatorControlFixture.StartAsync("emulator-throttling-config.json");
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
        [DataRow("no-attempts")]
        [DataRow("no-wait-time")]
        [Timeout(60000)]
        public async Task RateLimitedWriteSurfacesWhenRetriesAreDisabled(string mode)
        {
            CosmosClientOptions options = mode == "no-attempts"
                ? new CosmosClientOptions { MaxRetryAttemptsOnRateLimitedRequests = 0 }
                : new CosmosClientOptions { MaxRetryAttemptsOnRateLimitedRequests = 9, MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.Zero };
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(options: options);
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);

            CosmosException throttled = await Assert.ThrowsExceptionAsync<CosmosException>(() => this.CreateAsync(container));
            ObservedRequest[] posts = Writes(observer);
            Assert.AreEqual(1, posts.Length, "The SDK must not retry the rate-limited write.");
            AssertThrottle(posts[0], throttled);
            this.TestContext.WriteLine($"{mode}: one wire POST returned 429/3200; retryAfter={throttled.RetryAfter}.");
        }

        // G-DIAG-005-1
        [TestMethod]
        [Timeout(60000)]
        public async Task RateLimitedExceptionCarriesDiagnosticFields()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(
                options: new CosmosClientOptions { MaxRetryAttemptsOnRateLimitedRequests = 0 });
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            CosmosException throttled = await Assert.ThrowsExceptionAsync<CosmosException>(() => this.CreateAsync(container));
            ObservedRequest rejected = Writes(observer).Single();
            AssertThrottle(rejected, throttled);
            Assert.IsTrue(throttled.RequestCharge >= 0);
            Assert.IsFalse(string.IsNullOrEmpty(throttled.ActivityId));
            Assert.AreEqual(rejected.ResponseActivityId, throttled.ActivityId,
                "The exception must carry the activity id of the throttled exchange.");
            Assert.IsNotNull(throttled.Diagnostics);
            string diagnostics = throttled.Diagnostics.ToString();
            Assert.IsFalse(string.IsNullOrEmpty(diagnostics));
            StringAssert.Contains(throttled.ToString(), diagnostics);
            this.TestContext.WriteLine($"429/3200 from one wire POST; retryAfter={throttled.RetryAfter}; " +
                $"activityId={throttled.ActivityId}; charge={throttled.RequestCharge}.");
        }

        [TestMethod]
        [Timeout(60000)]
        public async Task RateLimitedWriteRetriesAndSucceedsAfterCapacityIncreases()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(options: new CosmosClientOptions
            {
                MaxRetryAttemptsOnRateLimitedRequests = 9,
                MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(20),
            });
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            string[] ranges = (await this.fixture.ReadTopologyAsync()).Select(range => (string)range["id"]).ToArray();
            Assert.AreEqual(2, ranges.Length);
            string mergedId = null;
            observer.BeforeSend = async (request, _) =>
            {
                if (request.Method != HttpMethod.Post || !request.RequestUri.AbsolutePath.EndsWith("/docs", StringComparison.Ordinal))
                {
                    return;
                }

                ObservedRequest first = Writes(observer).SingleOrDefault();
                if (first != null)
                {
                    AssertThrottle(first);
                    mergedId = await this.fixture.MergeAsync(ranges);
                }
            };

            ItemResponse<JObject> created = await this.CreateAsync(container);
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            Assert.AreEqual(ItemId, (string)created.Resource["id"]);
            Assert.IsTrue(created.RequestCharge > 200 && created.RequestCharge <= 400,
                $"The write must exceed one child's budget but fit the merged range's budget: {created.RequestCharge} RU.");
            Assert.IsNotNull(mergedId, "A first-attempt success does not exercise retries.");
            Assert.AreEqual(mergedId, created.Headers.Session.Split(':')[0]);
            ObservedRequest[] posts = Writes(observer);
            CollectionAssert.AreEqual(new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.Created },
                posts.Select(post => post.Status).ToArray());
            ItemResponse<JObject> persisted = await container.ReadItemAsync<JObject>(
                ItemId, new PartitionKey(ItemId), cancellationToken: this.fixture.CancellationToken);
            Assert.AreEqual(PayloadSize, ((string)persisted.Resource["payload"]).Length);
            this.TestContext.WriteLine($"One create: 429/3200 -> 201 on range {mergedId}; charge={created.RequestCharge} RU.");
        }

        private Task<ItemResponse<JObject>> CreateAsync(Container container)
        {
            return container.CreateItemAsync(
                new JObject { ["id"] = ItemId, ["pk"] = ItemId, ["payload"] = new string('x', PayloadSize) },
                new PartitionKey(ItemId),
                cancellationToken: this.fixture.CancellationToken);
        }

        private static ObservedRequest[] Writes(ObservingHttpHandler observer)
        {
            return observer.Documents(EmulatorControlFixture.ContainerId).Where(request => request.Method == HttpMethod.Post).ToArray();
        }

        private static void AssertThrottle(ObservedRequest rejected, CosmosException error = null)
        {
            Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.Status);
            Assert.AreEqual(3200, rejected.SubStatus);
            Assert.IsTrue(int.TryParse(rejected.ResponseRetryAfterMs, NumberStyles.None, CultureInfo.InvariantCulture, out int retryAfter)
                && retryAfter > 0, $"Expected a positive host retry-after, got '{rejected.ResponseRetryAfterMs}'.");
            if (error != null)
            {
                Assert.AreEqual(rejected.Status, error.StatusCode);
                Assert.AreEqual(rejected.SubStatus, error.SubStatusCode);
                Assert.AreEqual((TimeSpan?)TimeSpan.FromMilliseconds(retryAfter), error.RetryAfter);
            }
        }
    }
}
