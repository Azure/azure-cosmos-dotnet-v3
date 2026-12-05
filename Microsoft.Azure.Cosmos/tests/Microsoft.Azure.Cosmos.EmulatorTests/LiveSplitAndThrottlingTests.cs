//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Live-account scenarios that the Windows emulator in CI cannot reproduce: it runs with
    /// /DisableRateLimiting and does not perform throughput-driven partition splits.
    /// Each test uses its own uniquely named database, which is deleted on cleanup.
    /// </summary>
    [TestClass]
    [TestCategory("MultiRegion")]
    public class LiveSplitAndThrottlingTests
    {
        private static readonly TimeSpan SplitTimeout = TimeSpan.FromMinutes(20);

        private string connectionString;
        private CosmosClient cosmosClient;
        private Database database;

        [TestInitialize]
        public async Task TestInitialize()
        {
            this.connectionString = ConfigurationManager.GetEnvironmentVariable<string>("COSMOSDB_MULTI_REGION", string.Empty);
            if (string.IsNullOrEmpty(this.connectionString))
            {
                Assert.Fail("Set environment variable COSMOSDB_MULTI_REGION to run the tests");
            }

            this.cosmosClient = new CosmosClient(this.connectionString);
            this.database = await this.cosmosClient.CreateDatabaseAsync("LiveSplitThrottleDb_" + Guid.NewGuid().ToString("N"));
        }

        [TestCleanup]
        public async Task TestCleanup()
        {
            if (this.database != null)
            {
                try
                {
                    await this.database.DeleteAsync();
                }
                catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                }
            }

            this.cosmosClient?.Dispose();
        }

        [TestMethod]
        [Timeout(1800000)]
        public async Task BulkUpserts_ThrottledContainer_AllSucceedAndDiagnosticsShow429()
        {
            using CosmosClient bulkClient = new CosmosClient(
                this.connectionString,
                new CosmosClientOptions
                {
                    AllowBulkExecution = true,
                    MaxRetryAttemptsOnRateLimitedRequests = 30,
                    // The default 30s cumulative wait is too short to drain ~2 MB of writes through 400 RU/s.
                    MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromMinutes(10),
                });

            ContainerResponse containerResponse = await this.database.CreateContainerAsync(
                new ContainerProperties("Throttled_" + Guid.NewGuid().ToString("N"), "/pk"),
                ThroughputProperties.CreateManualThroughput(400));
            Container container = bulkClient.GetContainer(this.database.Id, containerResponse.Container.Id);

            string payload = new string('x', 900);
            List<Task<ItemResponse<ToDoActivity>>> upserts = new List<Task<ItemResponse<ToDoActivity>>>(2000);
            for (int i = 0; i < 2000; i++)
            {
                ToDoActivity item = ToDoActivity.CreateRandomToDoActivity(pk: "pk" + (i % 20));
                item.description = payload;
                item.children = null;
                upserts.Add(container.UpsertItemAsync(item, new PartitionKey(item.pk)));
            }

            ItemResponse<ToDoActivity>[] responses = await Task.WhenAll(upserts);

            int throttledItems = 0;
            foreach (ItemResponse<ToDoActivity> response in responses)
            {
                Assert.IsTrue(
                    response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.Created,
                    $"Unexpected status {response.StatusCode}");

                SummaryDiagnostics summary = new SummaryDiagnostics(((CosmosTraceDiagnostics)response.Diagnostics).Value);
                if (Has429(summary.DirectRequestsSummary) || Has429(summary.GatewayRequestsSummary))
                {
                    throttledItems++;
                }
            }

            Assert.IsTrue(throttledItems > 0,
                $"Expected at least one item's diagnostics to record a 429 retry. Sample diagnostics: {responses[0].Diagnostics}");

            static bool Has429(Lazy<Dictionary<(int statusCode, int subStatusCode), int>> requestsSummary)
            {
                return requestsSummary.IsValueCreated
                    && requestsSummary.Value.Any(request => request.Key.statusCode == 429 && request.Value > 0);
            }
        }

        /// <summary>
        /// Covers both a change feed pull iterator and a cross-partition query continuation across one real split,
        /// so the suite pays for a single throughput-driven split.
        /// </summary>
        [TestMethod]
        [Timeout(1800000)]
        public async Task PartitionSplit_ChangeFeedAndQueryContinuationResumeWithoutLossOrDuplicates()
        {
            ContainerResponse containerResponse = await this.database.CreateContainerAsync(
                new ContainerProperties("Split_" + Guid.NewGuid().ToString("N"), "/pk"),
                ThroughputProperties.CreateManualThroughput(400));
            Container container = containerResponse.Container;
            string collectionRid = containerResponse.Resource.ResourceId;

            PartitionKeyRangeCache pkRangeCache = await this.cosmosClient.DocumentClient.GetPartitionKeyRangeCacheAsync(NoOpTrace.Singleton);
            CollectionRoutingMap mapBeforeSplit = await pkRangeCache.TryLookupAsync(collectionRid, null, null, NoOpTrace.Singleton);
            if (mapBeforeSplit.OrderedPartitionKeyRanges.Count != 1)
            {
                Assert.Inconclusive("The container did not start with a single partition key range.");
            }

            HashSet<string> initialIds = new HashSet<string>();
            for (int i = 0; i < 100; i++)
            {
                ToDoActivity item = ToDoActivity.CreateRandomToDoActivity(pk: "pk" + i);
                item.description = "initial";
                await container.CreateItemAsync(item, new PartitionKey(item.pk));
                initialIds.Add(item.id);
            }

            // Change feed: start from Beginning and consume a few pages before the split.
            List<string> changeFeedIds = new List<string>();
            FeedIterator<ToDoActivity> changeFeedIterator = container.GetChangeFeedIterator<ToDoActivity>(
                ChangeFeedStartFrom.Beginning(),
                ChangeFeedMode.Incremental,
                new ChangeFeedRequestOptions { PageSizeHint = 10 });
            for (int i = 0; i < 3; i++)
            {
                FeedResponse<ToDoActivity> page = await changeFeedIterator.ReadNextAsync();
                Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
                Assert.IsTrue(changeFeedIterator.HasMoreResults);
                changeFeedIds.AddRange(page.Select(item => item.id));
            }

            // Query: read the first page and keep only its continuation token.
            QueryDefinition query = new QueryDefinition("SELECT * FROM c WHERE c.description = @description")
                .WithParameter("@description", "initial");
            QueryRequestOptions queryOptions = new QueryRequestOptions { MaxItemCount = 10 };
            List<string> queryIds = new List<string>();
            string queryContinuation;
            using (FeedIterator<ToDoActivity> queryIterator = container.GetItemQueryIterator<ToDoActivity>(query, requestOptions: queryOptions))
            {
                FeedResponse<ToDoActivity> page = await queryIterator.ReadNextAsync();
                queryIds.AddRange(page.Select(item => item.id));
                queryContinuation = page.ContinuationToken;
            }

            Assert.IsNotNull(queryContinuation, "The first query page must leave work for after the split.");

            await container.ReplaceThroughputAsync(ThroughputProperties.CreateManualThroughput(10100));
            DateTime splitDeadline = DateTime.UtcNow + SplitTimeout;
            CollectionRoutingMap currentMap = mapBeforeSplit;
            while (currentMap.OrderedPartitionKeyRanges.Count < 2 && DateTime.UtcNow < splitDeadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                currentMap = await pkRangeCache.TryLookupAsync(collectionRid, currentMap, null, NoOpTrace.Singleton) ?? currentMap;
            }

            if (currentMap.OrderedPartitionKeyRanges.Count < 2)
            {
                Assert.Inconclusive($"The partition split did not complete within {SplitTimeout.TotalMinutes} minutes.");
            }

            HashSet<string> laterIds = new HashSet<string>();
            for (int i = 0; i < 10; i++)
            {
                ToDoActivity item = ToDoActivity.CreateRandomToDoActivity(pk: "late" + i);
                item.description = "later";
                await container.CreateItemAsync(item, new PartitionKey(item.pk));
                laterIds.Add(item.id);
            }

            // Change feed: the iterator created before the split must drain to 304 without loss or duplicates.
            HttpStatusCode lastStatus = HttpStatusCode.OK;
            DateTime changeFeedDeadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
            while (DateTime.UtcNow < changeFeedDeadline)
            {
                FeedResponse<ToDoActivity> page = await changeFeedIterator.ReadNextAsync();
                lastStatus = page.StatusCode;
                if (page.StatusCode == HttpStatusCode.NotModified)
                {
                    if (changeFeedIds.Count >= initialIds.Count + laterIds.Count)
                    {
                        break;
                    }

                    // The later writes may not yet be visible on every child range; keep polling.
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    continue;
                }

                Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
                Assert.IsTrue(changeFeedIterator.HasMoreResults, "A non-304 change feed response must report HasMoreResults.");
                changeFeedIds.AddRange(page.Select(item => item.id));
            }

            changeFeedIterator.Dispose();
            Assert.AreEqual(HttpStatusCode.NotModified, lastStatus, "The change feed did not reach a terminal 304.");
            Assert.AreEqual(changeFeedIds.Count, changeFeedIds.Distinct().Count(), "The change feed returned duplicate ids across the split.");
            Assert.AreEqual(110, changeFeedIds.Count);
            CollectionAssert.AreEquivalent(initialIds.Concat(laterIds).ToList(), changeFeedIds);

            // Query: resume from the pre-split continuation on a fresh client.
            using (CosmosClient resumeClient = new CosmosClient(this.connectionString))
            using (FeedIterator<ToDoActivity> resumedIterator = resumeClient.GetContainer(this.database.Id, container.Id)
                .GetItemQueryIterator<ToDoActivity>(query, queryContinuation, queryOptions))
            {
                while (resumedIterator.HasMoreResults)
                {
                    FeedResponse<ToDoActivity> page = await resumedIterator.ReadNextAsync();
                    queryIds.AddRange(page.Select(item => item.id));
                }
            }

            Assert.AreEqual(queryIds.Count, queryIds.Distinct().Count(), "The resumed query returned duplicate ids across the split.");
            CollectionAssert.AreEquivalent(initialIds.ToList(), queryIds);
        }
    }
}
