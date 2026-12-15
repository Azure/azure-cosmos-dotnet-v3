//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.InMemoryEmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    // Diagnostics produced by real Gateway HTTP exchanges with the owned host, compared against the wire.
    [TestClass]
    [TestCategory("InMemoryEmulator")]
    public class DiagnosticsTests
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

        // G-DIAG-001-2. The Gateway transport records one HttpResponseStats entry per HTTP exchange inside the
        // "Client Side Request Stats" datum; this is the gateway-statistics payload of the diagnostics JSON.
        [TestMethod]
        [Timeout(60000)]
        public async Task GatewayCreateDiagnosticsJsonContainsGatewayStatistics()
        {
            (CosmosClient client, ObservingHttpHandler observer) = this.fixture.CreateClient();
            Container container = client.GetContainer(EmulatorControlFixture.DatabaseId, EmulatorControlFixture.ContainerId);
            ItemResponse<JObject> created = await container.CreateItemAsync(
                new JObject { ["id"] = "diag", ["pk"] = "diag" }, new PartitionKey("diag"),
                cancellationToken: this.fixture.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            Assert.IsFalse(string.IsNullOrEmpty(created.ActivityId));

            string json = created.Diagnostics.ToString();
            this.TestContext.WriteLine(json);
            JObject diagnostics = JObject.Parse(json);
            JObject[] statsData = Descendants(diagnostics)
                .Select(node => node["data"]?["Client Side Request Stats"] as JObject)
                .Where(datum => datum != null)
                .ToArray();
            Assert.AreEqual(1, statsData.Length, "Exactly one Gateway request-statistics datum is expected for one create.");
            JObject[] gateway = statsData[0]["HttpResponseStats"].Values<JObject>().ToArray();
            JObject[] documents = gateway.Where(entry => (string)entry["ResourceType"] == "Document").ToArray();
            Assert.AreEqual(1, documents.Length, json);
            JObject entry = documents[0];
            Assert.AreEqual(nameof(HttpStatusCode.Created), (string)entry["StatusCode"]);
            Assert.AreEqual("POST", (string)entry["HttpMethod"]);
            Uri requestUri = new Uri((string)entry["RequestUri"]);
            Assert.AreEqual(client.Endpoint.Authority, requestUri.Authority);
            Assert.AreEqual(created.ActivityId, (string)entry["ActivityId"]);

            ObservedRequest post = observer.Documents(EmulatorControlFixture.ContainerId)
                .Single(request => request.Method == System.Net.Http.HttpMethod.Post);
            Assert.AreEqual(HttpStatusCode.Created, post.Status);
            Assert.AreEqual(post.Header("x-ms-activity-id"), (string)entry["ActivityId"]);
            Assert.AreEqual(post.Endpoint.Authority, requestUri.Authority);
        }

        private static IEnumerable<JObject> Descendants(JObject node)
        {
            yield return node;
            if (node["children"] is JArray children)
            {
                foreach (JObject child in children.OfType<JObject>().SelectMany(Descendants))
                {
                    yield return child;
                }
            }
        }
    }
}
