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
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CosmosReadManyFaultInjectionTests
    {
        [TestMethod]
        [DataRow(false, DisplayName = "Typed ReadMany cancels the sibling query and throws the terminal 429")]
        [DataRow(true, DisplayName = "Stream ReadMany cancels the sibling query and returns the terminal 429")]
        public async Task ReadManyCancelsConcurrentQueryOnTerminal429(bool useStream)
        {
            FaultInjectionRule throttle = new FaultInjectionRuleBuilder(
                id: "throttle-concurrent-query",
                condition: new FaultInjectionConditionBuilder().WithOperationType(FaultInjectionOperationType.QueryItem).Build(),
                result: FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.TooManyRequests).Build())
                .WithHitLimit(2)
                .Build();
            FaultInjector injector = new FaultInjector(new List<FaultInjectionRule> { throttle });
            BlockFirstQueryHandler handler = new BlockFirstQueryHandler();
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = ConsistencyLevel.Eventual,
                MaxRetryAttemptsOnRateLimitedRequests = 1,
            };
            options.CustomHandlers.Add(handler);
            using CosmosClient client = TestCommon.CreateCosmosClient(injector.GetFaultInjectionClientOptions(options));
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
        [DataRow(false, DisplayName = "Typed ReadMany retries only the throttled partition and returns all items")]
        [DataRow(true, DisplayName = "Stream ReadMany retries only the throttled partition and returns all items")]
        public Task ReadManyRetriesOnlyThrottledPartitionAndReturnsAllItems(bool useStream)
        {
            return VerifyReadManyRetriesAsync(useStream, maxRetries: 3, throttlesPerPartition: new[] { 2, 0 });
        }

        [TestMethod]
        public Task ReadManyAppliesRetryBudgetIndependentlyPerPhysicalPartition()
        {
            // Three retries would exceed a shared budget of two, but each partition needs only one.
            return VerifyReadManyRetriesAsync(useStream: false, maxRetries: 2, throttlesPerPartition: new[] { 1, 1, 1 });
        }

        private static async Task VerifyReadManyRetriesAsync(bool useStream, int maxRetries, int[] throttlesPerPartition)
        {
            using CosmosClient setupClient = TestCommon.CreateCosmosClient();
            Database database = await setupClient.CreateDatabaseAsync(Guid.NewGuid().ToString());
            try
            {
                int partitionCount = throttlesPerPartition.Length;
                ContainerResponse created = await database.CreateContainerAsync("items", "/pk", throughput: 10000 * partitionCount);
                Dictionary<string, string> keysByRange = await CosmosReadManyItemsTests.PickOnePkPerPhysicalPartitionAsync(
                    created.Container, created.Resource, i => $"pk-{i}", candidatePkCount: 100);
                Assert.IsTrue(keysByRange.Count >= partitionCount, $"The test requires {partitionCount} physical partitions.");
                string[] rangeIds = keysByRange.Keys.Take(partitionCount).ToArray();

                // Two items per physical partition keep both requests on the query path.
                List<(string id, PartitionKey partitionKey)> items = new List<(string, PartitionKey)>();
                List<FaultInjectionRule> rules = new List<FaultInjectionRule>();
                for (int rangeIndex = 0; rangeIndex < partitionCount; rangeIndex++)
                {
                    string rangeId = rangeIds[rangeIndex];
                    string pk = keysByRange[rangeId];
                    for (int i = 0; i < 2; i++)
                    {
                        string id = $"{pk}-{i}";
                        await created.Container.CreateItemAsync(new { id, pk });
                        items.Add((id, new PartitionKey(pk)));
                    }

                    if (throttlesPerPartition[rangeIndex] > 0)
                    {
                        rules.Add(new FaultInjectionRuleBuilder(
                            id: $"throttle-read-many-partition-{rangeId}",
                            condition: new FaultInjectionConditionBuilder()
                                .WithOperationType(FaultInjectionOperationType.QueryItem)
                                .WithConnectionType(FaultInjectionConnectionType.Direct)
                                .WithEndpoint(new FaultInjectionEndpointBuilder(
                                    database.Id, created.Container.Id, new FeedRangePartitionKeyRange(rangeId)).Build())
                                .Build(),
                            result: FaultInjectionResultBuilder.GetResultBuilder(FaultInjectionServerErrorType.TooManyRequests)
                                .Build())
                            .WithHitLimit(throttlesPerPartition[rangeIndex])
                            .Build());
                    }
                }

                // Count physical attempts below the retry policy, including the injected failures.
                ConcurrentBag<string> queryAttempts = new ConcurrentBag<string>();
                CosmosClientOptions options = new CosmosClientOptions
                {
                    ConnectionMode = ConnectionMode.Direct,
                    ConsistencyLevel = ConsistencyLevel.Eventual,
                    MaxRetryAttemptsOnRateLimitedRequests = maxRetries,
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
                FaultInjector injector = new FaultInjector(rules);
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
                foreach (FaultInjectionRule rule in rules)
                {
                    Assert.AreEqual((long)rule.GetHitLimit(), rule.GetHitCount(), rule.GetId());
                }

                for (int i = 0; i < partitionCount; i++)
                {
                    Assert.AreEqual(1 + throttlesPerPartition[i], queryAttempts.Count(id => id == rangeIds[i]),
                        $"Unexpected number of query attempts for physical partition {rangeIds[i]}.");
                }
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
