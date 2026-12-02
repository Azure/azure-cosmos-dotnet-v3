//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Uses the host's per-partition 400 RU/s one-second budget, which answers 429/3200 with x-ms-retry-after-ms.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ThrottlingRetryTests
    {
        private const int MaxWrites = 200;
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

            CosmosException throttled = null;
            int calls = 0;
            while (throttled == null && calls < MaxWrites)
            {
                calls++;
                try
                {
                    await container.CreateItemAsync(new JObject { ["id"] = "burst-" + calls, ["pk"] = "burst" },
                        new PartitionKey("burst"), cancellationToken: this.fixture.CancellationToken);
                }
                catch (CosmosException error)
                {
                    throttled = error;
                }
            }

            Assert.IsNotNull(throttled, $"The 400 RU/s budget must throttle within {MaxWrites} serial creates.");
            Assert.AreEqual((HttpStatusCode)429, throttled.StatusCode);
            Assert.AreEqual(3200, throttled.SubStatusCode);
            Assert.IsTrue(throttled.RetryAfter > TimeSpan.Zero, "The host retry-after must be surfaced.");
            ObservedRequest[] posts = observer.Documents(EmulatorControlFixture.ContainerId)
                .Where(request => request.Method == HttpMethod.Post).ToArray();
            Assert.AreEqual(calls, posts.Length, "No rate-limited write may be retried.");
            Assert.AreEqual(1, posts.Count(post => (int)post.Status == 429));
            Assert.AreEqual(3200, posts.Last().SubStatus);
            this.TestContext.WriteLine($"{mode}: first 429/3200 at call {calls}; retryAfter={throttled.RetryAfter}; wire POSTs={posts.Length}.");
        }

        // G-DIAG-005-1
        [TestMethod]
        [Timeout(60000)]
        public async Task RateLimitedExceptionCarriesDiagnosticFields()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(
                options: new CosmosClientOptions { MaxRetryAttemptsOnRateLimitedRequests = 0 });
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            CosmosException throttled = null;
            int calls = 0;
            while (throttled == null && calls < MaxWrites)
            {
                calls++;
                try
                {
                    await container.CreateItemAsync(new JObject { ["id"] = "fields-" + calls, ["pk"] = "fields" },
                        new PartitionKey("fields"), cancellationToken: this.fixture.CancellationToken);
                }
                catch (CosmosException error)
                {
                    throttled = error;
                }
            }

            Assert.IsNotNull(throttled, $"The 400 RU/s budget must throttle within {MaxWrites} serial creates.");
            Assert.AreEqual((HttpStatusCode)429, throttled.StatusCode);
            Assert.AreEqual(3200, throttled.SubStatusCode);
            Assert.IsTrue(throttled.RetryAfter > TimeSpan.Zero, "The host retry-after must be surfaced.");
            Assert.IsTrue(throttled.RequestCharge >= 0);
            Assert.IsFalse(string.IsNullOrEmpty(throttled.ActivityId));
            ObservedRequest rejected = observer.Documents(EmulatorControlFixture.ContainerId)
                .Single(request => request.Method == HttpMethod.Post && (int)request.Status == 429);
            Assert.AreEqual(rejected.Header("x-ms-activity-id"), throttled.ActivityId,
                "The exception must carry the activity id of the throttled exchange.");
            Assert.IsNotNull(throttled.Diagnostics);
            string diagnostics = throttled.Diagnostics.ToString();
            Assert.IsFalse(string.IsNullOrEmpty(diagnostics));
            StringAssert.Contains(throttled.ToString(), diagnostics);
            this.TestContext.WriteLine($"429/3200 at call {calls}; retryAfter={throttled.RetryAfter}; " +
                $"activityId={throttled.ActivityId}; charge={throttled.RequestCharge}.");
        }

        [TestMethod]
        [Timeout(60000)]
        public async Task RateLimitedWritesAreRetriedAfterHostDelay()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient(options: new CosmosClientOptions
            {
                MaxRetryAttemptsOnRateLimitedRequests = 9,
                MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(20),
            });
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            const int writes = 120;
            int retried = 0;
            for (int index = 0; index < writes; index++)
            {
                ItemResponse<JObject> created = await container.CreateItemAsync(
                    new JObject { ["id"] = "steady-" + index, ["pk"] = "steady" },
                    new PartitionKey("steady"), cancellationToken: this.fixture.CancellationToken);
                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                retried += created.Diagnostics.GetFailedRequestCount();
            }

            ObservedRequest[] posts = observer.Documents(EmulatorControlFixture.ContainerId)
                .Where(request => request.Method == HttpMethod.Post).ToArray();
            ObservedRequest[] throttled = posts.Where(post => (int)post.Status == 429).ToArray();
            Assert.IsTrue(throttled.Length > 0, "The burst must exceed the one-second RU budget.");
            Assert.IsTrue(throttled.All(post => post.SubStatus == 3200));
            Assert.AreEqual(writes, posts.Count(post => post.Status == HttpStatusCode.Created));
            Assert.AreEqual(writes + throttled.Length, posts.Length, "Every 429 must be followed by exactly one retry.");
            this.TestContext.WriteLine($"{writes} creates succeeded; wire 429/3200={throttled.Length}; " +
                $"diagnostics failed requests={retried}; wire POSTs={posts.Length}.");
        }
    }
}
