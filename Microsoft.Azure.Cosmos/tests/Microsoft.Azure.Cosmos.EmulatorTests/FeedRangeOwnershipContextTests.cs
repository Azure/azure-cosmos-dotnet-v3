//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if PREVIEW
namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class FeedRangeOwnershipContextTests
    {
        private CosmosClient client;
        private Database database;

        [TestInitialize]
        public async Task Initialize()
        {
            this.client = TestCommon.CreateCosmosClient();
            this.database = await this.client.CreateDatabaseAsync(Guid.NewGuid().ToString());
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            try
            {
                if (this.database != null)
                {
                    await this.database.DeleteAsync();
                }
            }
            finally
            {
                this.client?.Dispose();
            }
        }

        [TestMethod]
        [DataRow(PartitionKeyDefinitionVersion.V1)]
        [DataRow(PartitionKeyDefinitionVersion.V2)]
        public async Task ResolvesKeysInCallerRanges(PartitionKeyDefinitionVersion version)
        {
            Container container = await this.database.CreateContainerAsync(
                new ContainerProperties(Guid.NewGuid().ToString(), "/pk")
                {
                    PartitionKeyDefinitionVersion = version,
                },
                throughput: 20000);
            IReadOnlyList<FeedRange> ranges = (await container.GetFeedRangesAsync()).Reverse().ToArray();
            Assert.IsTrue(ranges.Count > 1);
            FeedRangeOwnershipContext context = await container.CreateFeedRangeOwnershipContextAsync(ranges);
            Container other = this.database.GetContainer(container.Id);
            Assert.ThrowsException<ArgumentException>(() => other.TryGetFeedRangeForPartitionKey(context, new PartitionKey("WA")));
            foreach (PartitionKey key in new[] { new PartitionKey("WA"), new PartitionKey(42), new PartitionKey(true), PartitionKey.Null, default, PartitionKey.None })
            {
                FeedRange owner = container.TryGetFeedRangeForPartitionKey(context, key);
                Assert.IsNotNull(owner);
                Assert.IsTrue(ranges.Any(range => object.ReferenceEquals(range, owner)));
                FeedRangeOwnershipContext subset = await container.CreateFeedRangeOwnershipContextAsync(new[] { owner });
                Assert.AreSame(owner, container.TryGetFeedRangeForPartitionKey(subset, key));
                FeedRangeOwnershipContext missing = await container.CreateFeedRangeOwnershipContextAsync(
                    ranges.Where(range => !object.ReferenceEquals(range, owner)).ToArray());
                Assert.IsNull(container.TryGetFeedRangeForPartitionKey(missing, key));
                if (!key.IsNone)
                {
                    Assert.IsTrue(await container.IsFeedRangePartOfAsync(owner, FeedRange.FromPartitionKey(key.InternalKey == null ? PartitionKey.Null : key)));
                }
            }
        }

        [TestMethod]
        public async Task ResolvesCompleteHierarchicalKeysAndRejectsPrefixes()
        {
            Container container = await this.database.CreateContainerAsync(
                new ContainerProperties(Guid.NewGuid().ToString(), new List<string> { "/city", "/state" }),
                throughput: 20000);
            IReadOnlyList<FeedRange> ranges = await container.GetFeedRangesAsync();
            PartitionKey key = new PartitionKeyBuilder().Add("Redmond").Add("WA").Build();
            FeedRangeOwnershipContext context = await container.CreateFeedRangeOwnershipContextAsync(ranges);
            FeedRange owner = container.TryGetFeedRangeForPartitionKey(context, key);
            Assert.IsNotNull(owner);
            Assert.IsTrue(ranges.Any(range => object.ReferenceEquals(range, owner)));
            Assert.IsTrue(await container.IsFeedRangePartOfAsync(owner, FeedRange.FromPartitionKey(key)));
            Assert.ThrowsException<ArgumentException>(
                () => container.TryGetFeedRangeForPartitionKey(context, new PartitionKey("Redmond")));
        }
    }
}
#endif
