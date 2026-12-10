//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if PREVIEW
namespace Microsoft.Azure.Cosmos.Tests.FeedRange
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using FeedRange = Microsoft.Azure.Cosmos.FeedRange;
    using PartitionKey = Microsoft.Azure.Cosmos.PartitionKey;
    using PartitionKeyDefinitionVersion = Microsoft.Azure.Documents.PartitionKeyDefinitionVersion;

    [TestClass]
    public class TryGetFeedRangeForPartitionKeyTests
    {
        [TestMethod]
        [DataRow(false, 0, 1, 2)]
        [DataRow(false, 2, 1, 0)]
        [DataRow(false, 1, 0, 2)]
        [DataRow(false, 0, 2, 1)]
        [DataRow(true, 0, 1, 2)]
        [DataRow(true, 2, 1, 0)]
        [DataRow(true, 1, 0, 2)]
        [DataRow(true, 0, 2, 1)]
        public void IndexPreservesIdentityAndHandlesBoundariesAndGaps(bool lengthAware, int firstIndex, int secondIndex, int thirdIndex)
        {
            FeedRange first = CreateRange("", "40");
            FeedRange second = CreateRange("60", "80", maxInclusive: true);
            FeedRange third = FeedRange.FromJsonString(CreateRange("90", "FF").ToJsonString());
            FeedRange[] ranges = { first, second, third };
            FeedRange[] originalOrder = { ranges[firstIndex], ranges[secondIndex], ranges[thirdIndex] };
            FeedRange[] source = originalOrder.ToArray();
            ContainerCore.FeedRangeEpkIndex index = ContainerCore.FeedRangeEpkIndex.Create(source, lengthAware, default);

            Assert.AreSame(first, index.TryGetFeedRange(""));
            Assert.AreSame(first, index.TryGetFeedRange("20"));
            Assert.IsNull(index.TryGetFeedRange("40"));
            Assert.IsNull(index.TryGetFeedRange("50"));
            Assert.AreSame(second, index.TryGetFeedRange("60"));
            Assert.AreSame(second, index.TryGetFeedRange("80"));
            Assert.IsNull(index.TryGetFeedRange("81"));
            Assert.AreSame(third, index.TryGetFeedRange("90"));
            Assert.IsNull(index.TryGetFeedRange("FF"));
            CollectionAssert.AreEqual(originalOrder, source);
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public void IndexHonorsConfiguredLengthAwareComparer(bool lengthAware, bool reverse)
        {
            const string shortBoundary = "06AB34CFE4E482236BCACBBF50E234AB";
            string paddedBoundary = shortBoundary + new string('0', 32);
            FeedRange left = CreateRange("", paddedBoundary);
            FeedRange right = CreateRange(paddedBoundary, "FF");
            FeedRange[] ranges = reverse ? new[] { right, left } : new[] { left, right };
            ContainerCore.FeedRangeEpkIndex index = ContainerCore.FeedRangeEpkIndex.Create(ranges, lengthAware, default);

            Assert.AreSame(lengthAware ? right : left, index.TryGetFeedRange(shortBoundary));
            Assert.AreSame(right, index.TryGetFeedRange(paddedBoundary));
            Assert.AreSame(right, index.TryGetFeedRange("0800000000000000000000000000000000000000000000000000000000000000"));

            FeedRange unpaddedToPadded = CreateRange(shortBoundary, paddedBoundary);
            if (lengthAware)
            {
                Assert.ThrowsException<ArgumentException>(
                    () => ContainerCore.FeedRangeEpkIndex.Create(new[] { unpaddedToPadded }, lengthAware, default));
            }
            else
            {
                ContainerCore.FeedRangeEpkIndex unpaddedIndex = ContainerCore.FeedRangeEpkIndex.Create(new[] { unpaddedToPadded }, lengthAware, default);
                Assert.AreSame(unpaddedToPadded, unpaddedIndex.TryGetFeedRange(shortBoundary));
                Assert.IsNull(unpaddedIndex.TryGetFeedRange(paddedBoundary));
            }

            FeedRange inclusive = CreateRange(shortBoundary, paddedBoundary, maxInclusive: true);
            ContainerCore.FeedRangeEpkIndex inclusiveIndex = ContainerCore.FeedRangeEpkIndex.Create(new[] { inclusive }, lengthAware, default);
            Assert.AreSame(inclusive, inclusiveIndex.TryGetFeedRange(shortBoundary));
            Assert.AreSame(inclusive, inclusiveIndex.TryGetFeedRange(paddedBoundary));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void IndexSupportsPointRangesAndEmptyLists(bool lengthAware)
        {
            FeedRange point = CreateRange("40", "40", maxInclusive: true);
            ContainerCore.FeedRangeEpkIndex index = ContainerCore.FeedRangeEpkIndex.Create(new[] { point }, lengthAware, default);
            Assert.AreSame(point, index.TryGetFeedRange("40"));
            Assert.IsNull(index.TryGetFeedRange("41"));
            Assert.IsNull(ContainerCore.FeedRangeEpkIndex.Create(Array.Empty<FeedRange>(), lengthAware, default).TryGetFeedRange("40"));
            Assert.ThrowsException<ArgumentNullException>(() => index.TryGetFeedRange(null));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void IndexMatchesLinearLookupAndPairwiseOverlapValidation(bool lengthAware)
        {
            string[] boundaries = { "", "20", "2000", "40", "60", "80", "FF" };
            string[] points = boundaries.Concat(new[] { "10", "30", "50", "70", "90" }).ToArray();
            var (comparer, _) = RangeComparerProvider.GetComparers(lengthAware);
            List<FeedRangeEpk> ranges = new List<FeedRangeEpk>();
            foreach (string min in boundaries)
            {
                foreach (string max in boundaries)
                {
                    int comparison = comparer.Compare(Range<string>.GetPointRange(min), Range<string>.GetPointRange(max));
                    if (comparison < 0)
                    {
                        ranges.Add((FeedRangeEpk)CreateRange(min, max));
                    }

                    if (comparison <= 0)
                    {
                        ranges.Add((FeedRangeEpk)CreateRange(min, max, maxInclusive: true));
                    }
                }
            }

            foreach (FeedRangeEpk first in ranges)
            {
                foreach (FeedRangeEpk second in ranges)
                {
                    FeedRange[] source = { second, first };
                    if (ContainsPoint(first, second.Range.Min) || ContainsPoint(second, first.Range.Min))
                    {
                        Assert.ThrowsException<ArgumentException>(
                            () => ContainerCore.FeedRangeEpkIndex.Create(source, lengthAware, default));
                        continue;
                    }

                    ContainerCore.FeedRangeEpkIndex index = ContainerCore.FeedRangeEpkIndex.Create(source, lengthAware, default);
                    foreach (string point in points)
                    {
                        FeedRange expected = ContainsPoint(first, point) ? first : ContainsPoint(second, point) ? second : null;
                        Assert.AreSame(expected, index.TryGetFeedRange(point),
                            $"Ranges {first} and {second}, point {point}, lengthAware {lengthAware}.");
                    }
                }
            }

            bool ContainsPoint(FeedRangeEpk range, string point)
            {
                Range<string> pointRange = Range<string>.GetPointRange(point);
                int minComparison = comparer.Compare(Range<string>.GetPointRange(range.Range.Min), pointRange);
                int maxComparison = comparer.Compare(Range<string>.GetPointRange(range.Range.Max), pointRange);
                return minComparison <= 0 && (maxComparison > 0 || (maxComparison == 0 && range.Range.IsMaxInclusive));
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task FactoryRejectsInvalidAndOverlappingListsBeforeMetadata(bool lengthAware)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            client.ClientContext.ClientOptions.UseLengthAwareRangeComparer = lengthAware;
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string epk = key.InternalKey.GetEffectivePartitionKeyString(definition);
            FeedRange owner = CreateRange("", epk, maxInclusive: true);
            FeedRange afterOwner = CreateRange(epk + "10", epk + "40");
            FeedRange overlapping = CreateRange(epk + "20", epk + "60");
            IReadOnlyList<FeedRange>[] invalidLists =
            {
                new FeedRange[] { null },
                new[] { FeedRange.FromPartitionKey(new PartitionKey("value")) },
                new FeedRange[] { new FeedRangePartitionKeyRange("0") },
                new FeedRange[] { new JsonFeedRange("not-json") },
                new FeedRange[] { new JsonFeedRange("null") },
                new FeedRange[] { new JsonFeedRange("{\"Range\":null}") },
                new FeedRange[] { new JsonFeedRange("{\"Range\":{\"min\":\"20\"}}") },
                new FeedRange[] { new JsonFeedRange("{\"PK\":{}}") },
                new FeedRange[] { new JsonFeedRange("{\"PKRangeId\":{}}") },
                new FeedRange[] { new JsonFeedRange("{\"Range\":{\"min\":\"20\",\"max\":\"40\",\"isMinInclusive\":false}}") },
                new FeedRange[] { new JsonFeedRange("{\"Range\":{\"min\":null,\"max\":\"40\"}}") },
                new[] { CreateRange("40", "20") },
                new[] { CreateRange("40", "40") },
                new[] { CreateRange("20G", "40") },
                new[] { CreateRange("FF", "FFFF") },
                new[] { CreateRange("", "60"), CreateRange("40", "80") },
                new[] { CreateRange("40", "80"), CreateRange("40", "80") },
                new[] { CreateRange("", "40", maxInclusive: true), CreateRange("40", "80") },
                new[] { CreateRange("90", "FF"), CreateRange("", "60"), CreateRange("40", "80") },
                new[] { FeedRangeEpk.FullRange, CreateRange("40", "20") },
                new FeedRange[] { owner, null },
                new FeedRange[] { owner, new JsonFeedRange("not-json") },
                new[] { owner, afterOwner, overlapping },
                new[] { owner, afterOwner, afterOwner },
                new[] { afterOwner, overlapping, owner },
            };

            foreach (IReadOnlyList<FeedRange> ranges in invalidLists)
            {
                ArgumentException exception = await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => container.Object.CreateFeedRangeOwnershipContextAsync(ranges));
                Assert.AreEqual("feedRanges", exception.ParamName);
            }

            await Assert.ThrowsExceptionAsync<ArgumentNullException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(null));
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task LookupResolvesScalarKeysUsingBothHashVersions()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            foreach (PartitionKeyDefinitionVersion version in new[] { PartitionKeyDefinitionVersion.V1, PartitionKeyDefinitionVersion.V2 })
            {
                PartitionKeyDefinition definition = CreateDefinition(version);
                Mock<ContainerCore> container = CreateContainer(client, definition);
                PartitionKey[] keys = { new PartitionKey("WA"), new PartitionKey(42), new PartitionKey(true), PartitionKey.Null, default };
                foreach (PartitionKey key in keys)
                {
                    string epk = (key.InternalKey ?? PartitionKey.Null.InternalKey).GetEffectivePartitionKeyString(definition);
                    FeedRange owner = CreateRange(epk, "FF");
                    FeedRange before = CreateRange("", epk);
                    FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(new[] { owner, before });
                    Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, key));
                    FeedRangeOwnershipContext subset = await container.Object.CreateFeedRangeOwnershipContextAsync(new[] { before });
                    Assert.IsNull(container.Object.TryGetFeedRangeForPartitionKey(subset, key));
                }
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task LookupUsesClientComparerConfiguration(bool lengthAware)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            client.ClientContext.ClientOptions.UseLengthAwareRangeComparer = lengthAware;
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string paddedBoundary = key.InternalKey.GetEffectivePartitionKeyString(definition) + new string('0', 32);
            FeedRange left = CreateRange("", paddedBoundary);
            FeedRange right = CreateRange(paddedBoundary, "FF");
            FeedRange[] ranges = { right, left };
            FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            Assert.AreSame(lengthAware ? right : left, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            client.ClientContext.ClientOptions.UseLengthAwareRangeComparer = !lengthAware;
            Assert.AreSame(lengthAware ? right : left, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            FeedRangeOwnershipContext updated = await container.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            Assert.AreSame(lengthAware ? left : right, container.Object.TryGetFeedRangeForPartitionKey(updated, key));
        }

        [TestMethod]
        public async Task LookupRequiresCompleteHierarchicalKeys()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2, "/city", "/state");
            definition.Kind = PartitionKind.MultiHash;
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey complete = new PartitionKeyBuilder().Add("Redmond").Add("WA").Build();
            FeedRange owner = FeedRangeEpk.FullRange;
            FeedRange[] ranges = { owner };
            FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, complete));

            foreach (PartitionKey incomplete in new[] { new PartitionKey("Redmond"), PartitionKey.Null, default, PartitionKey.None })
            {
                ArgumentException exception = Assert.ThrowsException<ArgumentException>(
                    () => container.Object.TryGetFeedRangeForPartitionKey(context, incomplete));
                Assert.AreEqual("partitionKey", exception.ParamName);
            }

            PartitionKey extra = new PartitionKeyBuilder().Add("Redmond").Add("WA").Add("US").Build();
            Assert.ThrowsException<ArgumentException>(
                () => container.Object.TryGetFeedRangeForPartitionKey(context, extra));
        }

        [TestMethod]
        public async Task LookupResolvesMissingKeysWithContainerMetadata()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            foreach (int missingKeyKind in new[] { 0, 1, 2 })
            {
                PartitionKeyDefinition definition = missingKeyKind == 1
                    ? CreateDefinition(PartitionKeyDefinitionVersion.V1)
                    : CreateDefinition(PartitionKeyDefinitionVersion.V2);
                if (missingKeyKind == 1)
                {
                    definition.Paths = new Collection<string>();
                }

                if (missingKeyKind == 2)
                {
                    definition.IsSystemKey = true;
                }

                Mock<ContainerCore> container = CreateContainer(client, definition);
                PartitionKeyInternal none = missingKeyKind == 0 ? PartitionKeyInternal.Undefined : PartitionKeyInternal.Empty;
                string epk = none.GetEffectivePartitionKeyString(definition);
                FeedRange owner = CreateRange(epk, epk, maxInclusive: true);

                FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(new[] { owner });
                Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, PartitionKey.None));
                Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, PartitionKey.None));
                container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);
                container.Verify(c => c.GetNonePartitionKeyValueAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task FactoryCapturesSourceBeforeAwaitAndLookupNeverRereadsIt(bool reverse)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            FeedRange[] ranges = Enumerable.Range(0, 4097)
                .Select(i => CreateRange(i == 0 ? "" : i.ToString("X32"), i == 4096 ? "FF" : (i + 1).ToString("X32")))
                .ToArray();
            FeedRange expected = ranges[4096];
            if (reverse)
            {
                Array.Reverse(ranges);
            }

            CountingFeedRanges source = new CountingFeedRanges(ranges);

            for (int i = 1; i <= 3; i++)
            {
                TaskCompletionSource<ContainerProperties> metadata = new TaskCompletionSource<ContainerProperties>(TaskCreationOptions.RunContinuationsAsynchronously);
                container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).Returns(metadata.Task);
                Task<FeedRangeOwnershipContext> preparation = container.Object.CreateFeedRangeOwnershipContextAsync(source);
                Assert.IsFalse(preparation.IsCompleted);
                Assert.AreEqual(i * ranges.Length, source.Reads, "Each invocation must capture every entry before awaiting metadata.");
                metadata.SetResult(new ContainerProperties { PartitionKey = definition });
                FeedRangeOwnershipContext context = await preparation;
                for (int lookup = 0; lookup < 10; lookup++)
                {
                    Assert.AreSame(expected, container.Object.TryGetFeedRangeForPartitionKey(context, new PartitionKey("value")));
                }

                Assert.AreEqual(i * ranges.Length, source.Reads, "Lookup must not reread the caller list after capture.");
            }

            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerProperties { PartitionKey = definition });
            CountingFeedRanges replacement = new CountingFeedRanges(ranges);
            FeedRangeOwnershipContext replaced = await container.Object.CreateFeedRangeOwnershipContextAsync(replacement);
            Assert.AreSame(expected, container.Object.TryGetFeedRangeForPartitionKey(replaced, new PartitionKey("value")));
            Assert.AreEqual(ranges.Length, replacement.Reads);
        }

        [TestMethod]
        public async Task LookupPreservesOriginalCustomRangeAndSupportsConcurrentCalls()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            Mock<ContainerCore> container = CreateContainer(client, CreateDefinition(PartitionKeyDefinitionVersion.V2));
            JsonFeedRange original = new JsonFeedRange(FeedRangeEpk.FullRange.ToJsonString());
            FeedRange[] ranges = { original };
            FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .Throws(new InvalidOperationException("Lookup must not request metadata."));
            FeedRange[] results = await Task.WhenAll(Enumerable.Range(0, 20).Select(
                _ => Task.Run(() => container.Object.TryGetFeedRangeForPartitionKey(context, new PartitionKey("value")))));
            foreach (FeedRange result in results)
            {
                Assert.AreSame(original, result);
            }

            Assert.AreSame(original, container.Object.TryGetFeedRangeForPartitionKey(context, new PartitionKey("value")));
            Assert.AreEqual(1, original.Serializations);
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        [DataRow("Clear")]
        [DataRow("Replace")]
        [DataRow("Remove")]
        [DataRow("Reorder")]
        [DataRow("Add")]
        public async Task ContextIsolatesCapturedMembershipAndNewContextSeesChanges(string mutation)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string epk = key.InternalKey.GetEffectivePartitionKeyString(definition);
            FeedRange owner = CreateRange(epk, "FF");
            FeedRange before = CreateRange("", epk);
            List<FeedRange> source = new List<FeedRange> { owner, before };
            TaskCompletionSource<ContainerProperties> metadata = new TaskCompletionSource<ContainerProperties>(TaskCreationOptions.RunContinuationsAsynchronously);
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).Returns(metadata.Task);
            Task<FeedRangeOwnershipContext> preparation = container.Object.CreateFeedRangeOwnershipContextAsync(source);
            Assert.IsFalse(preparation.IsCompleted);
            CollectionAssert.AreEqual(new[] { owner, before }, source);

            switch (mutation)
            {
                case "Clear":
                    source.Clear();
                    break;
                case "Replace":
                    source[0] = CreateRange(epk, "FF");
                    break;
                case "Remove":
                    source.Remove(owner);
                    break;
                case "Reorder":
                    source.Reverse();
                    break;
                case "Add":
                    source.Add(FeedRangeEpk.FullRange);
                    break;
                default:
                    Assert.Fail("Unexpected source mutation.");
                    break;
            }

            metadata.SetResult(new ContainerProperties { PartitionKey = definition });
            FeedRangeOwnershipContext context = await preparation;
            Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            switch (mutation)
            {
                case "Clear":
                case "Remove":
                    Assert.IsNull(await CreateAndLookupAsync(container.Object, source, key));
                    source.Add(owner);
                    Assert.AreSame(owner, await CreateAndLookupAsync(container.Object, source, key));
                    break;
                case "Replace":
                    Assert.AreSame(source[0], await CreateAndLookupAsync(container.Object, source, key));
                    break;
                case "Reorder":
                    Assert.AreSame(owner, await CreateAndLookupAsync(container.Object, source, key));
                    CollectionAssert.AreEqual(new[] { before, owner }, source);
                    break;
                case "Add":
                    ArgumentException exception = await Assert.ThrowsExceptionAsync<ArgumentException>(
                        () => container.Object.CreateFeedRangeOwnershipContextAsync(source));
                    Assert.AreEqual("feedRanges", exception.ParamName);
                    break;
            }

            Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, key));
        }

        [TestMethod]
        public async Task ContextIsolatesCapturedBoundariesAndNewContextSeesChanges()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string epk = key.InternalKey.GetEffectivePartitionKeyString(definition);
            JsonFeedRange original = new JsonFeedRange(CreateRange(epk, "FF").ToJsonString());
            FeedRange[] ranges = { original };
            TaskCompletionSource<ContainerProperties> metadata = new TaskCompletionSource<ContainerProperties>(TaskCreationOptions.RunContinuationsAsynchronously);
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).Returns(metadata.Task);
            Task<FeedRangeOwnershipContext> preparation = container.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            Assert.IsFalse(preparation.IsCompleted);
            Assert.AreEqual(1, original.Serializations);
            original.Json = CreateRange("", epk).ToJsonString();

            metadata.SetResult(new ContainerProperties { PartitionKey = definition });
            FeedRangeOwnershipContext context = await preparation;
            Assert.AreSame(original, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            Assert.AreEqual(1, original.Serializations);
            Assert.IsNull(await CreateAndLookupAsync(container.Object, ranges, key));
            Assert.AreEqual(2, original.Serializations);
            Assert.AreSame(original, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            original.Json = CreateRange(epk, "FF").ToJsonString();
            Assert.AreSame(original, await CreateAndLookupAsync(container.Object, ranges, key));
            Assert.AreEqual(3, original.Serializations);
        }

        [TestMethod]
        public async Task LookupUsesSuppliedParentRangesWithoutConsultingCurrentRoutingMap()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string epk = key.InternalKey.GetEffectivePartitionKeyString(definition);
            FeedRange parent = FeedRange.FromJsonString(FeedRangeEpk.FullRange.ToJsonString());
            FeedRange[] parentRanges = { parent };
            FeedRange[] children = { CreateRange("", epk), CreateRange(epk, "FF") };
            FeedRangeOwnershipContext parentContext = await container.Object.CreateFeedRangeOwnershipContextAsync(parentRanges);
            FeedRangeOwnershipContext childrenContext = await container.Object.CreateFeedRangeOwnershipContextAsync(children);
            Assert.AreSame(parent, container.Object.TryGetFeedRangeForPartitionKey(parentContext, key));
            Assert.AreSame(children[1], container.Object.TryGetFeedRangeForPartitionKey(childrenContext, key));
            Assert.AreSame(parent, container.Object.TryGetFeedRangeForPartitionKey(parentContext, key));
            container.Verify(c => c.GetRoutingMapAsync(It.IsAny<CancellationToken>()), Times.Never);
            container.Verify(c => c.GetCachedRIDAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task FactoryHonorsCancellationDuringCaptureAndAllowsSubsequentCalls()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string epk = key.InternalKey.GetEffectivePartitionKeyString(definition);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            JsonFeedRange original = new JsonFeedRange(CreateRange(epk, "FF").ToJsonString(), cancellation.Cancel);
            FeedRange[] source = { CreateRange("", epk), original };
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(source, cancellation.Token));
            int serializations = original.Serializations;
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(source, cancellation.Token));
            Assert.AreEqual(serializations, original.Serializations, "Pre-canceled preparation must not read range representations.");
            Assert.AreSame(original, await CreateAndLookupAsync(container.Object, source, key));
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), cancellation.Token), Times.Never);
        }

        [TestMethod]
        public async Task FactoryPropagatesMetadataCancellationAndConvertsDocumentClientErrors()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            Mock<ContainerCore> container = CreateContainer(client, CreateDefinition(PartitionKeyDefinitionVersion.V2));
            FeedRange[] ranges = { FeedRangeEpk.FullRange };
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), cancellation.Token))
                .Returns(() =>
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<ContainerProperties>(cancellation.Token);
                });
            await Assert.ThrowsExceptionAsync<TaskCanceledException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(ranges, cancellation.Token));
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DocumentClientException("Metadata unavailable", innerException: null, statusCode: HttpStatusCode.ServiceUnavailable));
            CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(ranges));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        }

        [TestMethod]
        public async Task FactoryValidatesNullAndEmptyLists()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            Mock<ContainerCore> container = CreateContainer(client, CreateDefinition(PartitionKeyDefinitionVersion.V2));
            ArgumentNullException exception = await Assert.ThrowsExceptionAsync<ArgumentNullException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(null));
            Assert.AreEqual("feedRanges", exception.ParamName);
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
            FeedRangeOwnershipContext empty = await container.Object.CreateFeedRangeOwnershipContextAsync(Array.Empty<FeedRange>());
            Assert.IsNull(container.Object.TryGetFeedRangeForPartitionKey(empty, new PartitionKey("value")));
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task LookupRejectsNullForeignContextsAndCancellation()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> creator = CreateContainer(client, definition);
            FeedRange original = FeedRangeEpk.FullRange;
            FeedRange[] ranges = { original };
            Mock<ContainerCore> sameResource = CreateContainer(client, definition);
            FeedRangeOwnershipContext context = await creator.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            PartitionKey key = new PartitionKey("value");
            Assert.AreEqual("context", Assert.ThrowsException<ArgumentNullException>(
                () => creator.Object.TryGetFeedRangeForPartitionKey(null, key)).ParamName);
            Assert.AreEqual("context", Assert.ThrowsException<ArgumentException>(
                () => sameResource.Object.TryGetFeedRangeForPartitionKey(context, key)).ParamName);
            Assert.ThrowsException<OperationCanceledException>(
                () => creator.Object.TryGetFeedRangeForPartitionKey(context, key, new CancellationToken(canceled: true)));
            Assert.AreSame(original, creator.Object.TryGetFeedRangeForPartitionKey(context, key));
            sameResource.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task InvalidInputFailsBeforeMetadataAndCanBeCorrectedForNextCall()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            Mock<ContainerCore> container = CreateContainer(client, CreateDefinition(PartitionKeyDefinitionVersion.V2));
            JsonFeedRange range = new JsonFeedRange("not-json");
            FeedRange[] ranges = { range };
            await Assert.ThrowsExceptionAsync<ArgumentException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(ranges));
            Assert.AreEqual(1, range.Serializations, "Invalid custom ranges must not be serialized again to format the error.");
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
            container.Verify(c => c.GetNonePartitionKeyValueAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
            range.Json = FeedRangeEpk.FullRange.ToJsonString();
            Assert.AreSame(range, await CreateAndLookupAsync(container.Object, ranges, new PartitionKey("value")));
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);
            container.Verify(c => c.GetRoutingMapAsync(It.IsAny<CancellationToken>()), Times.Never);
            container.Verify(c => c.GetCachedRIDAsync(It.IsAny<bool>(), It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public void ContextHasNoDeclaredPublicSurface()
        {
            Type context = typeof(FeedRangeOwnershipContext);
            Assert.IsTrue(context.IsSealed);
            Assert.AreEqual(0, context.GetMembers(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Length);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ContextSnapshotsMutablePartitionKeyMetadata(bool useV2)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinitionVersion version = useV2 ? PartitionKeyDefinitionVersion.V2 : PartitionKeyDefinitionVersion.V1;
            PartitionKeyDefinition definition = CreateDefinition(version);
            definition.Paths = new Collection<string> { "/pk" };
            Mock<ContainerCore> container = CreateContainer(client, definition);
            PartitionKey key = new PartitionKey("value");
            string keyEpk = key.InternalKey.GetEffectivePartitionKeyString(definition);
            string noneEpk = PartitionKeyInternal.Undefined.GetEffectivePartitionKeyString(definition);
            FeedRange owner = CreateRange(keyEpk, keyEpk, maxInclusive: true);
            FeedRange noneOwner = CreateRange(noneEpk, noneEpk, maxInclusive: true);
            FeedRange[] ranges = { owner, noneOwner };
            FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(ranges);

            definition.Version = version == PartitionKeyDefinitionVersion.V1
                ? PartitionKeyDefinitionVersion.V2 : PartitionKeyDefinitionVersion.V1;
            Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            definition.Kind = PartitionKind.MultiHash;
            definition.IsSystemKey = true;
            definition.Paths.Clear();
            definition.Paths.Add("/city");
            definition.Paths.Add("/state");
            Assert.AreSame(owner, container.Object.TryGetFeedRangeForPartitionKey(context, key));
            Assert.AreSame(noneOwner, container.Object.TryGetFeedRangeForPartitionKey(context, PartitionKey.None));
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()), Times.Once);

            FeedRangeOwnershipContext updated = await container.Object.CreateFeedRangeOwnershipContextAsync(ranges);
            Assert.ThrowsException<ArgumentException>(() => container.Object.TryGetFeedRangeForPartitionKey(updated, key));
        }

        [TestMethod]
        public async Task FactoryObservesCancellationAfterMetadataCompletes()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), cancellation.Token))
                .Returns(() =>
                {
                    cancellation.Cancel();
                    return Task.FromResult(new ContainerProperties { PartitionKey = definition });
                });
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => container.Object.CreateFeedRangeOwnershipContextAsync(new[] { FeedRangeEpk.FullRange }, cancellation.Token));
            FeedRangeOwnershipContext context = await container.Object.CreateFeedRangeOwnershipContextAsync(new[] { FeedRangeEpk.FullRange });
            Assert.AreSame(FeedRangeEpk.FullRange, container.Object.TryGetFeedRangeForPartitionKey(context, PartitionKey.None));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task PartitionKeyDefinitionPreservesTraceAndLegacyBehavior(bool useLegacyOverload)
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            PartitionKeyDefinition definition = CreateDefinition(PartitionKeyDefinitionVersion.V2);
            Mock<ContainerCore> container = CreateContainer(client, definition);
            container.Setup(c => c.GetPartitionKeyDefinitionAsync(It.IsAny<ITrace>(), It.IsAny<CancellationToken>())).CallBase();
            using ITrace operationTrace = Trace.GetRootTrace("Partition key metadata");
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            ITrace expectedTrace = useLegacyOverload ? NoOpTrace.Singleton : operationTrace;
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, expectedTrace, cancellation.Token))
                .ReturnsAsync(new ContainerProperties { PartitionKey = definition });

            PartitionKeyDefinition actual = useLegacyOverload
                ? await container.Object.GetPartitionKeyDefinitionAsync(cancellation.Token)
                : await container.Object.GetPartitionKeyDefinitionAsync(operationTrace, cancellation.Token);

            Assert.AreSame(definition, actual);
            container.Verify(c => c.GetCachedContainerPropertiesAsync(false, expectedTrace, cancellation.Token), Times.Once);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task FactoryPreservesColdMetadataDiagnostics(bool failMetadata)
        {
            Mock<IHttpHandler> httpHandler = new Mock<IHttpHandler>();
            Uri endpoint = MockSetupsHelper.SetupSingleRegionAccount(
                "ownership-account", Microsoft.Azure.Cosmos.ConsistencyLevel.Session, httpHandler, out string regionEndpoint);
            MockSetupsHelper.SetupContainerProperties(httpHandler, regionEndpoint, "database", "container", "ccZ1ANCszwk=");
            Uri metadataUri = new Uri($"{regionEndpoint}/dbs/database/colls/container");
            if (failMetadata)
            {
                httpHandler.Setup(handler => handler.SendAsync(
                        It.Is<HttpRequestMessage>(request => request.RequestUri == metadataUri), It.IsAny<CancellationToken>()))
                    .Returns(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"code\":\"BadRequest\",\"message\":\"Metadata unavailable\"}"),
                    }));
            }

            using CosmosClient client = new CosmosClient(
                endpoint.ToString(),
                MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey,
                new CosmosClientOptions
                {
                    HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(httpHandler.Object)),
                });
            ContainerCore container = (ContainerCore)client.GetContainer("database", "container");
            using ITrace trace = Trace.GetRootTrace(nameof(FactoryPreservesColdMetadataDiagnostics));
            FeedRange original = FeedRangeEpk.FullRange;
            httpHandler.Verify(handler => handler.SendAsync(
                It.Is<HttpRequestMessage>(request => request.RequestUri == metadataUri), It.IsAny<CancellationToken>()), Times.Never);

            string diagnostics;
            if (failMetadata)
            {
                CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(() =>
                    container.CreateFeedRangeOwnershipContextAsync(new[] { original }, trace, default));
                Assert.AreEqual(HttpStatusCode.BadRequest, exception.StatusCode);
                diagnostics = exception.Diagnostics.ToString();
            }
            else
            {
                FeedRangeOwnershipContext context = await container.CreateFeedRangeOwnershipContextAsync(new[] { original }, trace, default);
                Assert.AreSame(original, container.TryGetFeedRangeForPartitionKey(context, new PartitionKey("value")));
                diagnostics = new Diagnostics.CosmosTraceDiagnostics(trace).ToString();
            }

            StringAssert.Contains(diagnostics, nameof(FactoryPreservesColdMetadataDiagnostics));
            StringAssert.Contains(diagnostics, metadataUri.AbsoluteUri);
            httpHandler.Verify(handler => handler.SendAsync(
                It.Is<HttpRequestMessage>(request => request.RequestUri == metadataUri), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task PublicApiUsesMetadataWithoutRequestingCurrentRoutingRanges()
        {
            Mock<IHttpHandler> httpHandler = new Mock<IHttpHandler>();
            Uri endpoint = MockSetupsHelper.SetupSingleRegionAccount(
                "ownership-account", Microsoft.Azure.Cosmos.ConsistencyLevel.Session, httpHandler, out string regionEndpoint);
            const string rid = "ccZ1ANCszwk=";
            MockSetupsHelper.SetupContainerProperties(httpHandler, regionEndpoint, "database", "container", rid);
            ResourceId resourceId = ResourceId.Parse(rid);
            Uri routingUri = new Uri($"{regionEndpoint}/dbs/{resourceId.DatabaseId}/colls/{resourceId.DocumentCollectionId}/pkranges");
            httpHandler.Setup(handler => handler.SendAsync(
                    It.Is<HttpRequestMessage>(request => request.RequestUri == routingUri), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            CosmosClientOptions options = new CosmosClientOptions
            {
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(httpHandler.Object)),
            };
            using CosmosClient client = new CosmosClient(endpoint.ToString(), MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey, options);
            Container container = client.GetContainer("database", "container");
            FeedRange original = new JsonFeedRange(FeedRangeEpk.FullRange.ToJsonString());
            FeedRange[] ranges = { original };
            httpHandler.Verify(handler => handler.SendAsync(
                It.Is<HttpRequestMessage>(request => request.RequestUri.AbsolutePath != "/"), It.IsAny<CancellationToken>()), Times.Never);
            Container other = client.GetContainer("database", "container");
            Assert.AreNotSame(container, other);
            FeedRangeOwnershipContext context = await container.CreateFeedRangeOwnershipContextAsync(ranges);
            Assert.ThrowsException<ArgumentException>(() => other.TryGetFeedRangeForPartitionKey(context, new PartitionKey("value")));
            Assert.AreSame(original, container.TryGetFeedRangeForPartitionKey(context, new PartitionKey("value")));
            Assert.AreSame(original, container.TryGetFeedRangeForPartitionKey(context, default));
            Assert.AreSame(original, container.TryGetFeedRangeForPartitionKey(context, PartitionKey.None));
            httpHandler.Verify(handler => handler.SendAsync(
                It.Is<HttpRequestMessage>(request => request.RequestUri.AbsoluteUri == $"{regionEndpoint}/dbs/database/colls/container"),
                It.IsAny<CancellationToken>()), Times.Once);
            httpHandler.Verify(handler => handler.SendAsync(
                It.Is<HttpRequestMessage>(request => request.RequestUri == routingUri), It.IsAny<CancellationToken>()), Times.Never);
        }

        private static FeedRange CreateRange(string min, string max, bool maxInclusive = false)
        {
            return new FeedRangeEpk(new Range<string>(min, max, true, maxInclusive));
        }

        private static PartitionKeyDefinition CreateDefinition(PartitionKeyDefinitionVersion version, params string[] paths)
        {
            return new PartitionKeyDefinition
            {
                Kind = PartitionKind.Hash,
                Version = version,
                Paths = new Collection<string>(paths.Length == 0 ? new[] { "/pk" } : paths),
            };
        }

        private static Mock<ContainerCore> CreateContainer(
            CosmosClient client,
            PartitionKeyDefinition definition,
            string databaseId = "database",
            string containerId = "container")
        {
            ContainerInternal original = (ContainerInternal)client.GetContainer(databaseId, containerId);
            Mock<ContainerCore> container = new Mock<ContainerCore>(original.ClientContext, (DatabaseInternal)original.Database, original.Id, null)
            {
                CallBase = true,
            };
            container.Setup(c => c.GetCachedContainerPropertiesAsync(false, It.IsAny<ITrace>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerProperties { PartitionKey = definition });
            return container;
        }

        private static async Task<FeedRange> CreateAndLookupAsync(Container container, IReadOnlyList<FeedRange> ranges, PartitionKey key)
        {
            FeedRangeOwnershipContext context = await container.CreateFeedRangeOwnershipContextAsync(ranges);
            return container.TryGetFeedRangeForPartitionKey(context, key);
        }

        private sealed class JsonFeedRange : FeedRange
        {
            private readonly Action onSerialize;
            private int serializations;

            public JsonFeedRange(string json, Action onSerialize = null)
            {
                this.Json = json;
                this.onSerialize = onSerialize;
            }

            public int Serializations => this.serializations;

            public string Json { get; set; }

            public override string ToJsonString()
            {
                Interlocked.Increment(ref this.serializations);
                this.onSerialize?.Invoke();
                return this.Json;
            }
        }

        private sealed class CountingFeedRanges : IReadOnlyList<FeedRange>
        {
            private readonly FeedRange[] ranges;
            private int reads;

            public CountingFeedRanges(FeedRange[] ranges)
            {
                this.ranges = ranges;
            }

            public int Reads => this.reads;

            public int Count => this.ranges.Length;

            public FeedRange this[int index]
            {
                get
                {
                    Interlocked.Increment(ref this.reads);
                    return this.ranges[index];
                }
            }

            public IEnumerator<FeedRange> GetEnumerator() => ((IEnumerable<FeedRange>)this.ranges).GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
        }
    }
}
#endif
