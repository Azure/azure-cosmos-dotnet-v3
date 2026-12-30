# MaxSim multi-vector search (preview)

This SDK change targets accounts that support the multi-vector embedding policy and five-argument `VectorDistance` queries. Confirm that **both** the account and its query planner support MaxSim before using it. A successful container create alone does not establish query support. This example uses a preview SDK build, application-generated `float32` values, and an existing `Database database`.

## Configure a new container

Put the index on the parent object `/embedding`. The service uses its `denseVector` child for candidate retrieval and its `multiVector` child for final scoring. The two dimensions are independent: here each dense vector has two values and **each matrix row** has three. The row count is not a policy setting.

```csharp
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Linq;
using System.Collections.ObjectModel;
using System.Linq;

var embeddings = new Collection<Embedding>
{
    new Embedding
    {
        Path = "/embedding",
        DataType = VectorDataType.Float32,
        MultiVectorEmbedding = new MultiVectorEmbedding(
            denseVectorDimensions: 2,
            multiVectorDimensions: 3,
            denseVectorDistanceFunction: DistanceFunction.Cosine,
            multiVectorDistanceFunction: MultiVectorDistanceFunction.MaxSim)
    }
};

var properties = new ContainerProperties("products", "/pk")
{
    VectorEmbeddingPolicy = new VectorEmbeddingPolicy(embeddings),
    IndexingPolicy = new IndexingPolicy
    {
        IncludedPaths = { new IncludedPath { Path = "/*" } },
        ExcludedPaths = { new ExcludedPath { Path = "/embedding/*" } },
        VectorIndexes = { new VectorIndexPath { Path = "/embedding", Type = VectorIndexType.DiskANN } }
    }
};

Container container = await database.CreateContainerAsync(properties);
```

Do not also set `Embedding.Dimensions` or `Embedding.DistanceFunction`, even to their defaults. Those properties are for ordinary single-vector embeddings. The dense metric can be `Cosine`, `Euclidean` or `DotProduct`. The final metric is `MaxSim`. The same collection works with `WithVectorEmbeddingPolicy(embeddings).Attach()` on the container builder.

## Write an item and query it

Use the exact JSON names below, including when configuring a custom serializer. A missing or malformed child can prevent an item from being indexed for this search even if a point read succeeds. Use dimensions supported by your deployment; the small arrays here illustrate the shape only.

```csharp
await container.CreateItemAsync(new
{
    id = "product-1",
    pk = "books",
    embedding = new
    {
        denseVector = new float[] { 0.8f, 0.6f },
        multiVector = new float[][] { new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 } }
    }
});

float[] dense = { 1, 0 };
float[][] rows = { new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 } };
QueryDefinition query = new QueryDefinition(
    "SELECT TOP 10 VALUE c.id FROM c ORDER BY VectorDistance(c.embedding, @dense, @rows, false, " +
    "{\"dataType\":\"float32\",\"distanceFunction\":\"maxsim\"})")
    .WithParameter("@dense", dense)
    .WithParameter("@rows", rows);

using FeedIterator<string> results = container.GetItemQueryIterator<string>(query);
while (results.HasMoreResults)
{
    foreach (string id in await results.ReadNextAsync())
    {
        System.Console.WriteLine(id);
    }
}
```

For LINQ, use a model whose `Embedding` and `Id` members map to `embedding` and `id` in JSON. Bind the arrays as parameters rather than expanding a large matrix into SQL:

```csharp
QueryDefinition linq = container.GetItemLinqQueryable<Product>()
    .OrderBy(p => CosmosLinqExtensions.MaxSim(p.Embedding, dense, rows))
    .Select(p => p.Id)
    .Take(10)
    .ToQueryDefinition(new System.Collections.Generic.Dictionary<object, string>
    {
        [dense] = "@dense",
        [rows] = "@rows"
    });
```

`MaxSim` is a LINQ marker, not an in-memory scoring function. It emits the five-argument SQL form with `false` and the `float32`/`maxsim` options. The v3 iterator requests a gateway plan for this ORDER BY shape on multi-vector containers when it needs a plan, because the bundled Windows x64 native planner accepts only two to four arguments. This does not change the client's data transport. Unsupported service requests are not retried as a different search.

## Verify against a test account

The `MaxSimLive` test in the emulator test project **requires a live service**, not the local emulator. Run it separately using the `TestCategory=MaxSimLive` filter. Set `COSMOSDB_MAXSIM_CONNECTION_STRING` via a secret store and `COSMOSDB_MAXSIM_DATABASE` to an existing, dedicated test database with permission and capacity to create and delete a temporary container. Do not use a production database. The fixture uses a unique container, deletes it in `finally`, and reports an inconclusive result if configuration is missing. It checks SQL and LINQ ranking against conflicting dense and matrix matches and verifies that a malformed item remains readable. This small fixture is not a measurement of ANN recall or proof of index usage.