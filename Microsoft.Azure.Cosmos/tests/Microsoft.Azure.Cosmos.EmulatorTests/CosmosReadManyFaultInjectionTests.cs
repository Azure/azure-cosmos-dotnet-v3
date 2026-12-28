//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.FaultInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class CosmosReadManyFaultInjectionTests
    {
        [TestMethod]
        public async Task ReadManyItemsAsyncSurfaces429AfterQueryRetriesAreExhausted()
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

                throttleQueries.Enable();
                CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(
                    () => container.ReadManyItemsAsync<object>(items));

                Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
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
