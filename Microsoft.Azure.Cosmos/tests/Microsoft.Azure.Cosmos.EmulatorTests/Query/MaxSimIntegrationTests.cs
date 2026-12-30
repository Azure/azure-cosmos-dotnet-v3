//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.EmulatorTests.Query
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Linq;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json;

    // Opt in with a dedicated, feature-enabled test database. Not a local emulator test.
    [TestClass]
    [TestCategory("Functional")]
    [TestCategory("MaxSimLive")]
    public class MaxSimIntegrationTests
    {
        [TestMethod]
        [Timeout(180000)]
        public async Task QueryAndLinqRankByMultiVectorAndSkipMalformedItemsAsync()
        {
            string connectionString = Environment.GetEnvironmentVariable("COSMOSDB_MAXSIM_CONNECTION_STRING");
            string databaseId = Environment.GetEnvironmentVariable("COSMOSDB_MAXSIM_DATABASE");
            if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(databaseId))
            {
                Assert.Inconclusive("Requires COSMOSDB_MAXSIM_CONNECTION_STRING and COSMOSDB_MAXSIM_DATABASE.");
            }

            using CosmosClient client = new CosmosClient(connectionString);
            Database database = client.GetDatabase(databaseId);
            MultiVectorEmbedding settings = new MultiVectorEmbedding(2, 3, DistanceFunction.Cosine, MultiVectorDistanceFunction.MaxSim);
            ContainerProperties properties = new ContainerProperties($"maxsim-{Guid.NewGuid():N}", "/pk")
            {
                VectorEmbeddingPolicy = new VectorEmbeddingPolicy(new Collection<Embedding>
                {
                    new Embedding { Path = "/embedding", DataType = VectorDataType.Float32, MultiVectorEmbedding = settings }
                }),
                IndexingPolicy = new IndexingPolicy
                {
                    IncludedPaths = { new IncludedPath { Path = "/*" } },
                    ExcludedPaths = { new ExcludedPath { Path = "/embedding/*" } },
                    VectorIndexes = new Collection<VectorIndexPath> { new VectorIndexPath { Path = "/embedding", Type = VectorIndexType.DiskANN } }
                }
            };

            using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken token = timeout.Token;
            Container container = await database.CreateContainerAsync(properties, cancellationToken: token);
            try
            {
                ContainerResponse read = await container.ReadContainerAsync(cancellationToken: token);
                Assert.AreEqual(settings, read.Resource.VectorEmbeddingPolicy.Embeddings.Single().MultiVectorEmbedding);
                Assert.AreEqual("/embedding", read.Resource.IndexingPolicy.VectorIndexes.Single().Path);

                // The first item matches the dense query exactly, but only the second matches both query rows.
                float[] dense = { 1, 0 };
                float[][] rows = { new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 } };
                await container.CreateItemAsync(new
                {
                    id = "dense", pk = "a",
                    embedding = new { denseVector = dense, multiVector = new float[][] { new float[] { 0, 0, 1 } } }
                }, cancellationToken: token);
                await container.CreateItemAsync(new
                {
                    id = "rows", pk = "b",
                    embedding = new { denseVector = new float[] { 0.8f, 0.6f }, multiVector = rows }
                }, cancellationToken: token);
                await container.CreateItemAsync(new { id = "missing", pk = "a", embedding = new { denseVector = dense } }, cancellationToken: token);
                await container.ReadItemAsync<object>("missing", new PartitionKey("a"), cancellationToken: token);

                QueryDefinition sql = new QueryDefinition("SELECT TOP 3 VALUE c.id FROM c ORDER BY VectorDistance(c.embedding, @d, @m, false, " +
                    "{\"dataType\":\"float32\",\"distanceFunction\":\"maxsim\"})")
                    .WithParameter("@d", dense).WithParameter("@m", rows);
                QueryDefinition linq = container.GetItemLinqQueryable<Item>()
                    .OrderBy(item => CosmosLinqExtensions.MaxSim(item.Embedding, dense, rows))
                    .Select(item => item.Id).Take(3)
                    .ToQueryDefinition(new Dictionary<object, string> { [dense] = "@d", [rows] = "@m" });

                string[] expected = { "rows", "dense" };
                List<string> ids = await ReadIdsAsync(container, sql, token);
                // Allow bounded index catch-up. Never retry a service error or a complete but misordered result.
                for (int attempt = 0; ids.Count < expected.Length && attempt < 10; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                    ids = await ReadIdsAsync(container, sql, token);
                }

                CollectionAssert.AreEqual(expected, ids);
                CollectionAssert.AreEqual(expected, await ReadIdsAsync(container, linq, token));
            }
            finally
            {
                await container.DeleteContainerAsync();
            }
        }

        private static async Task<List<string>> ReadIdsAsync(Container container, QueryDefinition query, CancellationToken token)
        {
            using FeedIterator<string> iterator = container.GetItemQueryIterator<string>(
                query, requestOptions: new QueryRequestOptions { MaxItemCount = 1, EnableOptimisticDirectExecution = false });
            List<string> ids = new List<string>();
            while (iterator.HasMoreResults)
            {
                ids.AddRange(await iterator.ReadNextAsync(token));
            }

            return ids;
        }

        private sealed class Item
        {
            [JsonProperty("id")]
            public string Id { get; set; }

            [JsonProperty("embedding")]
            public object Embedding { get; set; }
        }
    }
}