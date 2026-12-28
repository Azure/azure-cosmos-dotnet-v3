//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class CosmosReadManyFaultInjectionTests
    {
        [TestMethod]
        [DataRow(ConnectionMode.Direct, false)]
        [DataRow(ConnectionMode.Direct, true)]
        [DataRow(ConnectionMode.Gateway, false)]
        [DataRow(ConnectionMode.Gateway, true)]
        public async Task ReadManyCancelsConcurrentQueryOnTerminal429(ConnectionMode mode, bool useStream)
        {
            BlockFirstQueryHandler handler = new BlockFirstQueryHandler();
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = mode,
                ConsistencyLevel = ConsistencyLevel.Eventual,
                MaxRetryAttemptsOnRateLimitedRequests = 1,
            };
            options.CustomHandlers.Add(handler);
            (Action Enable, Func<long> GetHitCount) throttle = ConfigureQueryThrottle(options, hitLimit: 2);
            using CosmosClient client = TestCommon.CreateCosmosClient(options);
            Database database = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                ContainerResponse created = await database.CreateContainerAsync("items", "/pk", throughput: 20000);
                Dictionary<string, string> keysByRange = await CosmosReadManyItemsTests.PickOnePkPerPhysicalPartitionAsync(
                    created.Container, created.Resource, i => $"pk-{i}", candidatePkCount: 100);
                Assert.IsTrue(keysByRange.Count >= 2, "The test requires two physical partitions.");
                List<(string, PartitionKey)> items = new List<(string, PartitionKey)>();
                foreach (string pk in keysByRange.Values.Take(2))
                {
                    items.Add(("a", new PartitionKey(pk)));
                    items.Add(("b", new PartitionKey(pk)));
                }

                using CancellationTokenSource caller = new CancellationTokenSource();
                throttle.Enable();
                if (useStream)
                {
                    using ResponseMessage response = await created.Container.ReadManyItemsStreamAsync(items, cancellationToken: caller.Token);
                    Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
                }
                else
                {
                    CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(
                        () => created.Container.ReadManyItemsAsync<object>(items, cancellationToken: caller.Token));
                    Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
                }

                Assert.AreEqual(2L, throttle.GetHitCount());
                Assert.IsTrue(handler.BlockedQueryToken.IsCancellationRequested, "The in-flight sibling query must be canceled.");
                Assert.IsFalse(caller.IsCancellationRequested);
            }
            finally
            {
                await database.DeleteAsync();
            }
        }

        private sealed class BlockFirstQueryHandler : RequestHandler
        {
            private int queryCount;

            public CancellationToken BlockedQueryToken { get; private set; }

            public override async Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
            {
                // Only the second query reaches fault injection, regardless of partition scheduling order.
                if (request.OperationType == Documents.OperationType.Query && Interlocked.Increment(ref this.queryCount) == 1)
                {
                    this.BlockedQueryToken = cancellationToken;
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                    Assert.Fail("The sibling query did not observe cancellation after the terminal 429.");
                }

                return await base.SendAsync(request, cancellationToken);
            }
        }

        [TestMethod]
        [DataRow(ConnectionMode.Direct, false)]
        [DataRow(ConnectionMode.Direct, true)]
        [DataRow(ConnectionMode.Gateway, false)]
        [DataRow(ConnectionMode.Gateway, true)]
        public Task ReadManyRetriesOnlyThrottledPartitionAndReturnsAllItems(ConnectionMode mode, bool useStream)
        {
            return VerifyReadManyRetriesAsync(mode, useStream, maxRetries: 3, faultsPerPartition: new[] { 2, 0 });
        }

        [TestMethod]
        [DataRow(ConnectionMode.Direct)]
        [DataRow(ConnectionMode.Gateway)]
        public Task ReadManyAppliesRetryBudgetIndependentlyPerPhysicalPartition(ConnectionMode mode)
        {
            // Three retries would exceed a shared budget of two, but each partition needs only one.
            return VerifyReadManyRetriesAsync(mode, useStream: false, maxRetries: 2, faultsPerPartition: new[] { 1, 1, 1 });
        }

        [TestMethod]
        [DataRow(FaultInjectionServerErrorType.RetryWith)]
        [DataRow(FaultInjectionServerErrorType.ReadSessionNotAvailable)]
        public Task ReadManyDirectRetriesOnlyAffectedPartition(FaultInjectionServerErrorType fault)
        {
            return VerifyReadManyRetriesAsync(ConnectionMode.Direct, useStream: false, maxRetries: 0, faultsPerPartition: new[] { 1, 0 }, fault: fault);
        }

        private static async Task<(string[] RangeIds, List<(string id, PartitionKey partitionKey)> Items)> SeedPartitionsAsync(
            ContainerResponse created, int partitionCount)
        {
            Dictionary<string, string> keysByRange = await CosmosReadManyItemsTests.PickOnePkPerPhysicalPartitionAsync(
                created.Container, created.Resource, i => $"pk-{i}", candidatePkCount: 100);
            Assert.IsTrue(keysByRange.Count >= partitionCount, $"The test requires {partitionCount} physical partitions.");
            string[] rangeIds = keysByRange.Keys.Take(partitionCount).ToArray();
            List<(string, PartitionKey)> items = new List<(string, PartitionKey)>();
            foreach (string rangeId in rangeIds)
            {
                // Two items per physical partition keep every request on the query path.
                string pk = keysByRange[rangeId];
                for (int i = 0; i < 2; i++)
                {
                    string id = $"{pk}-{i}";
                    await created.Container.CreateItemAsync(new { id, pk });
                    items.Add((id, new PartitionKey(pk)));
                }
            }

            return (rangeIds, items);
        }

        private static async Task VerifyReadManyRetriesAsync(
            ConnectionMode mode, bool useStream, int maxRetries, int[] faultsPerPartition,
            FaultInjectionServerErrorType fault = FaultInjectionServerErrorType.TooManyRequests)
        {
            using CosmosClient setupClient = TestCommon.CreateCosmosClient();
            Database database = await setupClient.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                int partitionCount = faultsPerPartition.Length;
                ContainerResponse created = await database.CreateContainerAsync("items", "/pk", throughput: 10000 * partitionCount);
                (string[] rangeIds, List<(string id, PartitionKey partitionKey)> items) = await SeedPartitionsAsync(created, partitionCount);
                // Count physical attempts below the retry policy, including the injected failures.
                ConcurrentDictionary<string, int> queryAttempts = new ConcurrentDictionary<string, int>();
                CosmosClientOptions options = new CosmosClientOptions
                {
                    ConnectionMode = mode,
                    ConsistencyLevel = fault == FaultInjectionServerErrorType.ReadSessionNotAvailable
                        ? ConsistencyLevel.Session
                        : ConsistencyLevel.Eventual,
                    MaxRetryAttemptsOnRateLimitedRequests = maxRetries,
                };
                List<FaultInjectionRule> rules = new List<FaultInjectionRule>();
                if (mode == ConnectionMode.Gateway)
                {
                    options.HttpClientFactory = () => new HttpClient(CreateGatewayQueryHandler(
                        HttpStatusCode.TooManyRequests,
                        (range, endpoint) =>
                        {
                            int attempt = queryAttempts.AddOrUpdate(range, 1, (_, count) => count + 1);
                            return attempt <= faultsPerPartition[Array.IndexOf(rangeIds, range)];
                        }));
                }
                else
                {
                    for (int rangeIndex = 0; rangeIndex < partitionCount; rangeIndex++)
                    {
                        if (faultsPerPartition[rangeIndex] == 0)
                        {
                            continue;
                        }

                        string rangeId = rangeIds[rangeIndex];
                        rules.Add(new FaultInjectionRuleBuilder(
                            id: $"{fault}-read-many-partition-{rangeId}",
                            condition: new FaultInjectionConditionBuilder()
                                .WithOperationType(FaultInjectionOperationType.QueryItem)
                                .WithConnectionType(FaultInjectionConnectionType.Direct)
                                .WithEndpoint(new FaultInjectionEndpointBuilder(
                                    database.Id, created.Container.Id, new FeedRangePartitionKeyRange(rangeId)).Build())
                                .Build(),
                            result: FaultInjectionResultBuilder.GetResultBuilder(fault).Build())
                            .WithHitLimit(faultsPerPartition[rangeIndex])
                            .Build());
                    }

                    options.FaultInjector = new FaultInjector(rules);
                    options.TransportClientHandlerFactory = transport => new TransportClientHelper.TransportClientWrapper(
                        transport,
                        interceptor: (uri, operation, request) =>
                        {
                            if (request.OperationType == Documents.OperationType.Query)
                            {
                                queryAttempts.AddOrUpdate(request.RequestContext.ResolvedPartitionKeyRange.Id, 1, (_, count) => count + 1);
                            }
                        });
                }

                using CosmosClient client = TestCommon.CreateCosmosClient(options);
                Container container = client.GetContainer(database.Id, created.Container.Id);

                IEnumerable<ToDoActivity> results;
                if (useStream)
                {
                    using ResponseMessage response = await container.ReadManyItemsStreamAsync(items);
                    response.EnsureSuccessStatusCode();
                    results = client.ClientContext.SerializerCore.FromFeedStream<ToDoActivity>(
                        CosmosFeedResponseSerializer.GetStreamWithoutServiceEnvelope(response.Content));
                }
                else
                {
                    results = await container.ReadManyItemsAsync<ToDoActivity>(items);
                }

                CollectionAssert.AreEquivalent(items.Select(item => item.id).ToArray(), results.Select(item => item.id).ToArray());
                foreach (FaultInjectionRule rule in rules)
                {
                    Assert.AreEqual((long)rule.GetHitLimit(), rule.GetHitCount(), rule.GetId());
                }

                for (int i = 0; i < partitionCount; i++)
                {
                    Assert.AreEqual(1 + faultsPerPartition[i], queryAttempts[rangeIds[i]],
                        $"Unexpected number of query attempts for physical partition {rangeIds[i]}.");
                }
            }
            finally
            {
                await database.DeleteAsync();
            }
        }

        [TestMethod]
        [DataRow(ConnectionMode.Direct, HttpStatusCode.InternalServerError, true)]
        [DataRow(ConnectionMode.Gateway, HttpStatusCode.InternalServerError, true)]
        [DataRow(ConnectionMode.Direct, HttpStatusCode.ServiceUnavailable, false)]
        [DataRow(ConnectionMode.Gateway, HttpStatusCode.ServiceUnavailable, false)]
        [DataRow(ConnectionMode.Direct, HttpStatusCode.ServiceUnavailable, true)]
        [DataRow(ConnectionMode.Gateway, HttpStatusCode.ServiceUnavailable, true)]
        [DoNotParallelize]
        public async Task ReadManyRetriesOnlyFailedPartitionInSecondRegion(
            ConnectionMode mode, HttpStatusCode status, bool enableCircuitBreaker)
        {
            (Uri primary, Uri secondary) = GetEmulatorRegionEndpoints();
            using CosmosClient setupClient = TestCommon.CreateCosmosClient();
            string threshold = ConfigurationManager.CircuitBreakerConsecutiveFailureCountForReads;
            string originalThreshold = Environment.GetEnvironmentVariable(threshold);
            Database database = await setupClient.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                ContainerResponse created = await database.CreateContainerAsync("items", "/pk", throughput: 20000);
                (string[] ranges, List<(string id, PartitionKey partitionKey)> items) = await SeedPartitionsAsync(created, 2);
                ConcurrentQueue<(string Range, Uri Endpoint)> attempts = new ConcurrentQueue<(string, Uri)>();
                int primaryAttemptsForFaultedRange = 0;

                bool InjectFailure(string range, Uri endpoint)
                {
                    attempts.Enqueue((range, endpoint));
                    return range == ranges[0] && endpoint == primary && Interlocked.Increment(ref primaryAttemptsForFaultedRange) == 1;
                }

                // When enabled, open the partition-level circuit breaker on the first 503.
                Environment.SetEnvironmentVariable(threshold, "0");
                using CosmosClient client = CreateRegionalClient(mode, status, primary, secondary, enableCircuitBreaker, InjectFailure);
                Container container = client.GetContainer(database.Id, created.Container.Id);
                using ResponseMessage response = await container.ReadManyItemsStreamAsync(items);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, string.Join(", ", attempts));
                ToDoActivity[] result = client.ClientContext.SerializerCore.FromFeedStream<ToDoActivity>(
                    CosmosFeedResponseSerializer.GetStreamWithoutServiceEnvelope(response.Content));
                CollectionAssert.AreEquivalent(items.Select(item => item.id).ToArray(), result.Select(item => item.id).ToArray());
                CollectionAssert.AreEqual(
                    new[] { primary, secondary },
                    attempts.Where(a => a.Range == ranges[0]).Select(a => a.Endpoint).ToArray(),
                    "Only the failed query should retry in the second region.");
                CollectionAssert.AreEqual(
                    new[] { primary },
                    attempts.Where(a => a.Range == ranges[1]).Select(a => a.Endpoint).ToArray(),
                    "The healthy partition must not be replayed.");

                attempts.Clear();
                FeedResponse<ToDoActivity> followUp = await container.ReadManyItemsAsync<ToDoActivity>(items);
                CollectionAssert.AreEquivalent(items.Select(item => item.id).ToArray(), followUp.Select(item => item.id).ToArray());
                Uri expected = enableCircuitBreaker && status == HttpStatusCode.ServiceUnavailable ? secondary : primary;
                CollectionAssert.AreEquivalent(new[] { (ranges[0], expected), (ranges[1], primary) }, attempts.ToArray(),
                    "Only a 503 with the circuit breaker enabled should redirect subsequent reads of the affected partition.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(threshold, originalThreshold);
                await database.DeleteAsync();
            }
        }

        [TestMethod]
        [DataRow(ConnectionMode.Direct, HttpStatusCode.InternalServerError)]
        [DataRow(ConnectionMode.Gateway, HttpStatusCode.InternalServerError)]
        [DataRow(ConnectionMode.Direct, HttpStatusCode.ServiceUnavailable)]
        [DataRow(ConnectionMode.Gateway, HttpStatusCode.ServiceUnavailable)]
        public async Task ReadManySurfacesServerErrorAfterBothRegionsFail(ConnectionMode mode, HttpStatusCode status)
        {
            (Uri primary, Uri secondary) = GetEmulatorRegionEndpoints();
            ConcurrentQueue<Uri> attempts = new ConcurrentQueue<Uri>();
            using CosmosClient client = CreateRegionalClient(mode, status, primary, secondary, enableCircuitBreaker: false, (range, endpoint) =>
            {
                attempts.Enqueue(endpoint);
                // Bound the repro even if the outer paginator restarts the failed page.
                return attempts.Count <= 3;
            });
            Database database = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                Container container = await database.CreateContainerAsync("items", "/pk");
                PartitionKey key = new PartitionKey("shared");
                CosmosException error = await Assert.ThrowsExceptionAsync<CosmosException>(
                    () => container.ReadManyItemsAsync<object>(new[] { ("a", key), ("b", key) }));
                Assert.AreEqual(status, error.StatusCode);
                CollectionAssert.AreEqual(new[] { primary, secondary }, attempts.ToArray(),
                    "A terminal error must not restart the page with a new regional retry budget.");
            }
            finally
            {
                await database.DeleteAsync();
            }
        }

        private static (Uri Primary, Uri Secondary) GetEmulatorRegionEndpoints()
        {
            Uri primary = new Uri(TestCommon.GetAccountInfo().endpoint);
            Assert.IsTrue(primary.IsLoopback, "Simulated regions require the local emulator.");
            Uri secondary = new UriBuilder(primary) { Host = primary.Host == "localhost" ? "127.0.0.1" : "localhost" }.Uri;
            return (primary, secondary);
        }

        private static HttpClientHandlerHelper CreateGatewayQueryHandler(HttpStatusCode status, Func<string, Uri, bool> injectFailure)
        {
            return new HttpClientHandlerHelper
            {
                RequestCallBack = (request, token) =>
                {
                    if (request.Method == HttpMethod.Post && request.Headers.Contains(Documents.HttpConstants.HttpHeaders.IsQuery) &&
                        request.Headers.TryGetValues(
                        Documents.HttpConstants.HttpHeaders.PartitionKeyRangeId, out IEnumerable<string> values))
                    {
                        string range = Documents.PartitionKeyRangeIdentity.FromHeader(values.Single()).PartitionKeyRangeId;
                        Uri endpoint = new Uri(request.RequestUri.GetLeftPart(UriPartial.Authority));
                        if (injectFailure(range, endpoint))
                        {
                            HttpResponseMessage response = new HttpResponseMessage(status)
                            {
                                RequestMessage = request,
                                Content = new StringContent("{}"),
                            };
                            if (status == HttpStatusCode.TooManyRequests)
                            {
                                response.Headers.Add(Documents.HttpConstants.HttpHeaders.RetryAfterInMilliseconds, "500");
                                response.Headers.Add(Documents.WFConstants.BackendHeaders.SubStatus,
                                    ((int)Documents.SubStatusCodes.RUBudgetExceeded).ToString(CultureInfo.InvariantCulture));
                            }

                            return Task.FromResult(response);
                        }
                    }

                    return null;
                },
            };
        }

        private static CosmosClient CreateRegionalClient(
            ConnectionMode mode,
            HttpStatusCode status,
            Uri primary,
            Uri secondary,
            bool enableCircuitBreaker,
            Func<string, Uri, bool> injectFailure)
        {
            // Advertise the same emulator under two loopback aliases to exercise SDK region selection.
            HttpClientHandlerHelper http = CreateGatewayQueryHandler(status, injectFailure);
            http.ResponseIntercepter = async (response, request) =>
            {
                if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/" && response.IsSuccessStatusCode)
                {
                    using HttpContent content = response.Content;
                    JObject account = JObject.Parse(await content.ReadAsStringAsync());
                    JObject first = new JObject { ["name"] = Regions.EastUS, ["databaseAccountEndpoint"] = primary.AbsoluteUri };
                    JObject second = new JObject { ["name"] = Regions.WestUS, ["databaseAccountEndpoint"] = secondary.AbsoluteUri };
                    account["writableLocations"] = new JArray(first);
                    account["readableLocations"] = new JArray(first, second);
                    response.Content = new StringContent(account.ToString());
                }

                return response;
            };

            return TestCommon.CreateCosmosClient(new CosmosClientOptions
            {
                ConnectionMode = mode,
                ConsistencyLevel = ConsistencyLevel.Eventual,
                DisablePartitionLevelFailover = true,
                EnablePartitionLevelCircuitBreaker = enableCircuitBreaker,
                ApplicationPreferredRegions = new[] { Regions.EastUS, Regions.WestUS },
                HttpClientFactory = () => new HttpClient(http),
                TransportClientHandlerFactory = transport => new TransportClientHelper.TransportClientWrapper(
                    transport,
                    interceptorWithStoreResult: (uri, operation, request) =>
                    {
                        if (request.OperationType == Documents.OperationType.Query &&
                            injectFailure(request.RequestContext.ResolvedPartitionKeyRange.Id, request.RequestContext.LocationEndpointToRoute))
                        {
                            Documents.Collections.RequestNameValueCollection headers = new Documents.Collections.RequestNameValueCollection();
                            headers.Set(Documents.WFConstants.BackendHeaders.LocalLSN, "1");
                            return new Documents.StoreResponse
                            {
                                Status = (int)status,
                                Headers = headers,
                                ResponseBody = new MemoryStream(),
                            };
                        }

                        return null;
                    }),
            });
        }

        [TestMethod]
        [DataRow(FaultInjectionServerErrorType.RetryWith, 449, 0)]
        [DataRow(FaultInjectionServerErrorType.ReadSessionNotAvailable, 404, 1002)]
        public async Task ReadManyDirectSurfacesTerminalQueryFailure(
            FaultInjectionServerErrorType fault, int expectedStatus, int expectedSubStatus)
        {
            FaultInjectionRule rule = new FaultInjectionRuleBuilder(
                id: "read-many-direct-error",
                condition: new FaultInjectionConditionBuilder()
                    .WithConnectionType(FaultInjectionConnectionType.Direct)
                    .WithOperationType(FaultInjectionOperationType.QueryItem)
                    .Build(),
                result: FaultInjectionResultBuilder.GetResultBuilder(fault).Build())
                .Build();
            FaultInjector injector = new FaultInjector(new List<FaultInjectionRule> { rule });
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = fault == FaultInjectionServerErrorType.ReadSessionNotAvailable
                    ? ConsistencyLevel.Session
                    : ConsistencyLevel.Eventual,
                TotalWaitTimeForRetryWithMilliseconds = 0,
                EnableRemoteRegionPreferredForSessionRetry = true,
            };
            options.SessionRetryOptions.MaxInRegionRetryCount = 0;
            // Count logical page reads, not the replica attempts made by the Direct retry policies.
            int queryPages = 0;
            options.CustomHandlers.Add(new RequestHandlerHelper
            {
                UpdateRequestMessage = request =>
                {
                    if (request.OperationType == Documents.OperationType.Query)
                    {
                        Assert.AreEqual(1, Interlocked.Increment(ref queryPages), "ReadMany must not restart the failed page.");
                    }
                },
            });
            using CosmosClient client = TestCommon.CreateCosmosClient(injector.GetFaultInjectionClientOptions(options));
            Database database = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                Container container = await database.CreateContainerAsync("items", "/pk");
                PartitionKey key = new PartitionKey("shared");
                using ResponseMessage response = await container.ReadManyItemsStreamAsync(new[] { ("a", key), ("b", key) });
                Assert.AreEqual(expectedStatus, (int)response.StatusCode);
                Assert.AreEqual(expectedSubStatus, (int)response.Headers.SubStatusCode);
                Assert.AreEqual(1, queryPages);
                Assert.IsTrue(rule.GetHitCount() > 0);
            }
            finally
            {
                await database.DeleteAsync();
            }
        }

        private static (Action Enable, Func<long> GetHitCount) ConfigureQueryThrottle(CosmosClientOptions options, int hitLimit)
        {
            if (options.ConnectionMode == ConnectionMode.Gateway)
            {
                bool enabled = false;
                long hits = 0;
                options.HttpClientFactory = () => new HttpClient(CreateGatewayQueryHandler(
                    HttpStatusCode.TooManyRequests,
                    (range, endpoint) => enabled && Interlocked.Increment(ref hits) <= hitLimit));
                return (() => enabled = true, () => Math.Min(Interlocked.Read(ref hits), hitLimit));
            }

            FaultInjectionRule throttleQueries = new FaultInjectionRuleBuilder(
                id: "throttle-read-many-queries",
                condition: new FaultInjectionConditionBuilder()
                    .WithOperationType(FaultInjectionOperationType.QueryItem)
                    .Build(),
                result: FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.TooManyRequests)
                    .Build())
                .WithHitLimit(hitLimit)
                .IsEnabled(false)
                .Build();
            options.FaultInjector = new FaultInjector(new List<FaultInjectionRule> { throttleQueries });
            return (throttleQueries.Enable, throttleQueries.GetHitCount);
        }

        [TestMethod]
        [DataRow(ConnectionMode.Direct, false, false)]
        [DataRow(ConnectionMode.Direct, false, true)]
        [DataRow(ConnectionMode.Direct, true, false)]
        [DataRow(ConnectionMode.Direct, true, true)]
        [DataRow(ConnectionMode.Gateway, false, false)]
        [DataRow(ConnectionMode.Gateway, false, true)]
        [DataRow(ConnectionMode.Gateway, true, false)]
        [DataRow(ConnectionMode.Gateway, true, true)]
        public async Task ReadManySurfaces429AfterQueryRetriesAreExhausted(ConnectionMode mode, bool useStream, bool throttleSecondPage)
        {
            const int maxRetries = 1;
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = mode,
                // Session consistency can turn injected 429s with LSN 0 into session errors.
                ConsistencyLevel = ConsistencyLevel.Eventual,
                MaxRetryAttemptsOnRateLimitedRequests = maxRetries,
            };
            // Let the query succeed after three retry cycles so a regression cannot loop forever.
            (Action Enable, Func<long> GetHitCount) throttleQueries = ConfigureQueryThrottle(options, 3 * (1 + maxRetries));

            if (throttleSecondPage)
            {
                options.CustomHandlers.Add(new RequestHandlerHelper
                {
                    UpdateRequestMessage = request =>
                    {
                        if (request.OperationType == Documents.OperationType.Query)
                        {
                            request.Headers.PageSize = "1";
                        }
                    },
                    CallBackOnResponse = (request, response) =>
                    {
                        if (request.OperationType == Documents.OperationType.Query && response.IsSuccessStatusCode
                            && !string.IsNullOrEmpty(response.Headers.ContinuationToken))
                        {
                            Assert.AreEqual("1", response.Headers.ItemCount, "Expected one item before throttling.");
                            throttleQueries.Enable();
                        }

                        return response;
                    },
                });
            }

            using CosmosClient client = TestCommon.CreateCosmosClient(options);
            Database database = await client.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                Container container = await database.CreateContainerAsync("items", "/pk");
                // Two IDs in the same partition force one query rather than individual point reads.
                PartitionKey partitionKey = new PartitionKey("shared");
                List<(string id, PartitionKey partitionKey)> items = new List<(string, PartitionKey)>
                {
                    ("a", partitionKey),
                    ("b", partitionKey),
                };
                foreach ((string id, PartitionKey pk) in items)
                {
                    await container.CreateItemAsync(new { id, pk = "shared" }, pk);
                }

                if (!throttleSecondPage)
                {
                    throttleQueries.Enable();
                }

                CosmosException exception;
                if (useStream)
                {
                    using ResponseMessage response = await container.ReadManyItemsStreamAsync(items);
                    Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
                    exception = Assert.ThrowsException<CosmosException>(() => response.EnsureSuccessStatusCode());
                }
                else
                {
                    exception = await Assert.ThrowsExceptionAsync<CosmosException>(
                        () => container.ReadManyItemsAsync<object>(items),
                        "ReadMany must throw rather than return an empty or partial result.");
                }

                Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
                Assert.AreEqual((int)Documents.SubStatusCodes.RUBudgetExceeded, exception.SubStatusCode);
                Assert.AreEqual(TimeSpan.FromMilliseconds(500), exception.RetryAfter);
                Assert.AreEqual(1L + maxRetries, throttleQueries.GetHitCount(),
                    "ReadMany must not start a new retry cycle for the same failed query page.");
            }
            finally
            {
                await database.DeleteAsync();
            }
        }
    }
}
