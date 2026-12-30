//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.IO;
    using System.Linq;
    using System.Linq.Expressions;
    using System.Text;
    using Microsoft.Azure.Cosmos.Linq;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.QueryPlan;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class MaxSimTests
    {
        private const string PolicyJson = @"{
            'vectorEmbeddings': [{
                'path': '/embedding', 'dataType': 'float32',
                'multiVectorEmbedding': {
                    'denseVectorDimensions': 2, 'multiVectorDimensions': 3,
                    'denseVectorDistanceFunction': 'cosine', 'multiVectorDistanceFunction': 'maxsim',
                    'futureSetting': 42
                }
            }]
        }";

        private const string QueryText = "SELECT TOP 10 c.id FROM c ORDER BY VectorDistance(c.embedding, @dense, @matrix, false, " +
            "{\"dataType\":\"float32\",\"distanceFunction\":\"maxsim\"})";

        private static readonly float[] Dense = { 1, 0 };
        private static readonly float[][] Matrix = { new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 } };

        private static Embedding CreateEmbedding(DistanceFunction metric = DistanceFunction.Cosine) => new Embedding
        {
            Path = "/embedding",
            DataType = VectorDataType.Float32,
            MultiVectorEmbedding = new MultiVectorEmbedding(2, 3, metric, MultiVectorDistanceFunction.MaxSim)
        };

        private static QueryDefinition CreateQuery() => new QueryDefinition(QueryText)
            .WithParameter("@dense", Dense)
            .WithParameter("@matrix", Matrix);

        [TestMethod]
        public void MaxSimNativePlannerAcceptsOrdinaryQuery()
        {
            if (QueryPlanRetriever.BypassQueryParsing())
            {
                Assert.Inconclusive("Native query planning is not enabled for this platform.");
            }

            QueryDefinition query = new QueryDefinition("SELECT c.id FROM c");
            using StreamReader reader = new StreamReader(new CosmosSerializerCore().ToStreamSqlQuerySpec(
                query.ToSqlQuerySpec(), Documents.ResourceType.Document));
            using QueryPartitionProvider provider = new QueryPartitionProvider(
                QueryPartitionProviderTestInstance.DefaultQueryEngineConfiguration.ToDictionary(p => p.Key, p => p.Value));
            TryCatch<PartitionedQueryExecutionInfo> plan = provider.TryGetPartitionedQueryExecutionInfo(
                reader.ReadToEnd(),
                new Documents.PartitionKeyDefinition { Paths = new Collection<string> { "/pk" }, Kind = Documents.PartitionKind.Hash },
                new VectorEmbeddingPolicy(new Collection<Embedding> { CreateEmbedding() }),
                requireFormattableOrderByQuery: true,
                isContinuationExpected: false,
                allowNonValueAggregateQuery: true,
                hasLogicalPartitionKey: false,
                allowDCount: true,
                useSystemPrefix: false,
                hybridSearchSkipOrderByRewrite: false,
                geospatialType: GeospatialType.Geography);
            Assert.IsTrue(plan.Succeeded, plan.Failed ? plan.Exception.ToString() : null);
            Assert.IsTrue(plan.Result.QueryRanges.Count > 0);
        }

        [DataTestMethod]
        [DataRow(QueryText, true)]
        [DataRow("SELECT TOP 1 c.id FROM c ORDER BY vectordistance(c.embedding, @a, @b, false, {})", true)]
        [DataRow("SELECT TOP 1 c.id FROM c ORDER BY VectorDistance(c.single, @a, false, {})", false)]
        [DataRow("SELECT TOP 1 c.id FROM c ORDER BY udf.VectorDistance(c.embedding, @a, @b, false, {})", false)]
        [DataRow("SELECT VALUE 'VectorDistance(a,b,c,d,e)' FROM c", false)]
        [DataRow("SELECT c.id FROM c", false)]
        public void MaxSimPlannerSelectionIsScoped(string sql, bool expected)
        {
            SqlQuerySpec query = new SqlQuerySpec(sql);
            Embedding regular = new Embedding { Path = "/single", Dimensions = 2 };
            VectorEmbeddingPolicy policy = new VectorEmbeddingPolicy(new Collection<Embedding> { regular });
            Assert.IsFalse(QueryPlanRetriever.RequiresMultiVectorGatewayPlan(null, query));
            Assert.IsFalse(QueryPlanRetriever.RequiresMultiVectorGatewayPlan(policy, query));
            policy.Embeddings.Add(CreateEmbedding());
            Assert.AreEqual(expected, QueryPlanRetriever.RequiresMultiVectorGatewayPlan(policy, query));
        }

        [DataTestMethod]
        [DataRow(DistanceFunction.Cosine, "cosine")]
        [DataRow(DistanceFunction.DotProduct, "dotproduct")]
        [DataRow(DistanceFunction.Euclidean, "euclidean")]
        public void MaxSimFluentPolicyUsesParentPath(DistanceFunction metric, string wireName)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            Embedding embedding = CreateEmbedding(metric);
            ContainerProperties properties = client.GetDatabase("db").DefineContainer("items", "/pk")
                .WithVectorEmbeddingPolicy(new Collection<Embedding> { embedding }).Attach()
                .WithIndexingPolicy().WithVectorIndex().Path("/embedding", VectorIndexType.DiskANN).Attach().Attach()
                .Build();
            using StreamReader reader = new StreamReader(new CosmosSerializerCore().ToStream(properties));
            JObject body = JObject.Parse(reader.ReadToEnd());
            JToken entry = body["vectorEmbeddingPolicy"]["vectorEmbeddings"][0];
            Assert.IsNull(entry["dimensions"]);
            Assert.IsNull(entry["distanceFunction"]);
            Assert.AreEqual("float32", (string)entry["dataType"]);
            Assert.AreEqual(wireName, (string)entry["multiVectorEmbedding"]["denseVectorDistanceFunction"]);
            Assert.AreEqual("maxsim", (string)entry["multiVectorEmbedding"]["multiVectorDistanceFunction"]);
            Assert.AreEqual("/embedding", (string)body["indexingPolicy"]["vectorIndexes"][0]["path"]);
            Assert.AreEqual("diskANN", (string)body["indexingPolicy"]["vectorIndexes"][0]["type"]);
            Embedding copy = entry.ToObject<Embedding>();
            Assert.IsTrue(embedding.Equals(copy));
            Assert.AreEqual(embedding.MultiVectorEmbedding.GetHashCode(), copy.MultiVectorEmbedding.GetHashCode());
            copy.MultiVectorEmbedding = new MultiVectorEmbedding(3, 2, metric, MultiVectorDistanceFunction.MaxSim);
            Assert.IsFalse(embedding.Equals(copy));
        }

        [TestMethod]
        public void MaxSimRejectsConflictingSettingsEvenForExplicitDefaultsAndLaterMutation()
        {
            Embedding entry = CreateEmbedding();
            MultiVectorEmbedding settings = entry.MultiVectorEmbedding;
            Assert.ThrowsException<ArgumentException>(() => new Embedding { Dimensions = 0, MultiVectorEmbedding = settings });
            Assert.ThrowsException<ArgumentException>(() => new Embedding { DistanceFunction = DistanceFunction.Euclidean, MultiVectorEmbedding = settings });
            VectorEmbeddingPolicy policy = new VectorEmbeddingPolicy(new Collection<Embedding> { entry });
            Assert.ThrowsException<ArgumentException>(() => entry.Dimensions = 0);
            Assert.ThrowsException<ArgumentException>(() => entry.DistanceFunction = DistanceFunction.Euclidean);
            Assert.AreSame(settings, policy.Embeddings[0].MultiVectorEmbedding);
            entry.Path = "missingSlash";
            Assert.ThrowsException<ArgumentException>(() => new VectorEmbeddingPolicy(new Collection<Embedding> { entry }));
            ContainerProperties container = new ContainerProperties("items", "/pk") { VectorEmbeddingPolicy = policy };
            Assert.ThrowsException<ArgumentException>(() => container.ValidateRequiredProperties());
        }

        [TestMethod]
        public void MaxSimDoesNotChangeSingleVectorDefaults()
        {
            JObject entry = JObject.FromObject(new Embedding { Path = "/single" });
            Assert.AreEqual(0, (int)entry["dimensions"]);
            Assert.AreEqual("euclidean", (string)entry["distanceFunction"]);
            Assert.IsNull(entry["multiVectorEmbedding"]);
        }

        [DataTestMethod]
        [DataRow(0, 3, 0, 0, "denseVectorDimensions")]
        [DataRow(2, -1, 0, 0, "multiVectorDimensions")]
        [DataRow(2, 3, 99, 0, "denseVectorDistanceFunction")]
        [DataRow(2, 3, 0, 99, "multiVectorDistanceFunction")]
        public void MaxSimRejectsInvalidSettings(int dense, int width, int candidateMetric, int finalMetric, string parameter)
        {
            ArgumentOutOfRangeException error = Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
                new MultiVectorEmbedding(dense, width, (DistanceFunction)candidateMetric, (MultiVectorDistanceFunction)finalMetric));
            Assert.AreEqual(parameter, error.ParamName);
        }

        [DataTestMethod]
        [DataRow("denseVectorDimensions")]
        [DataRow("multiVectorDimensions")]
        [DataRow("denseVectorDistanceFunction")]
        [DataRow("multiVectorDistanceFunction")]
        public void MaxSimRejectsMissingAndNullFields(string field)
        {
            JObject settings = JObject.FromObject(CreateEmbedding().MultiVectorEmbedding);
            settings.Remove(field);
            // Json.NET passes zero to a missing int constructor argument before enforcing Required.Always.
            if (field.EndsWith("Dimensions", StringComparison.Ordinal))
            {
                ArgumentOutOfRangeException error = Assert.ThrowsException<ArgumentOutOfRangeException>(() => settings.ToObject<MultiVectorEmbedding>());
                Assert.AreEqual(field, error.ParamName);
            }
            else
            {
                Assert.ThrowsException<JsonSerializationException>(() => settings.ToObject<MultiVectorEmbedding>());
            }

            settings[field] = JValue.CreateNull();
            Assert.ThrowsException<JsonSerializationException>(() => settings.ToObject<MultiVectorEmbedding>());
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void MaxSimQueryAndItemKeepNumericRows(bool systemTextJson, bool streamParameter)
        {
            CosmosSerializerCore serializer = new CosmosSerializerCore(systemTextJson
                ? new CosmosSystemTextJsonSerializer(new System.Text.Json.JsonSerializerOptions())
                : null);
            using StreamReader itemReader = new StreamReader(serializer.ToStream(new { embedding = new { denseVector = Dense, multiVector = Matrix } }));
            JToken item = JObject.Parse(itemReader.ReadToEnd())["embedding"];
            QueryDefinition query = CreateQuery();
            if (streamParameter)
            {
                using Stream matrixStream = serializer.ToStream(Matrix);
                query.WithParameterStream("@matrix", matrixStream);
            }

            using StreamReader reader = new StreamReader(serializer.ToStreamSqlQuerySpec(query.ToSqlQuerySpec(), Documents.ResourceType.Document));
            JObject payload = JObject.Parse(reader.ReadToEnd());
            Assert.AreEqual(QueryText, (string)payload["query"]);
            Dictionary<string, JToken> values = payload["parameters"].ToDictionary(p => (string)p["name"], p => p["value"]);
            Assert.AreEqual(2, values.Count);
            Assert.IsTrue(JToken.DeepEquals(item["denseVector"], values["@dense"]));
            Assert.IsTrue(JToken.DeepEquals(item["multiVector"], values["@matrix"]));
            CollectionAssert.AreEqual(Dense, values["@dense"].ToObject<float[]>());
            CollectionAssert.AreEqual(Matrix[1], values["@matrix"][1].ToObject<float[]>());
        }

        [TestMethod]
        public void MaxSimLinqTranslatesMappedParentAndBothParameters()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            QueryDefinition translated = client.GetContainer("db", "items").GetItemLinqQueryable<Product>()
                .OrderBy(p => CosmosLinqExtensions.MaxSim(p.Features, Dense, Matrix)).Take(10)
                .ToQueryDefinition(new Dictionary<object, string> { [Dense] = "@dense", [Matrix] = "@matrix" });
            StringAssert.Contains(translated.QueryText, "TOP 10");
            StringAssert.Contains(translated.QueryText, "ORDER BY VectorDistance(root[\"embedding\"], @dense, @matrix, false, {\"dataType\": \"float32\", \"distanceFunction\": \"maxsim\"})");
            Assert.IsTrue(translated.QueryText.TrimEnd().EndsWith(")", StringComparison.Ordinal));
            Assert.IsTrue(QueryPlanRetriever.RequiresMultiVectorGatewayPlan(
                new VectorEmbeddingPolicy(new Collection<Embedding> { CreateEmbedding() }), translated.ToSqlQuerySpec()));
        }

        [TestMethod]
        public void MaxSimLinqPreservesNestedLiteralsAndLegacyVectorDistance()
        {
            Expression<Func<Product, double>> score = p => CosmosLinqExtensions.MaxSim(p.Features,
                new float[] { 1, 0 }, new float[][] { new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 } });
            StringAssert.Contains(SqlTranslator.TranslateExpression(score.Body), "[1, 0], [[1, 0, 0], [0, 1, 0]], false");
            Expression<Func<Product, double>> legacy = p => p.DenseVector.VectorDistance(Dense, false, null);
            Assert.AreEqual("VectorDistance(p[\"DenseVector\"], [1, 0], false)", SqlTranslator.TranslateExpression(legacy.Body));
        }

        private sealed class Product
        {
            [JsonProperty("embedding")]
            public ProductEmbedding Features { get; set; }

            public float[] DenseVector { get; set; }
        }

        private sealed class ProductEmbedding
        {
            public float[] DenseVector { get; set; }

            public float[][] MultiVector { get; set; }
        }

        [TestMethod]
        public void PolicySurvivesContainerUpdateAndQueryPlanSerialization()
        {
            JObject expected = JObject.Parse(PolicyJson);
            JObject body = new JObject { ["id"] = "items", ["vectorEmbeddingPolicy"] = expected };
            ContainerProperties container = body.ToObject<ContainerProperties>();
            container.DefaultTimeToLive = 60;
            JObject updated = JObject.FromObject(container);
            Assert.IsTrue(JToken.DeepEquals(expected, updated["vectorEmbeddingPolicy"]), updated.ToString());
            string plannerPolicy = JsonConvert.SerializeObject(container.VectorEmbeddingPolicy);
            Assert.IsTrue(JToken.DeepEquals(expected, JObject.Parse(plannerPolicy)), plannerPolicy);
        }

        [TestMethod]
        public void DirectPreservesNestedSettingsAfterMaterialization()
        {
            JObject expected = JObject.Parse(PolicyJson);
            JObject body = new JObject { ["id"] = "items", ["vectorEmbeddingPolicy"] = expected };
            using MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(body.ToString()));
            Documents.DocumentCollection collection = Documents.JsonSerializable.LoadFrom<Documents.DocumentCollection>(input);
            Assert.AreEqual("/embedding", collection.VectorEmbeddingPolicy.Embeddings[0].Path);
            using MemoryStream output = new MemoryStream();
            collection.SaveTo(output);
            JObject saved = JObject.Parse(Encoding.UTF8.GetString(output.ToArray()));
            Assert.IsTrue(JToken.DeepEquals(expected, saved["vectorEmbeddingPolicy"]), saved.ToString());
        }
    }
}