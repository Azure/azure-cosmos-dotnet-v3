//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.IO;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class BatchAsyncContainerExecutorTests
    {
        [TestMethod]
        [DoNotParallelize]
        [Timeout(60000)]
        public async Task MaxOperationsEnvVarControlsBulkBatchSize()
        {
            const string variable = "AZURE_COSMOS_MAX_OPERATIONS_IN_BATCH_REQUEST";
            string original = Environment.GetEnvironmentVariable(variable);
            Environment.SetEnvironmentVariable(variable, "5");
            ConfigurationManager.ResetMaxOperationsInDirectModeBatchRequestCacheForTesting();
            try
            {
                List<int> counts = new List<int>();
                Mock<CosmosClientContext> context = this.MockClientContext();
                context.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions { AllowBulkExecution = true });
                context.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);
                context.Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(), It.IsAny<ResourceType>(), It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(), It.IsAny<ContainerInternal>(), It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(), It.IsAny<Action<RequestMessage>>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                    .Returns(async (string link, ResourceType resource, OperationType operation, RequestOptions options,
                        ContainerInternal container, Cosmos.FeedRange range, Stream payload,
                        Action<RequestMessage> enricher, ITrace trace, CancellationToken token) =>
                    {
                        List<ItemBatchOperation> operations = await new BatchRequestPayloadReader().ReadPayloadAsync(payload);
                        lock (counts)
                        {
                            counts.Add(operations.Count);
                        }

                        List<TransactionalBatchOperationResult> results = new List<TransactionalBatchOperationResult>();
                        foreach (ItemBatchOperation item in operations)
                        {
                            results.Add(new TransactionalBatchOperationResult(HttpStatusCode.Created));
                        }

                        return new ResponseMessage(HttpStatusCode.OK)
                        {
                            Content = await new BatchResponsePayloadWriter(results).GeneratePayloadAsync()
                        };
                    });
                using BatchAsyncContainerExecutorCache cache = new BatchAsyncContainerExecutorCache();
                BatchAsyncContainerExecutor executor = cache.GetExecutorForContainer(this.CreateMockContainer().Object, context.Object);
                List<Task<TransactionalBatchOperationResult>> tasks = new List<Task<TransactionalBatchOperationResult>>();
                for (int i = 0; i < 6; i++)
                {
                    tasks.Add(executor.AddAsync(CreateItem("same-partition"), NoOpTrace.Singleton));
                }

                TransactionalBatchOperationResult[] responses = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
                CollectionAssert.AreEqual(new[] { 5, 1 }, counts);
                foreach (TransactionalBatchOperationResult response in responses)
                {
                    Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, original);
                ConfigurationManager.ResetMaxOperationsInDirectModeBatchRequestCacheForTesting();
            }
        }

        [DataTestMethod]
        [DataRow("ConsistencyLevel")]
        [DataRow("ReadConsistencyStrategy")]
        [DataRow("PreTriggers")]
        [DataRow("PostTriggers")]
        public async Task ValidateEachUnsupportedOptionThrows(string option)
        {
            ItemRequestOptions options = new ItemRequestOptions();
            switch (option)
            {
                case "ConsistencyLevel":
                    options.ConsistencyLevel = Cosmos.ConsistencyLevel.Session;
                    break;
                case "ReadConsistencyStrategy":
                    options.ReadConsistencyStrategy = Cosmos.ReadConsistencyStrategy.LatestCommitted;
                    break;
                case "PreTriggers":
                    options.PreTriggers = new[] { "pre" };
                    break;
                case "PostTriggers":
                    options.PostTriggers = new[] { "post" };
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(option));
            }

            Mock<CosmosClientContext> context = this.MockClientContext();
            context.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            context.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);
            using BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(
                this.CreateMockContainer().Object, context.Object, 100, 220201);
            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                executor.ValidateOperationAsync(CreateItem("id"), options));
            Assert.AreEqual(ClientResources.UnsupportedBulkRequestOptions, exception.Message);
        }

        [TestMethod]
        public async Task RetryOnSplit()
        {
            ItemBatchOperation itemBatchOperation = CreateItem("test");

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .SetupSequence(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(GenerateSplitResponseAsync(itemBatchOperation))
                .Returns(GenerateOkResponseAsync(itemBatchOperation));

            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            string link = "/dbs/db/colls/colls";
            Mock<ContainerInternal> mockContainer = new Mock<ContainerInternal>();
            mockContainer.Setup(x => x.LinkUri).Returns(link);
            mockContainer.Setup(x => x.GetCachedContainerPropertiesAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(new ContainerProperties() { PartitionKey = new PartitionKeyDefinition() { Paths = new Collection<string>() { "/id" } } }));
            Mock<CosmosClientContext> context = this.MockClientContext();
            mockContainer.Setup(c => c.ClientContext).Returns(context.Object);
            context.Setup(c => c.DocumentClient).Returns(new ClientWithSplitDetection());


            CollectionRoutingMap routingMap = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                new[]
                    {
                        Tuple.Create(new PartitionKeyRange{ Id = "0", MinInclusive = "", MaxExclusive = "FF"}, (ServiceIdentity)null)
                    },
                string.Empty, false);
            mockContainer.Setup(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>())).Returns(Task.FromResult(routingMap));
            BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(mockContainer.Object, mockedContext.Object, 20, BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);
            TransactionalBatchOperationResult result = await executor.AddAsync(itemBatchOperation, NoOpTrace.Singleton);

            Mock.Get(mockContainer.Object)
                .Verify(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
            Mock.Get(mockedContext.Object)
                .Verify(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()), Times.Exactly(2));
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.IsNotNull(result.ToResponseMessage().Trace);
        }

        [TestMethod]
        public async Task RetryOnNameStale()
        {
            ItemBatchOperation itemBatchOperation = CreateItem("test");

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .SetupSequence(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(GenerateCacheStaleResponseAsync(itemBatchOperation))
                .Returns(GenerateOkResponseAsync(itemBatchOperation));

            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            string link = "/dbs/db/colls/colls";
            Mock<ContainerInternal> mockContainer = new Mock<ContainerInternal>();
            mockContainer.Setup(x => x.LinkUri).Returns(link);
            mockContainer.Setup(x => x.GetCachedContainerPropertiesAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(new ContainerProperties() { PartitionKey = new PartitionKeyDefinition() { Paths = new Collection<string>() { "/id" } } }));

            CollectionRoutingMap routingMap = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                new[]
                {
                    Tuple.Create(new PartitionKeyRange{ Id = "0", MinInclusive = "", MaxExclusive = "FF"}, (ServiceIdentity)null)
                },
                string.Empty, false);
            mockContainer.Setup(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>())).Returns(Task.FromResult(routingMap));
            BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(mockContainer.Object, mockedContext.Object, 20, BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);
            TransactionalBatchOperationResult result = await executor.AddAsync(itemBatchOperation, NoOpTrace.Singleton);

            Mock.Get(mockContainer.Object)
                .Verify(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
            Mock.Get(mockedContext.Object)
                .Verify(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()), Times.Exactly(2));
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.IsNotNull(result.ToResponseMessage().Trace);
        }

        [TestMethod]
        public async Task RetryOn429()
        {
            ItemBatchOperation itemBatchOperation = CreateItem("test");
            TimeSpan retryDelay = TimeSpan.FromMilliseconds(300);
            DateTime firstRequestTime = default;
            DateTime secondRequestTime = default;
            int requestCount = 0;

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    if (Interlocked.Increment(ref requestCount) == 1)
                    {
                        firstRequestTime = DateTime.UtcNow;
                        return Generate429ResponseAsync(itemBatchOperation, retryDelay);
                    }

                    secondRequestTime = DateTime.UtcNow;
                    return GenerateOkResponseAsync(itemBatchOperation);
                });

            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            string link = $"/dbs/db/colls/colls";
            Mock<ContainerInternal> mockContainer = new Mock<ContainerInternal>();
            mockContainer.Setup(x => x.LinkUri).Returns(link);
            mockContainer.Setup(x => x.GetCachedContainerPropertiesAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(new ContainerProperties() { PartitionKey = new PartitionKeyDefinition() { Paths = new Collection<string>() { "/id" } } }));

            CollectionRoutingMap routingMap = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                new[]
                    {
                        Tuple.Create(new PartitionKeyRange{ Id = "0", MinInclusive = "", MaxExclusive = "FF"}, (ServiceIdentity)null)
                    },
                string.Empty, false);
            mockContainer.Setup(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>())).Returns(Task.FromResult(routingMap));
            BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(mockContainer.Object, mockedContext.Object, 20, BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);
            TransactionalBatchOperationResult result = await executor.AddAsync(itemBatchOperation, NoOpTrace.Singleton);

            Mock.Get(mockContainer.Object)
                .Verify(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
            Mock.Get(mockedContext.Object)
                .Verify(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()), Times.Exactly(2));
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.IsNotNull(result.ToResponseMessage().Trace);
            Assert.IsTrue(
                secondRequestTime - firstRequestTime >= retryDelay,
                $"Retry occurred after {secondRequestTime - firstRequestTime}, before the expected delay of {retryDelay}.");
        }

        [TestMethod]
        public async Task RetryOn429StopsAfterConfiguredRetryAttempts()
        {
            const int maxRetryAttempts = 2;
            ItemBatchOperation itemBatchOperation = CreateItem("test");
            TimeSpan retryDelay = TimeSpan.FromMilliseconds(50);
            int requestCount = 0;

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions
            {
                MaxRetryAttemptsOnRateLimitedRequests = maxRetryAttempts,
                MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(1)
            });
            mockedContext
                .Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref requestCount);
                    return Generate429ResponseAsync(itemBatchOperation, retryDelay);
                });
            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            using BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(
                this.CreateMockContainer().Object,
                mockedContext.Object,
                20,
                BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);

            TransactionalBatchOperationResult result = await executor.AddAsync(
                itemBatchOperation,
                NoOpTrace.Singleton);

            Assert.AreEqual(HttpStatusCode.TooManyRequests, result.StatusCode);
            Assert.AreEqual(maxRetryAttempts + 1, requestCount);
            Assert.AreEqual(retryDelay, result.RetryAfter);
        }

        [TestMethod]
        public async Task CancellationPreventsDelayedRetry()
        {
            ItemBatchOperation itemBatchOperation = CreateItem("test");
            TimeSpan retryDelay = TimeSpan.FromMilliseconds(500);
            TaskCompletionSource<bool> firstRequestCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int requestCount = 0;

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    Interlocked.Increment(ref requestCount);
                    ResponseMessage response = await Generate429ResponseAsync(itemBatchOperation, retryDelay);
                    firstRequestCompleted.TrySetResult(true);
                    return response;
                });

            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            Mock<ContainerInternal> mockContainer = this.CreateMockContainer();
            BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(
                mockContainer.Object,
                mockedContext.Object,
                20,
                BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);

            Task<TransactionalBatchOperationResult> operationTask = executor.AddAsync(itemBatchOperation, NoOpTrace.Singleton);
            await firstRequestCompleted.Task;
            executor.Dispose();

            await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await operationTask);
            await Task.Delay(retryDelay + TimeSpan.FromMilliseconds(100));
            Assert.AreEqual(1, requestCount);
        }

        [TestMethod]
        public async Task CallerCancellationDuringDelayedRetryDoesNotCancelSibling()
        {
            ItemBatchOperation canceledOperation = CreateItem("cancel");
            ItemBatchOperation siblingOperation = CreateItem("sibling");
            TimeSpan retryDelay = TimeSpan.FromMilliseconds(500);
            TaskCompletionSource<bool> firstRequestCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int requestCount = 0;

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    Interlocked.Increment(ref requestCount);
                    ResponseMessage response = await GenerateMixedResponseAsync(canceledOperation, siblingOperation, retryDelay);
                    firstRequestCompleted.TrySetResult(true);
                    return response;
                });
            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            using CancellationTokenSource callerCancellationTokenSource = new CancellationTokenSource();
            using BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(
                this.CreateMockContainer().Object,
                mockedContext.Object,
                2,
                BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);

            Task<TransactionalBatchOperationResult> canceledOperationTask = executor.AddAsync(
                canceledOperation,
                NoOpTrace.Singleton,
                cancellationToken: callerCancellationTokenSource.Token);
            Task<TransactionalBatchOperationResult> siblingOperationTask = executor.AddAsync(
                siblingOperation,
                NoOpTrace.Singleton);

            await firstRequestCompleted.Task;
            callerCancellationTokenSource.Cancel();

            TaskCanceledException cancellationException = await Assert.ThrowsExceptionAsync<TaskCanceledException>(
                async () => await canceledOperationTask);
            Assert.AreEqual(callerCancellationTokenSource.Token, cancellationException.CancellationToken);
            TransactionalBatchOperationResult siblingResult = await siblingOperationTask;
            Assert.AreEqual(HttpStatusCode.OK, siblingResult.StatusCode);

            await Task.Delay(retryDelay + TimeSpan.FromMilliseconds(100));
            Assert.AreEqual(1, requestCount);
        }

        [TestMethod]
        public async Task DisposeBetweenRoutingAndReAddCompletesOperation()
        {
            ItemBatchOperation itemBatchOperation = CreateItem("test");
            TimeSpan retryDelay = TimeSpan.FromMilliseconds(100);
            TaskCompletionSource<bool> retryReAddStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ManualResetEventSlim continueRetryReAdd = new ManualResetEventSlim(false);
            int requestCount = 0;

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref requestCount);
                    return Generate429ResponseAsync(itemBatchOperation, retryDelay);
                });
            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            BlockingReAddBatchAsyncContainerExecutor executor = new BlockingReAddBatchAsyncContainerExecutor(
                this.CreateMockContainer().Object,
                mockedContext.Object,
                retryReAddStarted,
                continueRetryReAdd);

            Task<TransactionalBatchOperationResult> operationTask = executor.AddAsync(itemBatchOperation, NoOpTrace.Singleton);
            await retryReAddStarted.Task;

            executor.Dispose();
            continueRetryReAdd.Set();

            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(async () => await operationTask);
            Assert.AreEqual(1, requestCount);
            Assert.AreNotEqual(TaskStatus.WaitingForActivation, operationTask.Status);
            continueRetryReAdd.Dispose();
        }

        [TestMethod]
        public async Task DoesNotRecalculatePartitionKeyRangeOnNoSplits()
        {
            ItemBatchOperation itemBatchOperation = CreateItem("test");

            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext
                .Setup(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()))
                .Returns(GenerateOkResponseAsync(itemBatchOperation));

            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            string link = "/dbs/db/colls/colls";
            Mock<ContainerInternal> mockContainer = new Mock<ContainerInternal>();
            mockContainer.Setup(x => x.LinkUri).Returns(link);
            mockContainer.Setup(x => x.GetCachedContainerPropertiesAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(new ContainerProperties() { PartitionKey = new PartitionKeyDefinition() { Paths = new Collection<string>() { "/id" } } }));

            CollectionRoutingMap routingMap = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                new[]
                    {
                        Tuple.Create(new PartitionKeyRange{ Id = "0", MinInclusive = "", MaxExclusive = "FF"}, (ServiceIdentity)null)
                    },
                string.Empty, false);
            mockContainer.Setup(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>())).Returns(Task.FromResult(routingMap));
            BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(mockContainer.Object, mockedContext.Object, 20, BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);
            TransactionalBatchOperationResult result = await executor.AddAsync(itemBatchOperation, NoOpTrace.Singleton);

            Mock.Get(mockContainer.Object)
                .Verify(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>()), Times.Once);
            Mock.Get(mockedContext.Object)
                .Verify(c => c.ProcessResourceOperationStreamAsync(
                    It.IsAny<string>(),
                    It.IsAny<ResourceType>(),
                    It.IsAny<OperationType>(),
                    It.IsAny<RequestOptions>(),
                    It.IsAny<ContainerInternal>(),
                    It.IsAny<Cosmos.FeedRange>(),
                    It.IsAny<Stream>(),
                    It.IsAny<Action<RequestMessage>>(),
                    It.IsAny<ITrace>(),
                    It.IsAny<CancellationToken>()), Times.Once);
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        }

        [TestMethod]
        public async Task ValidateThroughputBucketRequestOptionThrows()
        {
            // A request-level ThroughputBucket cannot be honored for a bulk (point-item) operation,
            // because such operations are merged into shared batches that carry a single set of headers.
            // ValidateOperationAsync must reject it early (consistent with SessionToken / Triggers / etc.)
            // rather than let it be silently dropped downstream.
            Mock<CosmosClientContext> mockedContext = this.MockClientContext();
            mockedContext.Setup(c => c.ClientOptions).Returns(new CosmosClientOptions());
            mockedContext.Setup(c => c.SerializerCore).Returns(MockCosmosUtil.Serializer);

            Mock<ContainerInternal> mockContainer = new Mock<ContainerInternal>();
            mockContainer.Setup(x => x.LinkUri).Returns("/dbs/db/colls/colls");

            BatchAsyncContainerExecutor executor = new BatchAsyncContainerExecutor(
                mockContainer.Object,
                mockedContext.Object,
                20,
                BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => executor.ValidateOperationAsync(
                CreateItem("test"),
                new ItemRequestOptions() { ThroughputBucket = 1 }));

            // A null request-level bucket must NOT throw (client-level bucket still applies to the batch request).
            await executor.ValidateOperationAsync(
                CreateItem("test"),
                new ItemRequestOptions());
        }

        private static async Task<ResponseMessage> GenerateResponseAsync(
            ItemBatchOperation itemBatchOperation,
            HttpStatusCode httpStatusCode,
            SubStatusCodes subStatusCode,
            TimeSpan? retryAfter = null)
        {
            List<TransactionalBatchOperationResult> results = new List<TransactionalBatchOperationResult>();
            ItemBatchOperation[] arrayOperations = new ItemBatchOperation[1];
            results.Add(
                new TransactionalBatchOperationResult(httpStatusCode)
                {
                    ETag = itemBatchOperation.Id,
                    SubStatusCode = subStatusCode,
                    RetryAfter = retryAfter ?? TimeSpan.Zero
                });

            arrayOperations[0] = itemBatchOperation;

            MemoryStream responseContent = await new BatchResponsePayloadWriter(results).GeneratePayloadAsync();

            _ = await SinglePartitionKeyServerBatchRequest.CreateAsync(
                partitionKey: null,
                operations: new ArraySegment<ItemBatchOperation>(arrayOperations),
                serializerCore: MockCosmosUtil.Serializer,
                trace: NoOpTrace.Singleton,
                cancellationToken: CancellationToken.None);

            ResponseMessage responseMessage = new ResponseMessage(httpStatusCode)
            {
                Content = responseContent,
            };

            using (responseMessage.Trace = Trace.GetRootTrace("Test Trace"))
            {
                responseMessage.Trace.AddDatum(
                    "Point Operation Statistics",
                    new PointOperationStatisticsTraceDatum(
                    activityId: Guid.NewGuid().ToString(),
                    statusCode: httpStatusCode,
                    subStatusCode: subStatusCode,
                    responseTimeUtc: DateTime.UtcNow,
                    requestCharge: 0,
                    errorMessage: string.Empty,
                    method: HttpMethod.Get,
                    requestUri: "http://localhost",
                    requestSessionToken: null,
                    responseSessionToken: null,
                    beLatencyInMs: "0.42"));
            }

            responseMessage.Headers.SubStatusCode = subStatusCode;
            return responseMessage;
        }

        private static Task<ResponseMessage> GenerateSplitResponseAsync(ItemBatchOperation itemBatchOperation)
        {
            return GenerateResponseAsync(itemBatchOperation, HttpStatusCode.Gone, SubStatusCodes.PartitionKeyRangeGone);
        }

        private static Task<ResponseMessage> GenerateCacheStaleResponseAsync(ItemBatchOperation itemBatchOperation)
        {
            return GenerateResponseAsync(itemBatchOperation, HttpStatusCode.Gone, SubStatusCodes.NameCacheIsStale);
        }

        private static Task<ResponseMessage> Generate429ResponseAsync(
            ItemBatchOperation itemBatchOperation,
            TimeSpan? retryAfter = null)
        {
            return GenerateResponseAsync(itemBatchOperation, (HttpStatusCode)429, SubStatusCodes.Unknown, retryAfter);
        }

        private static Task<ResponseMessage> GenerateOkResponseAsync(ItemBatchOperation itemBatchOperation)
        {
            return GenerateResponseAsync(itemBatchOperation, HttpStatusCode.OK, SubStatusCodes.Unknown);
        }

        private static async Task<ResponseMessage> GenerateMixedResponseAsync(
            ItemBatchOperation throttledOperation,
            ItemBatchOperation successfulOperation,
            TimeSpan retryAfter)
        {
            List<TransactionalBatchOperationResult> results = new List<TransactionalBatchOperationResult>
            {
                new TransactionalBatchOperationResult(HttpStatusCode.TooManyRequests)
                {
                    ETag = throttledOperation.Id,
                    RetryAfter = retryAfter
                },
                new TransactionalBatchOperationResult(HttpStatusCode.OK)
                {
                    ETag = successfulOperation.Id
                }
            };

            MemoryStream responseContent = await new BatchResponsePayloadWriter(results).GeneratePayloadAsync();
            return new ResponseMessage((HttpStatusCode)207)
            {
                Content = responseContent
            };
        }

        private static ItemBatchOperation CreateItem(string id)
        {
            MyDocument myDocument = new MyDocument() { id = id, Status = id };
            return new ItemBatchOperation(
                operationType: OperationType.Create,
                operationIndex: 0,
                partitionKey: new Cosmos.PartitionKey(id),
                id: id,
                resourceStream: MockCosmosUtil.Serializer.ToStream(myDocument));
        }

        private Mock<CosmosClientContext> MockClientContext()
        {
            Mock<CosmosClientContext> mockContext = new Mock<CosmosClientContext>();
            mockContext.Setup(x => x.OperationHelperAsync<object>(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<OperationType>(),
                It.IsAny<RequestOptions>(),
                It.IsAny<Func<ITrace, Task<object>>>(),
                It.IsAny<(string OperationName, Func<object, OpenTelemetryAttributes> GetAttributes)?>(),
                It.IsAny<ResourceType?>(),
                It.IsAny<TraceComponent>(),
                It.IsAny<TraceLevel>()))
               .Returns<string, string, string, OperationType, RequestOptions, Func<ITrace, Task<object>>, (string OperationName, Func<object, OpenTelemetryAttributes> GetAttributes)?, ResourceType?, TraceComponent, TraceLevel>(
                (operationName, containerName, databaseName, operationType, requestOptions, func, oTelFunc, resourceType, comp, level) => func(NoOpTrace.Singleton));

            mockContext.Setup(x => x.Client).Returns(MockCosmosUtil.CreateMockCosmosClient());

            return mockContext;
        }

        private Mock<ContainerInternal> CreateMockContainer()
        {
            Mock<ContainerInternal> mockContainer = new Mock<ContainerInternal>();
            mockContainer.Setup(x => x.LinkUri).Returns("/dbs/db/colls/colls");
            mockContainer.Setup(x => x.GetCachedContainerPropertiesAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(new ContainerProperties() { PartitionKey = new PartitionKeyDefinition() { Paths = new Collection<string>() { "/id" } } }));

            CollectionRoutingMap routingMap = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                new[]
                {
                    Tuple.Create(new PartitionKeyRange { Id = "0", MinInclusive = "", MaxExclusive = "FF" }, (ServiceIdentity)null)
                },
                string.Empty,
                false);
            mockContainer.Setup(x => x.GetRoutingMapAsync(It.IsAny<CancellationToken>())).Returns(Task.FromResult(routingMap));
            return mockContainer;
        }

        private class MyDocument
        {
            public string id { get; set; }

            public string Status { get; set; }

            public bool Updated { get; set; }
        }

        private class ClientWithSplitDetection : MockDocumentClient
        {
            private readonly Mock<PartitionKeyRangeCache> partitionKeyRangeCache;

            public ClientWithSplitDetection()
            {
                this.partitionKeyRangeCache = new Mock<PartitionKeyRangeCache>(MockBehavior.Strict, null, null, null, null, false, false, null);
                this.partitionKeyRangeCache.Setup(
                        m => m.TryGetOverlappingRangesAsync(
                            It.IsAny<string>(),
                            It.IsAny<Documents.Routing.Range<string>>(),
                            It.IsAny<ITrace>(),
                            It.Is<bool>(b => b == true) // Mocking only the refresh, if it doesn't get called, the test fails
                        )
                ).Returns((string collectionRid, Documents.Routing.Range<string> range, ITrace trace, bool forceRefresh) => Task.FromResult<IReadOnlyList<PartitionKeyRange>>(this.ResolveOverlapingPartitionKeyRanges(collectionRid, range, forceRefresh)));
            }

            internal override Task<PartitionKeyRangeCache> GetPartitionKeyRangeCacheAsync(ITrace trace)
            {
                return Task.FromResult(this.partitionKeyRangeCache.Object);
            }

        }

        private sealed class BlockingReAddBatchAsyncContainerExecutor : BatchAsyncContainerExecutor
        {
            private readonly TaskCompletionSource<bool> retryReAddStarted;
            private readonly ManualResetEventSlim continueRetryReAdd;
            private int streamerRequestCount;

            public BlockingReAddBatchAsyncContainerExecutor(
                ContainerInternal container,
                CosmosClientContext context,
                TaskCompletionSource<bool> retryReAddStarted,
                ManualResetEventSlim continueRetryReAdd)
                : base(
                    container,
                    context,
                    20,
                    BatchAsyncContainerExecutorCache.DefaultMaxBulkRequestBodySizeInBytes)
            {
                this.retryReAddStarted = retryReAddStarted;
                this.continueRetryReAdd = continueRetryReAdd;
            }

            internal override BatchAsyncStreamer GetOrAddStreamerForPartitionKeyRange(
                string partitionKeyRangeId,
                ItemRequestOptions options = null)
            {
                if (Interlocked.Increment(ref this.streamerRequestCount) == 2)
                {
                    this.retryReAddStarted.TrySetResult(true);
                    this.continueRetryReAdd.Wait();
                }

                return base.GetOrAddStreamerForPartitionKeyRange(partitionKeyRangeId, options);
            }
        }
    }
}
