//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Change feed processor against a real lease container on the owned host. Lease documents are read back from the
    // host, so lease handoff and ownership are asserted on persisted state rather than on processor internals.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class ChangeFeedProcessorTests
    {
        private const string LeaseContainerId = "leases";
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
        private EmulatorControlFixture fixture;
        public TestContext TestContext { get; set; }

        [TestInitialize]
        public async Task InitializeAsync()
        {
            this.fixture = await EmulatorControlFixture.StartAsync(timeout: TimeSpan.FromSeconds(90));
        }

        [TestCleanup]
        public async Task CleanupAsync()
        {
            if (this.fixture != null)
            {
                await this.fixture.DisposeAsync();
            }
        }

        // G-CF-011-1
        [TestMethod]
        [Timeout(120000)]
        public async Task ProcessorHandlesRealSplitWithChildLeases()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container items = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            Container leases = client.GetContainer(EmulatorControlFixture.DatabaseId, LeaseContainerId);
            ConcurrentQueue<string> delivered = new ConcurrentQueue<string>();
            ChangeFeedProcessor processor = Build(items, leases, "A", delivered,
                acquire: TimeSpan.FromSeconds(1), expiration: TimeSpan.FromSeconds(60), renew: TimeSpan.FromSeconds(10));
            await processor.StartAsync();
            try
            {
                await this.WaitForNotModifiedAsync(observer, "0", baseline: true);
                await this.CreateAsync(items, 0, 30);
                await this.WaitUntilAsync(() => Task.FromResult(Covers(delivered, 0, 30)), "the first 30 items to be delivered");
                observer.Clear();
                string parentContinuation = await this.WaitForCheckpointAsync(observer, leases, "0");

                // Control before the split: one parent lease and no Gone; these flip only if the split path ran.
                JObject[] before = await ReadLeasesAsync(leases);
                CollectionAssert.AreEqual(new[] { "0" }, before.Select(lease => (string)lease["LeaseToken"]).ToArray());
                Assert.AreEqual("A", (string)before[0]["Owner"]);
                Assert.IsFalse(observer.ChangeFeedReads(EmulatorControlFixture.ContainerId).Any(r => r.Status == HttpStatusCode.Gone));

                observer.Clear();
                (string parent, string[] children) = await this.fixture.SplitAsync();
                Assert.AreEqual("0", parent);
                await this.CreateAsync(items, 30, 30);
                await this.WaitUntilAsync(async () => Covers(delivered, 0, 60) && (await ReadLeasesAsync(leases))
                    .Select(lease => (string)lease["LeaseToken"]).OrderBy(id => id).SequenceEqual(children.OrderBy(id => id)),
                    "all 60 items to be delivered and child leases to replace the parent");

                JObject[] after = await ReadLeasesAsync(leases);
                Assert.IsTrue(after.All(lease => (string)lease["Owner"] == "A"), string.Join(", ", after.Select(l => l["Owner"])));
                IReadOnlyList<ObservedRequest> reads = observer.ChangeFeedReads(EmulatorControlFixture.ContainerId);
                ObservedRequest gone = reads.First(request => request.Status == HttpStatusCode.Gone);
                Assert.AreEqual(1002, gone.SubStatus);
                Assert.AreEqual(parent, gone.Header("x-ms-documentdb-partitionkeyrangeid"));
                Assert.AreEqual(parentContinuation, gone.Header("If-None-Match"));
                foreach (string child in children)
                {
                    ObservedRequest first = reads.First(request => request.Header("x-ms-documentdb-partitionkeyrangeid") == child);
                    Assert.AreEqual(parentContinuation, first.Header("If-None-Match"),
                        $"Child lease {child} must start from the parent's last checkpoint.");
                }

                // The parent checkpoint was confirmed before the split, so the at-least-once replay bound is zero here.
                string[] duplicates = delivered.GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
                Assert.AreEqual(0, duplicates.Length, "Replayed past a confirmed checkpoint: " + string.Join(",", duplicates));
                this.TestContext.WriteLine($"Lease {parent} -> [{string.Join(",", children)}] from checkpoint {parentContinuation}; " +
                    $"{delivered.Count} deliveries.");
            }
            finally
            {
                await processor.StopAsync();
            }
        }

        // G-CF-008L-1
        [TestMethod]
        [Timeout(120000)]
        public async Task ExpiredLeaseIsTakenOverBySecondInstance()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container items = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            Container leases = client.GetContainer(EmulatorControlFixture.DatabaseId, LeaseContainerId);

            // A single lease keeps the equal-partition strategy from stealing: with one lease and two instances the target
            // is one each, so a second instance can only take the lease once it has expired.
            ConcurrentQueue<string> deliveredByA = new ConcurrentQueue<string>();
            ChangeFeedProcessor a = Build(items, leases, "A", deliveredByA,
                acquire: TimeSpan.FromMinutes(10), expiration: TimeSpan.FromSeconds(60), renew: TimeSpan.FromMinutes(10));
            List<ChangeFeedProcessor> running = new List<ChangeFeedProcessor> { a };
            await a.StartAsync();
            try
            {
                await this.WaitForNotModifiedAsync(observer, "0", baseline: true);
                Assert.AreEqual("A", (string)(await ReadLeasesAsync(leases)).Single()["Owner"]);
                await this.CreateAsync(items, 0, 10);
                await this.WaitUntilAsync(() => Task.FromResult(Covers(deliveredByA, 0, 10)), "A to deliver the first 10 items");
                observer.Clear();
                await this.WaitForCheckpointAsync(observer, leases, "0");

                // Negative control: an instance whose expiration interval exceeds the lease age must leave A's lease alone.
                ChangeFeedProcessor patient = Build(items, leases, "B-patient", new ConcurrentQueue<string>(),
                    acquire: TimeSpan.FromMilliseconds(500), expiration: TimeSpan.FromSeconds(60), renew: TimeSpan.FromSeconds(1));
                await patient.StartAsync();
                await Task.Delay(TimeSpan.FromSeconds(5), this.fixture.CancellationToken);
                JObject held = (await ReadLeasesAsync(leases)).Single();
                await patient.StopAsync();
                Assert.AreEqual("A", (string)held["Owner"], "A lease younger than the acquirer's expiration must not move.");
                long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)held["_ts"];
                Assert.IsTrue(age > 3, $"The lease must be older than B's 3s expiration interval (age {age}s).");

                ConcurrentQueue<string> deliveredByB = new ConcurrentQueue<string>();
                ChangeFeedProcessor b = Build(items, leases, "B", deliveredByB,
                    acquire: TimeSpan.FromMilliseconds(500), expiration: TimeSpan.FromSeconds(3), renew: TimeSpan.FromSeconds(1));
                running.Add(b);
                Stopwatch takeover = Stopwatch.StartNew();
                await b.StartAsync();
                await this.WaitUntilAsync(async () => (string)(await ReadLeasesAsync(leases)).Single()["Owner"] == "B",
                    "B to take over A's expired lease");
                Assert.IsTrue(takeover.Elapsed < TimeSpan.FromSeconds(10), $"Takeover took {takeover.Elapsed}.");

                await this.CreateAsync(items, 10, 20);
                await this.WaitUntilAsync(() => Task.FromResult(Covers(deliveredByB, 10, 20)),
                    "B to deliver every item written after the takeover");
                Assert.AreEqual("B", (string)(await ReadLeasesAsync(leases)).Single()["Owner"], "A must not reclaim the lease.");
                this.TestContext.WriteLine($"B took the lease after {takeover.Elapsed}; A delivered {deliveredByA.Count}, " +
                    $"B delivered {deliveredByB.Count}.");
            }
            finally
            {
                foreach (ChangeFeedProcessor processor in running)
                {
                    await processor.StopAsync();
                }
            }
        }

        // G-CF-008L-1 (two-range / all-leases). With two leases and two live instances the equal-partition target is one each,
        // so balancing alone moves at most one lease (and a non-expired instance steals exactly one). B owning every lease
        // therefore requires both of A's leases to have expired by B's 3s interval. A acquires only at start (10 min
        // acquire interval); a short A acquire interval would make A legitimately steal one lease back from B.
        [TestMethod]
        [Timeout(120000)]
        public async Task ExpiredLeasesOnBothRangesAreAllTakenOverBySecondInstance()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container items = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            Container leases = client.GetContainer(EmulatorControlFixture.DatabaseId, LeaseContainerId);
            (_, string[] children) = await this.fixture.SplitAsync();
            Assert.AreEqual(2, children.Length);
            string[] ranges = children.OrderBy(id => id).ToArray();

            ConcurrentQueue<string> deliveredByA = new ConcurrentQueue<string>();
            ChangeFeedProcessor a = Build(items, leases, "A", deliveredByA,
                acquire: TimeSpan.FromMinutes(10), expiration: TimeSpan.FromSeconds(60), renew: TimeSpan.FromMinutes(10));
            List<ChangeFeedProcessor> running = new List<ChangeFeedProcessor> { a };
            await a.StartAsync();
            try
            {
                foreach (string range in ranges)
                {
                    await this.WaitForNotModifiedAsync(observer, range, baseline: true);
                }

                JObject[] initial = await ReadLeasesAsync(leases);
                CollectionAssert.AreEqual(ranges, initial.Select(lease => (string)lease["LeaseToken"]).ToArray());
                Assert.IsTrue(initial.All(lease => (string)lease["Owner"] == "A"), string.Join(", ", initial.Select(l => l["Owner"])));
                await this.CreateAsync(items, 0, 10);
                await this.WaitUntilAsync(() => Task.FromResult(Covers(deliveredByA, 0, 10)), "A to deliver the first 10 items");
                await this.WaitUntilAsync(async () => (await ReadLeasesAsync(leases)).All(lease =>
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)lease["_ts"] > 3),
                    "both of A's leases to be older than B's 3s expiration interval");
                JObject[] aged = await ReadLeasesAsync(leases);
                Assert.IsTrue(aged.All(lease => (string)lease["Owner"] == "A"), "A must still own both leases before B starts.");

                ConcurrentQueue<string> deliveredByB = new ConcurrentQueue<string>();
                ChangeFeedProcessor b = Build(items, leases, "B", deliveredByB,
                    acquire: TimeSpan.FromSeconds(1), expiration: TimeSpan.FromSeconds(3), renew: TimeSpan.FromSeconds(1));
                running.Add(b);
                Stopwatch takeover = Stopwatch.StartNew();
                await b.StartAsync();
                await this.WaitUntilAsync(async () =>
                {
                    JObject[] owned = await ReadLeasesAsync(leases);
                    return owned.Select(lease => (string)lease["LeaseToken"]).SequenceEqual(ranges)
                        && owned.All(lease => (string)lease["Owner"] == "B");
                }, "B to own both child leases");
                Assert.IsTrue(takeover.Elapsed < TimeSpan.FromSeconds(15), $"Takeover took {takeover.Elapsed}.");

                string[] writtenRanges = await this.CreateAsync(items, 10, 20);
                CollectionAssert.AreEquivalent(ranges, writtenRanges.Distinct().ToArray(),
                    "Post-takeover writes must reach both child ranges.");
                await this.WaitUntilAsync(() => Task.FromResult(Covers(deliveredByB, 10, 20)),
                    "B to deliver every post-takeover item from both child ranges");
                JObject[] final = await ReadLeasesAsync(leases);
                CollectionAssert.AreEqual(ranges, final.Select(lease => (string)lease["LeaseToken"]).ToArray());
                Assert.IsTrue(final.All(lease => (string)lease["Owner"] == "B"), "A must not reclaim either lease.");
                this.TestContext.WriteLine($"B took leases [{string.Join(",", ranges)}] after {takeover.Elapsed}; " +
                    $"A delivered {deliveredByA.Count}, B delivered {deliveredByB.Count}.");
            }
            finally
            {
                foreach (ChangeFeedProcessor processor in running)
                {
                    await processor.StopAsync();
                }
            }
        }

        private static ChangeFeedProcessor Build(Container items, Container leases, string instance, ConcurrentQueue<string> delivered,
            TimeSpan acquire, TimeSpan expiration, TimeSpan renew)
        {
            return items.GetChangeFeedProcessorBuilder<JObject>("cfp", (ChangeFeedProcessorContext context,
                    IReadOnlyCollection<JObject> changes, System.Threading.CancellationToken token) =>
                {
                    foreach (JObject change in changes)
                    {
                        delivered.Enqueue((string)change["id"]);
                    }

                    return Task.CompletedTask;
                })
                .WithInstanceName(instance)
                .WithLeaseContainer(leases)
                .WithPollInterval(PollInterval)
                .WithMaxItems(10)
                .WithLeaseConfiguration(acquire, expiration, renew)
                .Build();
        }

        private static bool Covers(ConcurrentQueue<string> delivered, int start, int count)
        {
            return !ChangeFeedSplitTests.Ids(start, count).Except(delivered).Any();
        }

        private static async Task<JObject[]> ReadLeasesAsync(Container leases)
        {
            List<JObject> result = new List<JObject>();
            using FeedIterator<JObject> iterator = leases.GetItemQueryIterator<JObject>("SELECT * FROM c");
            while (iterator.HasMoreResults)
            {
                result.AddRange(await iterator.ReadNextAsync());
            }

            return result.Where(document => document["LeaseToken"] != null).OrderBy(document => (string)document["LeaseToken"]).ToArray();
        }

        // Waits for an idle poll on the range; when baseline is set this is the start-from-now read made before any writes.
        private Task WaitForNotModifiedAsync(ObservingHttpHandler observer, string range, bool baseline)
        {
            return this.WaitUntilAsync(() => Task.FromResult(observer.ChangeFeedReads(EmulatorControlFixture.ContainerId).Any(request =>
                request.Status == HttpStatusCode.NotModified && request.Header("x-ms-documentdb-partitionkeyrangeid") == range)),
                baseline ? "the processor's baseline read" : "an idle poll");
        }

        // Returns the persisted continuation once an idle poll proves the processor resumed from it.
        private async Task<string> WaitForCheckpointAsync(ObservingHttpHandler observer, Container leases, string range)
        {
            string checkpoint = null;
            await this.WaitUntilAsync(async () =>
            {
                checkpoint = (string)(await ReadLeasesAsync(leases)).Single(lease => (string)lease["LeaseToken"] == range)["ContinuationToken"];
                return checkpoint != null && observer.ChangeFeedReads(EmulatorControlFixture.ContainerId).Any(request =>
                    request.Status == HttpStatusCode.NotModified
                    && request.Header("x-ms-documentdb-partitionkeyrangeid") == range
                    && request.Header("If-None-Match") == checkpoint);
            }, $"lease {range} to checkpoint");
            return checkpoint;
        }

        private async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (await condition())
                {
                    return;
                }

                await Task.Delay(PollInterval, this.fixture.CancellationToken);
            }

            Assert.Fail($"Timed out waiting for {description}.");
        }

        private async Task<string[]> CreateAsync(Container container, int start, int count)
        {
            List<string> ranges = new List<string>(count);
            foreach (string id in ChangeFeedSplitTests.Ids(start, count))
            {
                ItemResponse<JObject> created = await container.CreateItemAsync(
                    new JObject { ["id"] = id, ["pk"] = "pk-" + id }, new PartitionKey("pk-" + id),
                    cancellationToken: this.fixture.CancellationToken);
                ranges.Add(created.Headers.Session.Split(':')[0]);
            }

            return ranges.ToArray();
        }
    }
}
