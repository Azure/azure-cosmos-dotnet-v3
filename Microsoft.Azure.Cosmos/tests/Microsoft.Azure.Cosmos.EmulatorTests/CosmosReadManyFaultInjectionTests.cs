//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CosmosReadManyFaultInjectionTests
    {
        [TestMethod]
        [DataRow(false, DisplayName = "Typed ReadMany retries only the throttled partition and returns all items")]
        [DataRow(true, DisplayName = "Stream ReadMany retries only the throttled partition and returns all items")]
        public async Task ReadManyRetriesOnlyThrottledPartitionAndReturnsAllItems(bool useStream)
        {
            using CosmosClient setupClient = TestCommon.CreateCosmosClient();
            Database database = await setupClient.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                ContainerResponse created = await database.CreateContainerAsync("items", "/pk", throughput: 20000);
                Dictionary<string, string> keysByRange = await CosmosReadManyItemsTests.PickOnePkPerPhysicalPartitionAsync(
                    created.Container, created.Resource, i => $"pk-{i}", candidatePkCount: 100);
                Assert.IsTrue(keysByRange.Count >= 2, "The test requires two physical partitions.");
                string[] rangeIds = keysByRange.Keys.Take(2).ToArray();
                string throttledRangeId = rangeIds[0];
                string healthyRangeId = rangeIds[1];

                // Two items per physical partition keep both requests on the query path.
                List<(string id, PartitionKey partitionKey)> items = new List<(string, PartitionKey)>();
                foreach (string rangeId in rangeIds)
                {
                    string pk = keysByRange[rangeId];
                    for (int i = 0; i < 2; i++)
                    {
                        string id = $"{pk}-{i}";
                        await created.Container.CreateItemAsync(new { id, pk });
                        items.Add((id, new PartitionKey(pk)));
                    }
                }

                const int throttles = 2;
                FaultInjectionRule throttleQueries = new FaultInjectionRuleBuilder(
                    id: "throttle-one-read-many-partition",
                    condition: new FaultInjectionConditionBuilder()
                        .WithOperationType(FaultInjectionOperationType.QueryItem)
                        .WithConnectionType(FaultInjectionConnectionType.Direct)
                        .WithEndpoint(new FaultInjectionEndpointBuilder(
                            database.Id, created.Container.Id, new FeedRangePartitionKeyRange(throttledRangeId)).Build())
                        .Build(),
                    result: FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.TooManyRequests)
                        .Build())
                    .WithHitLimit(throttles)
                    .Build();

                // Count physical attempts below the retry policy, including the injected failures.
                ConcurrentBag<string> queryAttempts = new ConcurrentBag<string>();
                CosmosClientOptions options = new CosmosClientOptions
                {
                    ConnectionMode = ConnectionMode.Direct,
                    ConsistencyLevel = ConsistencyLevel.Eventual,
                    MaxRetryAttemptsOnRateLimitedRequests = 3,
                    TransportClientHandlerFactory = transport => new TransportClientHelper.TransportClientWrapper(
                        transport,
                        interceptor: (uri, operation, request) =>
                        {
                            if (request.OperationType == Documents.OperationType.Query)
                            {
                                queryAttempts.Add(request.RequestContext.ResolvedPartitionKeyRange.Id);
                            }
                        }),
                };
                FaultInjector injector = new FaultInjector(new List<FaultInjectionRule> { throttleQueries });
                using CosmosClient client = TestCommon.CreateCosmosClient(injector.GetFaultInjectionClientOptions(options));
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
                Assert.AreEqual((long)throttles, throttleQueries.GetHitCount());
                Assert.AreEqual(1, queryAttempts.Count(id => id == healthyRangeId), "The healthy partition must not be retried.");
                Assert.AreEqual(throttles + 1, queryAttempts.Count(id => id == throttledRangeId));
            }
            finally
            {
                await database.DeleteAsync();
            }
        }

        [TestMethod]
        [DataRow(false, false, DisplayName = "Typed ReadMany throws 429 on the first page")]
        [DataRow(false, true, DisplayName = "Typed ReadMany throws 429 instead of returning partial results")]
        [DataRow(true, false, DisplayName = "Stream ReadMany returns 429 on the first page")]
        [DataRow(true, true, DisplayName = "Stream ReadMany returns 429 instead of returning partial results")]
        public async Task ReadManySurfaces429AfterQueryRetriesAreExhausted(bool useStream, bool throttleSecondPage)
        {
            const int maxRetries = 1;
            FaultInjectionRule throttleQueries = new FaultInjectionRuleBuilder(
                id: "throttle-read-many-queries",
                condition: new FaultInjectionConditionBuilder()
                    .WithOperationType(FaultInjectionOperationType.QueryItem)
                    .Build(),
                result: FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.TooManyRequests)
                    .Build())
                // Let the query succeed after three retry cycles so a regression cannot loop forever.
                .WithHitLimit(3 * (1 + maxRetries))
                .IsEnabled(false)
                .Build();

            FaultInjector injector = new FaultInjector(new List<FaultInjectionRule> { throttleQueries });
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                // Session consistency can turn injected 429s with LSN 0 into session errors.
                ConsistencyLevel = ConsistencyLevel.Eventual,
                MaxRetryAttemptsOnRateLimitedRequests = maxRetries,
            };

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

            using CosmosClient client = TestCommon.CreateCosmosClient(injector.GetFaultInjectionClientOptions(options));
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
