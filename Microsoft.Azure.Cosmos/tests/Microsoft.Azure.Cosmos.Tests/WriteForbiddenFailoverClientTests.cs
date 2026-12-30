//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json;

    /// <summary>
    /// Client-level coverage for single-master write failover on 403/3 (WriteForbidden):
    /// the SDK refreshes account metadata and resends the write to the new write region.
    /// </summary>
    [TestClass]
    public class WriteForbiddenFailoverClientTests
    {
        private const string AccountName = "writeforbiddenfailover";
        private const string DatabaseName = "db";
        private const string ContainerName = "coll";
        private const string ContainerRid = "ccZ1ANCszwk=";
        private static readonly string EastEndpoint = $"https://{AccountName}-eastus.documents.azure.com:443/";
        private static readonly string WestEndpoint = $"https://{AccountName}-westus.documents.azure.com:443/";

        [TestMethod]
        public async Task CreateItem_WriteForbiddenFromWriteRegion_RefreshesAccountAndSucceedsInNewWriteRegion()
        {
            FailoverFake fake = new FailoverFake(eastSubStatus: (int)SubStatusCodes.WriteForbidden);

            ItemResponse<Dictionary<string, object>> response = await fake.CreateAsync();

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            CollectionAssert.AreEqual(
                new[] { "eastus", "westus" },
                fake.CreateHosts.ToArray(),
                "Expected exactly one write to the original region then one to the failed-over region");
            Assert.IsTrue(fake.AccountReadsAfterForbidden >= 1, "403/3 must trigger an account metadata refresh");

            IReadOnlyList<(string regionName, Uri uri)> contacted = response.Diagnostics.GetContactedRegions();
            CollectionAssert.IsSubsetOf(
                new[] { Regions.EastUS, Regions.WestUS },
                contacted.Select(r => r.regionName).ToArray(),
                "Diagnostics must show both regions: " + string.Join(",", contacted.Select(r => r.regionName)));
        }

        [TestMethod]
        public async Task CreateItem_ForbiddenWithoutWriteForbiddenSubStatus_IsNotRetried()
        {
            // Negative control: plain 403 (substatus 0) must not trigger the failover path.
            FailoverFake fake = new FailoverFake(eastSubStatus: 0);

            CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(() => fake.CreateAsync());

            Assert.AreEqual(HttpStatusCode.Forbidden, exception.StatusCode);
            Assert.AreEqual(0, exception.SubStatusCode);
            CollectionAssert.AreEqual(new[] { "eastus" }, fake.CreateHosts.ToArray());
            Assert.AreEqual(0, fake.AccountReadsAfterForbidden);
        }

        private sealed class FailoverFake
        {
            private readonly Mock<IHttpHandler> handler = new Mock<IHttpHandler>(MockBehavior.Strict);
            private readonly int eastSubStatus;
            private int forbiddenReturned;
            private int accountReadsAfterForbidden;
            private int pkRangeReads;

            public FailoverFake(int eastSubStatus)
            {
                this.eastSubStatus = eastSubStatus;

                this.handler.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                    .Returns<HttpRequestMessage, CancellationToken>((r, c) => Task.FromResult(this.Route(r)));
            }

            public List<string> CreateHosts { get; } = new List<string>();

            public int AccountReadsAfterForbidden => Volatile.Read(ref this.accountReadsAfterForbidden);

            public async Task<ItemResponse<Dictionary<string, object>>> CreateAsync()
            {
                CosmosClientOptions options = new CosmosClientOptions()
                {
                    ConnectionMode = ConnectionMode.Gateway,
                    ApplicationPreferredRegions = new List<string> { Regions.EastUS, Regions.WestUS },
                    HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(this.handler.Object)),
                };

                using CosmosClient client = new CosmosClient(
                    $"https://{AccountName}.documents.azure.com:443/",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                    options);

                return await client.GetContainer(DatabaseName, ContainerName).CreateItemAsync(
                    new Dictionary<string, object> { { "id", "item1" }, { "pk", "pk1" } },
                    new Cosmos.PartitionKey("pk1"),
                    cancellationToken: new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
            }

            private HttpResponseMessage Route(HttpRequestMessage request)
            {
                string path = request.RequestUri.AbsolutePath.TrimEnd('/');
                string host = request.RequestUri.Host;

                if (!host.StartsWith(AccountName))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                }

                if (path.Length == 0)
                {
                    bool failedOver = Volatile.Read(ref this.forbiddenReturned) > 0;
                    if (failedOver)
                    {
                        Interlocked.Increment(ref this.accountReadsAfterForbidden);
                    }

                    return Json(HttpStatusCode.OK, CreateAccount(writeEndpoint: failedOver ? WestEndpoint : EastEndpoint));
                }

                if (path.EndsWith("/pkranges"))
                {
                    if (Interlocked.Increment(ref this.pkRangeReads) > 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotModified);
                    }

                    HttpResponseMessage pk = Json(
                        HttpStatusCode.OK,
                        "{\"_rid\":\"" + ContainerRid + "\",\"_count\":1,\"PartitionKeyRanges\":[{\"id\":\"0\",\"_rid\":\"ccZ1ANCszwkCAAAAAAAAUA==\",\"minInclusive\":\"\",\"maxExclusive\":\"FF\",\"parents\":[]}]}");
                    pk.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.ETag, "\"1\"");
                    return pk;
                }

                if (path == $"/dbs/{DatabaseName}/colls/{ContainerName}")
                {
                    ContainerProperties properties = ContainerProperties.CreateWithResourceId(ContainerRid);
                    properties.Id = ContainerName;
                    properties.PartitionKey = new PartitionKeyDefinition { Paths = new Collection<string> { "/pk" } };
                    return Json(HttpStatusCode.OK, JsonConvert.SerializeObject(properties));
                }

                if (path == $"/dbs/{DatabaseName}/colls/{ContainerName}/docs" && request.Method == HttpMethod.Post)
                {
                    string region = host.Contains("-eastus") ? "eastus" : host.Contains("-westus") ? "westus" : host;
                    lock (this.CreateHosts)
                    {
                        this.CreateHosts.Add(region);
                    }

                    if (region == "eastus")
                    {
                        HttpResponseMessage forbidden = Json(HttpStatusCode.Forbidden, "{\"code\":\"Forbidden\",\"message\":\"write forbidden\"}");
                        forbidden.Headers.Add(WFConstants.BackendHeaders.SubStatus, this.eastSubStatus.ToString());
                        Interlocked.Increment(ref this.forbiddenReturned);
                        return forbidden;
                    }

                    return Json(HttpStatusCode.Created, "{\"id\":\"item1\",\"pk\":\"pk1\"}");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }

            private static HttpResponseMessage Json(HttpStatusCode status, string body)
            {
                HttpResponseMessage message = new HttpResponseMessage(status) { Content = new StringContent(body) };
                message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                return message;
            }

            private static string CreateAccount(string writeEndpoint)
            {
                AccountRegion east = new AccountRegion { Name = "East US", Endpoint = EastEndpoint };
                AccountRegion west = new AccountRegion { Name = "West US", Endpoint = WestEndpoint };
                AccountRegion writer = writeEndpoint == EastEndpoint ? east : west;
                AccountProperties account = new AccountProperties
                {
                    Id = AccountName,
                    WriteLocationsInternal = new Collection<AccountRegion> { writer },
                    ReadLocationsInternal = new Collection<AccountRegion> { writer, writer == east ? west : east },
                    EnableMultipleWriteLocations = false,
                    Consistency = new AccountConsistency { DefaultConsistencyLevel = Cosmos.ConsistencyLevel.Session },
                    SystemReplicationPolicy = new ReplicationPolicy { MinReplicaSetSize = 3, MaxReplicaSetSize = 4 },
                    ReadPolicy = new ReadPolicy { PrimaryReadCoefficient = 1, SecondaryReadCoefficient = 1 },
                    ReplicationPolicy = new ReplicationPolicy { AsyncReplication = false, MinReplicaSetSize = 3, MaxReplicaSetSize = 4 },
                };
                return JsonConvert.SerializeObject(account);
            }
        }
    }
}
