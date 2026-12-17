//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.EmulatorTests.Query
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    [TestClass]
    [TestCategory("QueryRoutingEmulator")]
    [DoNotParallelize]
    public sealed class QueryRoutingEmulatorTests
    {
        public TestContext TestContext { get; set; }

        [DataTestMethod]
        [DataRow(false, 0, false)]
        [DataRow(false, 1, false)]
        [DataRow(true, 0, false)]
        [DataRow(true, 1, false)]
        [DataRow(false, 0, true)]
        [DataRow(false, 1, true)]
        [DataRow(true, 0, true)]
        [DataRow(true, 1, true)]
        public async Task ScopedQueriesAndContinuationAsync(bool computeGateway, int transport, bool gatewayPlan)
        {
            using QueryRoutingTestSupport support = QueryRoutingTestSupport.Emulator(computeGateway, transport, gatewayPlan);
            Database database = await support.Client.CreateDatabaseAsync("query-routing-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (string shape in QueryRoutingTestSupport.ContainerNames)
                {
                    ContainerProperties properties = shape == "HPK"
                        ? new ContainerProperties(shape, new[] { "/tenantId", "/id" })
                        : new ContainerProperties(shape, "/tenantId")
                        {
                            PartitionKeyDefinitionVersion = shape == "HashV1"
                                ? PartitionKeyDefinitionVersion.V1 : PartitionKeyDefinitionVersion.V2,
                        };
                    Container container = await database.CreateContainerAsync(properties);
                    await this.AssertContainerAsync(support, container, shape);
                    await container.DeleteContainerAsync();
                }
            }
            finally
            {
                await database.DeleteAsync();
            }
        }

        private async Task AssertContainerAsync(QueryRoutingTestSupport support, Container container, string shape)
        {
            const int count = 12;
            string[] expected = Enumerable.Range(0, count).Select(index => "target-" + index.ToString("D2")).ToArray();
            foreach (string id in expected)
            {
                await container.CreateItemAsync(new { id, tenantId = "abc" });
                await container.CreateItemAsync(new { id = "other-" + id, tenantId = "other" });
            }

            PartitionKey prefix = new PartitionKeyBuilder().Add("abc").Build();
            foreach ((string sql, PartitionKey? scope, long expectedCount) in new[]
            {
                ("SELECT VALUE COUNT(1) FROM c", (PartitionKey?)null, 2L * count),
                ("SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"abc\"", (PartitionKey?)null, (long)count),
                ("SELECT VALUE COUNT(1) FROM c", (PartitionKey?)prefix, (long)count),
                ("SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"abc\"", (PartitionKey?)prefix, (long)count),
                ("SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"missing\"", (PartitionKey?)prefix, 0L),
                ("SELECT VALUE COUNT(1) FROM c WHERE c.tenantId = \"abc\" AND c.tenantId = \"missing\"", (PartitionKey?)null, 0L),
            })
            {
                QueryRoutingTestSupport.QueryResult result = await support.QueryAsync(container, sql, scope);
                Assert.AreEqual(1, result.Values.Count, $"{shape}: aggregate row count.");
                Assert.AreEqual(expectedCount, (long)result.Values.Single(), $"{shape}: aggregate value.");
            }

            QueryRoutingTestSupport.QueryResult nonValue = await support.QueryAsync(
                container, "SELECT COUNT(1) AS count FROM c WHERE c.tenantId = \"abc\"", prefix);
            Assert.AreEqual(1, nonValue.Values.Count);
            Assert.AreEqual(count, (int)nonValue.Values.Single()["count"], "Non-VALUE aggregate shape.");
            QueryRoutingTestSupport.QueryResult projection = await support.QueryAsync(
                container, "SELECT c.id FROM c", prefix, pageSize: 1, resumeEachPage: true);
            CollectionAssert.AreEquivalent(expected, projection.Values.Select(value => (string)value["id"]).ToArray());
            Assert.AreEqual(count, projection.Values.Count, "Resume must not duplicate or omit items.");
            foreach (string predicate in new[]
            {
                "c.id IN (\"target-02\", \"target-08\")",
                "(c.id = \"target-02\" OR c.id = \"target-08\")",
            })
            {
                QueryRoutingTestSupport.QueryResult colocated = await support.QueryAsync(
                    container, $"SELECT c.id FROM c WHERE c.tenantId = \"abc\" AND {predicate}",
                    pageSize: 1, resumeEachPage: true);
                CollectionAssert.AreEquivalent(new[] { "target-02", "target-08" },
                    colocated.Values.Select(value => (string)value["id"]).ToArray(),
                    "Colocated plan ranges must not repeat or omit work.");
            }

            if (shape == "HPK")
            {
                ContainerProperties definition = await container.ReadContainerAsync();
                (string Id, string Epk)[] keys = expected.Select(id =>
                    (Id: id, Epk: new PartitionKeyBuilder().Add("abc").Add(id).Build().InternalKey
                        .GetEffectivePartitionKeyString(definition.PartitionKey)))
                    .OrderBy(value => value.Epk, StringComparer.Ordinal).ToArray();
                FeedRangeEpk strictRange = new FeedRangeEpk(
                    new Documents.Routing.Range<string>(keys[2].Epk, keys[8].Epk, true, false));
                QueryRoutingTestSupport.QueryResult strict = await support.QueryAsync(
                    container, "SELECT c.id FROM c", feedRange: strictRange, pageSize: 1, resumeEachPage: true);
                CollectionAssert.AreEquivalent(keys.Skip(2).Take(6).Select(value => value.Id).ToArray(),
                    strict.Values.Select(value => (string)value["id"]).ToArray(),
                    "A strict caller FeedRange must retain its filter on every resumed page.");
                Assert.IsTrue(strict.Requests.All(request => request.Has(0x0063, "x-ms-end-epk")));
            }

            List<string> readFeedIds = new List<string>();
            int readFeedPages = 0;
            using (FeedIterator<JObject> readFeed = container.GetItemQueryIterator<JObject>(
                queryDefinition: null, requestOptions: new QueryRequestOptions { PartitionKey = prefix, MaxItemCount = 1 }))
            {
                while (readFeed.HasMoreResults)
                {
                    FeedResponse<JObject> page = await readFeed.ReadNextAsync();
                    Assert.IsTrue(++readFeedPages <= (2 * count) + 1, "Read feed did not drain within the seeded candidate-page bound.");
                    foreach (JObject item in page)
                    {
                        Assert.AreEqual("abc", (string)item["tenantId"], "Read-feed prefix leaked another tenant.");
                        readFeedIds.Add((string)item["id"]);
                    }

                    Assert.IsTrue(readFeedIds.Count <= count, "Read feed duplicated work.");
                }
            }

            CollectionAssert.AreEquivalent(expected, readFeedIds.ToArray());

            PartitionKey completeKey = shape == "HPK"
                ? new PartitionKeyBuilder().Add("abc").Add(expected[0]).Build() : prefix;
            ItemResponse<JObject> point = await container.ReadItemAsync<JObject>(expected[0], completeKey);
            Assert.AreEqual("abc", (string)point.Resource["tenantId"]);
            QueryRoutingTestSupport.QueryResult completeCount = await support.QueryAsync(container, "SELECT VALUE COUNT(1) FROM c", completeKey);
            Assert.AreEqual(shape == "HPK" ? 1 : count, (int)completeCount.Values.Single());

            HashSet<string> changed = new HashSet<string>(StringComparer.Ordinal);
            using FeedIterator<JObject> changes = container.GetChangeFeedIterator<JObject>(
                ChangeFeedStartFrom.Beginning(FeedRange.FromPartitionKey(prefix)), ChangeFeedMode.Incremental,
                new ChangeFeedRequestOptions { PageSizeHint = 1 });
            int changeFeedPages = 0;
            while (changes.HasMoreResults)
            {
                FeedResponse<JObject> page = await changes.ReadNextAsync();
                this.TestContext.WriteLine($"{shape}: change-feed page={++changeFeedPages}, status={page.StatusCode}, count={page.Count}");
                Assert.IsTrue(changeFeedPages <= (2 * count) + 1, "Change feed did not drain within the seeded candidate-page bound.");
                if (page.StatusCode == HttpStatusCode.NotModified)
                {
                    break;
                }

                foreach (JObject item in page)
                {
                    Assert.AreEqual("abc", (string)item["tenantId"], "Change-feed prefix leaked another tenant.");
                    Assert.IsTrue(changed.Add((string)item["id"]), "Change feed duplicated an item.");
                }
            }

            CollectionAssert.AreEquivalent(expected, changed.ToArray());
        }
    }
}
