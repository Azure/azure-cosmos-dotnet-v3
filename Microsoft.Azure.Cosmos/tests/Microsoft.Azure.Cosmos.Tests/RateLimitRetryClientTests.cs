//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    /// <summary>
    /// Client-level coverage for 429 retry limits (CosmosClientOptions.MaxRetryAttemptsOnRateLimitedRequests
    /// and MaxRetryWaitTimeOnRateLimitedRequests) using a Gateway-mode HTTP fake.
    /// </summary>
    [TestClass]
    public class RateLimitRetryClientTests
    {
        private const string DatabaseName = "db";
        private const string ContainerName = "coll";
        private const string ContainerRid = "ccZ1ANCszwk=";

        [TestMethod]
        [DataRow(0, DisplayName = "N=0 -> 1 send")]
        [DataRow(1, DisplayName = "N=1 -> 2 sends")]
        [DataRow(3, DisplayName = "N=3 -> 4 sends")]
        public async Task ReadItem_AlwaysThrottled_SendsExactlyMaxRetriesPlusOneThenThrows429(int maxRetries)
        {
            (int sends, CosmosException exception) = await ReadItemAgainstThrottlingGatewayAsync(
                maxRetryAttempts: maxRetries,
                maxRetryWaitTime: TimeSpan.FromSeconds(30),
                retryAfterMs: 10,
                throttledResponses: int.MaxValue);

            Assert.IsNotNull(exception, "Expected the throttled read to surface a CosmosException");
            Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
            Assert.AreEqual(maxRetries + 1, sends, $"MaxRetryAttemptsOnRateLimitedRequests={maxRetries} must yield exactly {maxRetries + 1} item sends");
        }

        [TestMethod]
        public async Task ReadItem_ThrottledFewerTimesThanLimit_Succeeds()
        {
            // Negative control for the exhaustion test: the same fake recovers before the budget is spent.
            (int sends, CosmosException exception) = await ReadItemAgainstThrottlingGatewayAsync(
                maxRetryAttempts: 3,
                maxRetryWaitTime: TimeSpan.FromSeconds(30),
                retryAfterMs: 10,
                throttledResponses: 2);

            Assert.IsNull(exception, exception?.ToString());
            Assert.AreEqual(3, sends);
        }

        [TestMethod]
        public async Task ReadItem_CumulativeRetryAfterExceedsMaxWaitTime_StopsBeforeAttemptLimit()
        {
            // retry-after 400ms, wait budget 1s: retries are allowed while cumulative delay <= 1s,
            // i.e. 400ms + 400ms = 800ms (2 retries); the third would reach 1200ms and is refused.
            (int sends, CosmosException exception) = await ReadItemAgainstThrottlingGatewayAsync(
                maxRetryAttempts: 100,
                maxRetryWaitTime: TimeSpan.FromSeconds(1),
                retryAfterMs: 400,
                throttledResponses: int.MaxValue);

            Assert.IsNotNull(exception);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
            Assert.AreEqual(3, sends, "Wait-time budget, not the attempt limit (100), must bound the retries");
        }

        [TestMethod]
        public async Task ReadItem_RetryAfterNotBelowMaxWaitTime_IsNotRetried()
        {
            // A single retry-after >= MaxRetryWaitTime is refused outright (retryDelay < maxWaitTime is required).
            (int sends, CosmosException exception) = await ReadItemAgainstThrottlingGatewayAsync(
                maxRetryAttempts: 100,
                maxRetryWaitTime: TimeSpan.FromSeconds(1),
                retryAfterMs: 1000,
                throttledResponses: int.MaxValue);

            Assert.IsNotNull(exception);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
            Assert.AreEqual(1, sends);
        }

        private static async Task<(int sends, CosmosException exception)> ReadItemAgainstThrottlingGatewayAsync(
            int maxRetryAttempts,
            TimeSpan maxRetryWaitTime,
            int retryAfterMs,
            int throttledResponses)
        {
            Mock<IHttpHandler> mockHttpHandler = new Mock<IHttpHandler>(MockBehavior.Strict);
            // Catch-all for unrelated background probes (e.g. VM metadata); specific setups below take precedence.
            mockHttpHandler.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>((r, c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }));
            Uri endpoint = MockSetupsHelper.SetupSingleRegionAccount(
                nameof(RateLimitRetryClientTests).ToLowerInvariant(),
                consistencyLevel: Cosmos.ConsistencyLevel.Session,
                mockHttpHandler,
                out string regionEndpoint);

            MockSetupsHelper.SetupContainerProperties(
                mockHttpHandler,
                regionEndpoint,
                DatabaseName,
                ContainerName,
                ContainerRid);

            int pkRangeReads = 0;
            mockHttpHandler.Setup(x => x.SendAsync(
                    It.Is<HttpRequestMessage>(m => m.RequestUri.AbsolutePath.Contains("/pkranges")),
                    It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>((r, c) => Task.FromResult(
                    Interlocked.Increment(ref pkRangeReads) == 1
                        ? CreatePkRangesResponse()
                        : new HttpResponseMessage(HttpStatusCode.NotModified)));

            int sends = 0;
            Uri itemUri = new Uri($"{regionEndpoint}/dbs/{DatabaseName}/colls/{ContainerName}/docs/item1");
            mockHttpHandler.Setup(x => x.SendAsync(
                    It.Is<HttpRequestMessage>(m => m.RequestUri == itemUri),
                    It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>((r, c) =>
                {
                    int current = Interlocked.Increment(ref sends);
                    if (current <= throttledResponses)
                    {
                        HttpResponseMessage throttled = new HttpResponseMessage((HttpStatusCode)429)
                        {
                            Content = new StringContent("{\"code\":\"429\",\"message\":\"throttled\"}"),
                        };
                        throttled.Headers.Add(HttpConstants.HttpHeaders.RetryAfterInMilliseconds, retryAfterMs.ToString());
                        throttled.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                        return Task.FromResult(throttled);
                    }

                    HttpResponseMessage ok = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"id\":\"item1\",\"pk\":\"pk1\"}"),
                    };
                    ok.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
                    return Task.FromResult(ok);
                });

            CosmosClientOptions options = new CosmosClientOptions()
            {
                ConnectionMode = ConnectionMode.Gateway,
                MaxRetryAttemptsOnRateLimitedRequests = maxRetryAttempts,
                MaxRetryWaitTimeOnRateLimitedRequests = maxRetryWaitTime,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
            };

            using CosmosClient client = new CosmosClient(
                endpoint.ToString(),
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                options);
            Container container = client.GetContainer(DatabaseName, ContainerName);

            try
            {
                await container.ReadItemAsync<Dictionary<string, object>>("item1", new Cosmos.PartitionKey("pk1"), cancellationToken: new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
                return (sends, null);
            }
            catch (CosmosException ex)
            {
                return (sends, ex);
            }
        }

        private static HttpResponseMessage CreatePkRangesResponse()
        {
            string body = "{\"_rid\":\"" + ContainerRid + "\",\"_count\":1,\"PartitionKeyRanges\":[{\"id\":\"0\",\"_rid\":\"ccZ1ANCszwkCAAAAAAAAUA==\",\"minInclusive\":\"\",\"maxExclusive\":\"FF\",\"parents\":[]}]}";
            HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            response.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.ETag, "\"1\"");
            return response;
        }
    }
}
