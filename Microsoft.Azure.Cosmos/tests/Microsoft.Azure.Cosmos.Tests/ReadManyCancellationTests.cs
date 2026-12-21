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
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using PartitionKey = Microsoft.Azure.Cosmos.PartitionKey;

    [TestClass]
    public class ReadManyCancellationTests
    {
        private static readonly (string, PartitionKey)[] Items =
        {
            ("first", new PartitionKey("group")),
            ("second", new PartitionKey("group")),
            ("third", new PartitionKey("single"))
        };

        [DataTestMethod]
        [DataRow(true, false)]
        [DataRow(true, true)]
        [DataRow(false, false)]
        [DataRow(false, true)]
        public async Task PartitionFailureCancelsSiblingAndPreservesError(bool failPointRead, bool typed)
        {
            using CancellationTokenSource caller = new CancellationTokenSource();
            TaskCompletionSource<bool> started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken siblingToken = default;

            async Task<ResponseMessage> ReadAsync(bool pointRead, CancellationToken token)
            {
                if (pointRead == failPointRead)
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new CosmosException("Failed partition", HttpStatusCode.BadRequest, 1007, "activity", 1)
                        .ToCosmosResponseMessage(request: null);
                }

                siblingToken = token;
                started.SetResult(true);
                return await new TaskCompletionSource<ResponseMessage>().Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                builder => builder.AddCustomHandlers(new TestHandler((_, token) => ReadAsync(true, token))));
            ContainerCore container = CreateContainer(client, token => ReadAsync(false, token));

            if (typed)
            {
                CosmosException error = await Assert.ThrowsExceptionAsync<CosmosException>(
                    () => container.ReadManyItemsAsync<object>(Items, NoOpTrace.Singleton, cancellationToken: caller.Token));
                Assert.AreEqual(HttpStatusCode.BadRequest, error.StatusCode);
                Assert.AreEqual(1007, error.SubStatusCode);
            }
            else
            {
                using ResponseMessage response = await container.ReadManyItemsStreamAsync(
                    Items, NoOpTrace.Singleton, cancellationToken: caller.Token);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual(1007, (int)response.Headers.SubStatusCode);
            }

            Assert.IsTrue(siblingToken.IsCancellationRequested);
            Assert.IsFalse(caller.IsCancellationRequested);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task FailedQueryPageIsNotReadAgain(bool callbackThrows)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            int reads = 0;
            ContainerCore container = CreateContainer(client, token =>
            {
                Assert.AreEqual(1, ++reads, "A failed page must not be retried beyond the query retry policy.");
                if (callbackThrows)
                {
                    // A cancellation callback from a custom handler must not replace the original failure.
                    token.Register(() => throw new InvalidOperationException("Callback failed"));
                }

                return Task.FromResult(new ResponseMessage(HttpStatusCode.TooManyRequests));
            }, hasMoreResults: true);

            using ResponseMessage response = await container.ReadManyItemsStreamAsync(
                new[] { Items[0], Items[1] }, NoOpTrace.Singleton);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        [TestMethod]
        public async Task ThrownExceptionStopsPointReadAndReleasesEarlierQueryPages()
        {
            TaskCompletionSource<bool> started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken pointReadToken = default;
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                builder => builder.AddCustomHandlers(new TestHandler((_, token) =>
                {
                    pointReadToken = token;
                    started.SetResult(true);
                    return new TaskCompletionSource<ResponseMessage>().Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                })));

            using MemoryStream content = new MemoryStream();
            InvalidOperationException failure = new InvalidOperationException("Query failed");
            int reads = 0;
            ContainerCore container = CreateContainer(client, async _ =>
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (++reads == 1)
                {
                    return new ResponseMessage(HttpStatusCode.OK) { Content = content };
                }

                throw failure;
            }, hasMoreResults: true);

            InvalidOperationException error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => container.ReadManyItemsStreamAsync(Items, NoOpTrace.Singleton));
            Assert.AreSame(failure, error);
            Assert.IsTrue(pointReadToken.IsCancellationRequested);
            Assert.IsFalse(content.CanRead);
        }

        [TestMethod]
        public async Task FailedPointReadDisposesCompletedQueryResponse()
        {
            using MemoryStream content = new MemoryStream();
            TaskCompletionSource<bool> queryFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(
                builder => builder.AddCustomHandlers(new TestHandler(async (_, token) =>
                {
                    await queryFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    return new ResponseMessage(HttpStatusCode.BadRequest);
                })));
            ContainerCore container = CreateContainer(client, _ =>
            {
                queryFinished.SetResult(true);
                return Task.FromResult(new ResponseMessage(HttpStatusCode.OK) { Content = content });
            });

            // Put the failure first in the result order, so aggregation stops before consuming the query page.
            using ResponseMessage response = await container.ReadManyItemsStreamAsync(
                new[] { Items[2], Items[0], Items[1] }, NoOpTrace.Singleton);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.IsFalse(content.CanRead);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CallerCancellationDoesNotReturnPartialResults(bool pageCompletes)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            using CancellationTokenSource caller = new CancellationTokenSource();
            int reads = 0;
            ContainerCore container = CreateContainer(client, token =>
            {
                Assert.AreEqual(1, ++reads, "Cancellation must prevent the next page request.");
                caller.Cancel();
                if (!pageCompletes)
                {
                    token.ThrowIfCancellationRequested();
                }

                return Task.FromResult(new ResponseMessage(HttpStatusCode.OK));
            }, hasMoreResults: true);

            OperationCanceledException error = await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => container.ReadManyItemsStreamAsync(
                    new[] { Items[0], Items[1] }, NoOpTrace.Singleton, cancellationToken: caller.Token));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }

        private static ContainerCore CreateContainer(
            CosmosClient client,
            Func<CancellationToken, Task<ResponseMessage>> readPage,
            bool hasMoreResults = false)
        {
            ContainerInternal original = (ContainerInternal)client.GetContainer("db", "container");
            Mock<ContainerCore> container = new Mock<ContainerCore>(
                original.ClientContext, (DatabaseInternal)original.Database, original.Id, null)
            { CallBase = true };

            // Keep the two groups on different physical partitions so both read paths run.
            PartitionKeyDefinition definition = new PartitionKeyDefinition { Paths = new Collection<string> { "/pk" } };
            string first = Items[0].Item2.InternalKey.GetEffectivePartitionKeyString(definition);
            string second = Items[2].Item2.InternalKey.GetEffectivePartitionKeyString(definition);
            string split = string.CompareOrdinal(first, second) > 0 ? first : second;
            CollectionRoutingMap map = CollectionRoutingMap.TryCreateCompleteRoutingMap(
                new[]
                {
                    Tuple.Create(new PartitionKeyRange { Id = "0", MinInclusive = "", MaxExclusive = split }, (ServiceIdentity)null),
                    Tuple.Create(new PartitionKeyRange { Id = "1", MinInclusive = split, MaxExclusive = "FF" }, (ServiceIdentity)null)
                },
                string.Empty, false);
            container.Setup(c => c.GetRoutingMapAsync(It.IsAny<CancellationToken>())).ReturnsAsync(map);
            container.Setup(c => c.GetPartitionKeyDefinitionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(definition);
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerProperties { PartitionKey = definition });
            container.Setup(c => c.GetCachedRIDAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).ReturnsAsync("rid");

            Mock<FeedIteratorInternal> iterator = new Mock<FeedIteratorInternal>();
            iterator.SetupSequence(i => i.HasMoreResults).Returns(true).Returns(hasMoreResults);
            iterator.Setup(i => i.ReadNextAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Returns((ITrace _, CancellationToken token) => readPage(token));
            container.Setup(c => c.GetItemQueryStreamIterator(
                It.IsAny<Cosmos.FeedRange>(), It.IsAny<QueryDefinition>(), null, It.IsAny<QueryRequestOptions>()))
                .Returns(iterator.Object);
            return container.Object;
        }
    }
}