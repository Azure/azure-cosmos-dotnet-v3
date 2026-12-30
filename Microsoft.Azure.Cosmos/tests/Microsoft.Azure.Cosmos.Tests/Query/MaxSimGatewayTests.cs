//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query
{
    using System;
    using System.Collections.ObjectModel;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class MaxSimGatewayTests
    {
        [TestMethod]
        public async Task MaxSimRoutesToGatewayAndPreservesPlanRejectionAsync()
        {
            Mock<IHttpHandler> http = new Mock<IHttpHandler>(MockBehavior.Strict);
            Uri endpoint = new Uri("https://maxsim.documents.azure.com");
            const string region = "https://maxsim-eastus.documents.azure.com";
            AccountRegion location = new AccountRegion { Name = Regions.EastUS, Endpoint = region };
            AccountProperties account = new AccountProperties
            {
                Id = "maxsim",
                WriteLocationsInternal = new Collection<AccountRegion> { location },
                ReadLocationsInternal = new Collection<AccountRegion> { location },
                Consistency = new AccountConsistency { DefaultConsistencyLevel = ConsistencyLevel.Session },
                QueryEngineConfigurationString = JsonConvert.SerializeObject(QueryPartitionProviderTestInstance.DefaultQueryEngineConfiguration),
                ReplicationPolicy = new Documents.ReplicationPolicy { MinReplicaSetSize = 3, MaxReplicaSetSize = 4 },
                SystemReplicationPolicy = new Documents.ReplicationPolicy { MinReplicaSetSize = 3, MaxReplicaSetSize = 4 },
                ReadPolicy = new Documents.ReadPolicy { PrimaryReadCoefficient = 1, SecondaryReadCoefficient = 1 }
            };
            http.Setup(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.RequestUri == endpoint), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(account))
                }));
            const string rid = "ccZ1ANCszwk=";
            ContainerProperties properties = ContainerProperties.CreateWithResourceId(rid);
            properties.Id = "items";
            properties.PartitionKeyPath = "/pk";
            properties.VectorEmbeddingPolicy = new VectorEmbeddingPolicy(new Collection<Embedding>
            {
                new Embedding
                {
                    Path = "/embedding",
                    MultiVectorEmbedding = new MultiVectorEmbedding(2, 3, DistanceFunction.Cosine, MultiVectorDistanceFunction.MaxSim)
                }
            });
            http.Setup(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Get &&
                r.RequestUri.AbsolutePath == "/dbs/db/colls/items"), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(properties))
                }));
            MockSetupsHelper.SetupPartitionKeyRanges(http, region, Documents.ResourceId.Parse(rid), out _);

            JObject planRequest = null;
            http.Setup(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Post &&
                r.Headers.Contains(Documents.HttpConstants.HttpHeaders.IsQueryPlanRequest)), It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
                {
                    planRequest = JObject.Parse(await request.Content.ReadAsStringAsync(token));
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"code\":\"BadRequest\",\"message\":\"MaxSim unavailable on test account\"}")
                    };
                });

            using CosmosClient client = new CosmosClient(endpoint.ToString(), MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey, new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(http.Object))
            });
            QueryDefinition query = new QueryDefinition("SELECT TOP 2 c.id FROM c ORDER BY VectorDistance(c.embedding, @d, @m, false, " +
                "{\"dataType\":\"float32\",\"distanceFunction\":\"maxsim\"})")
                .WithParameter("@d", new float[] { 1, 0 })
                .WithParameter("@m", new float[][] { new float[] { 1, 0, 0 } });
            using FeedIterator iterator = client.GetContainer("db", "items").GetItemQueryStreamIterator(
                query, requestOptions: new QueryRequestOptions { EnableOptimisticDirectExecution = false });
            using ResponseMessage response = await iterator.ReadNextAsync();

            http.Verify(h => h.SendAsync(It.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Post), It.IsAny<CancellationToken>()), Times.Once());
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(response.ErrorMessage, "MaxSim unavailable on test account");
            Assert.AreEqual(query.QueryText, (string)planRequest["query"]);
            Assert.AreEqual("@d", (string)planRequest["parameters"][0]["name"]);
            Assert.AreEqual("@m", (string)planRequest["parameters"][1]["name"]);
            CollectionAssert.AreEqual(new float[] { 1, 0 }, planRequest["parameters"][0]["value"].ToObject<float[]>());
            CollectionAssert.AreEqual(new float[] { 1, 0, 0 }, planRequest["parameters"][1]["value"][0].ToObject<float[]>());
        }
    }
}