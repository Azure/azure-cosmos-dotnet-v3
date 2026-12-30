//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Query.Core.QueryPlan;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class SecondaryIndexQueryPlanSelectorTests
    {
        [TestMethod]
        public async Task SelectAsyncReturnsSinglePointCandidate()
        {
            ISecondaryIndexMetadata candidate = CreateCandidate("b");
            Range<string> pointRange = Range<string>.GetPointRange("point");

            SecondaryIndexQueryPlan result = await SecondaryIndexQueryPlanSelector.SelectAsync(
                new[] { candidate },
                (_, _) => Task.FromResult(CreatePlan(pointRange)),
                CancellationToken.None);

            Assert.AreSame(candidate, result.Metadata);
            Assert.AreSame(pointRange, result.QueryRange);
        }

        [TestMethod]
        public async Task SelectAsyncRejectsNonPointInterval()
        {
            SecondaryIndexQueryPlan result = await SelectWithRangesAsync(
                new Range<string>("a", "b", isMinInclusive: true, isMaxInclusive: false));

            Assert.IsNull(result);
        }

        [TestMethod]
        public async Task SelectAsyncRejectsMultiplePointRanges()
        {
            SecondaryIndexQueryPlan result = await SelectWithRangesAsync(
                Range<string>.GetPointRange("a"),
                Range<string>.GetPointRange("b"));

            Assert.IsNull(result);
        }

        [TestMethod]
        public async Task SelectAsyncRejectsFullRange()
        {
            SecondaryIndexQueryPlan result = await SelectWithRangesAsync(FeedRangeEpk.FullRange.Range);

            Assert.IsNull(result);
        }

        [TestMethod]
        public async Task SelectAsyncReturnsNullForZeroCandidates()
        {
            Mock<CosmosQueryClient> queryClient = new Mock<CosmosQueryClient>(MockBehavior.Strict);

            SecondaryIndexQueryPlan result = await SecondaryIndexQueryPlanSelector.SelectAsync(
                queryClient.Object,
                new SqlQuerySpec("SELECT * FROM c"),
                ResourceType.Document,
                Array.Empty<ISecondaryIndexMetadata>(),
                Cosmos.GeospatialType.Geography,
                useSystemPrefix: false,
                isHybridSearchQueryPlanOptimizationDisabled: false,
                NoOpTrace.Singleton,
                CancellationToken.None);

            Assert.IsNull(result);
            queryClient.VerifyNoOtherCalls();
        }

        [TestMethod]
        public async Task SelectAsyncPlansEachCandidateAndUsesRidTieBreak()
        {
            SqlQuerySpec querySpec = new SqlQuerySpec("SELECT * FROM c WHERE c.region = @region");
            ISecondaryIndexMetadata higherRid = CreateCandidate("b");
            ISecondaryIndexMetadata lowerRid = CreateCandidate("a");
            Range<string> higherRidRange = Range<string>.GetPointRange("higher");
            Range<string> lowerRidRange = Range<string>.GetPointRange("lower");
            Mock<CosmosQueryClient> queryClient = new Mock<CosmosQueryClient>(MockBehavior.Strict);
            queryClient.Setup(client => client.BypassQueryParsing()).Returns(false);
            queryClient.Setup(client => client.TryGetPartitionedQueryExecutionInfoAsync(
                    querySpec,
                    ResourceType.Document,
                    higherRid.PartitionKey,
                    null,
                    true,
                    false,
                    true,
                    false,
                    true,
                    false,
                    false,
                    Cosmos.GeospatialType.Geography,
                    CancellationToken.None))
                .ReturnsAsync(TryCatch<PartitionedQueryExecutionInfo>.FromResult(CreatePlan(higherRidRange)));
            queryClient.Setup(client => client.TryGetPartitionedQueryExecutionInfoAsync(
                    querySpec,
                    ResourceType.Document,
                    lowerRid.PartitionKey,
                    null,
                    true,
                    false,
                    true,
                    false,
                    true,
                    false,
                    false,
                    Cosmos.GeospatialType.Geography,
                    CancellationToken.None))
                .ReturnsAsync(TryCatch<PartitionedQueryExecutionInfo>.FromResult(CreatePlan(lowerRidRange)));

            SecondaryIndexQueryPlan result = await SecondaryIndexQueryPlanSelector.SelectAsync(
                queryClient.Object,
                querySpec,
                ResourceType.Document,
                new[] { higherRid, lowerRid },
                Cosmos.GeospatialType.Geography,
                useSystemPrefix: false,
                isHybridSearchQueryPlanOptimizationDisabled: false,
                NoOpTrace.Singleton,
                CancellationToken.None);

            Assert.AreSame(lowerRid, result.Metadata);
            Assert.AreSame(lowerRidRange, result.QueryRange);
            queryClient.Verify(client => client.TryGetPartitionedQueryExecutionInfoAsync(
                querySpec,
                ResourceType.Document,
                higherRid.PartitionKey,
                null,
                true,
                false,
                true,
                false,
                true,
                false,
                false,
                Cosmos.GeospatialType.Geography,
                CancellationToken.None), Times.Once);
            queryClient.Verify(client => client.TryGetPartitionedQueryExecutionInfoAsync(
                querySpec,
                ResourceType.Document,
                lowerRid.PartitionKey,
                null,
                true,
                false,
                true,
                false,
                true,
                false,
                false,
                Cosmos.GeospatialType.Geography,
                CancellationToken.None), Times.Once);
        }

        [TestMethod]
        public async Task SelectAsyncReturnsNullWhenQueryParsingIsUnavailable()
        {
            Mock<CosmosQueryClient> queryClient = new Mock<CosmosQueryClient>(MockBehavior.Strict);
            queryClient.Setup(client => client.BypassQueryParsing()).Returns(true);

            SecondaryIndexQueryPlan result = await SecondaryIndexQueryPlanSelector.SelectAsync(
                queryClient.Object,
                new SqlQuerySpec("SELECT * FROM c"),
                ResourceType.Document,
                new[] { CreateCandidate("a") },
                Cosmos.GeospatialType.Geography,
                useSystemPrefix: false,
                isHybridSearchQueryPlanOptimizationDisabled: false,
                NoOpTrace.Singleton,
                CancellationToken.None);

            Assert.IsNull(result);
            queryClient.Verify(client => client.BypassQueryParsing(), Times.Once);
            queryClient.VerifyNoOtherCalls();
        }

        [TestMethod]
        public async Task SelectAsyncPropagatesPlanningFailure()
        {
            InvalidOperationException expected = new InvalidOperationException("Planning failed.");

            InvalidOperationException actual = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                SecondaryIndexQueryPlanSelector.SelectAsync(
                    new[] { CreateCandidate("a") },
                    (_, _) => Task.FromException<PartitionedQueryExecutionInfo>(expected),
                    CancellationToken.None));

            Assert.AreSame(expected, actual);
        }

        private static Task<SecondaryIndexQueryPlan> SelectWithRangesAsync(params Range<string>[] ranges)
        {
            return SecondaryIndexQueryPlanSelector.SelectAsync(
                new[] { CreateCandidate("a") },
                (_, _) => Task.FromResult(CreatePlan(ranges)),
                CancellationToken.None);
        }

        private static PartitionedQueryExecutionInfo CreatePlan(params Range<string>[] ranges)
        {
            return new PartitionedQueryExecutionInfo
            {
                QueryInfo = new QueryInfo(),
                QueryRanges = ranges.ToList(),
            };
        }

        private static ISecondaryIndexMetadata CreateCandidate(string rid)
        {
            return new SecondaryIndexMetadata(
                id: rid,
                rid: rid,
                sourceCollectionRid: "sourceRid",
                partitionKey: new PartitionKeyDefinition
                {
                    Paths = new Collection<string> { "/region" },
                    Kind = PartitionKind.Hash,
                    Version = PartitionKeyDefinitionVersion.V2,
                },
                indexingPolicy: new Microsoft.Azure.Cosmos.IndexingPolicy(),
                includedProperties: new Dictionary<string, PropertyPath>(),
                consistencyLevel: Microsoft.Azure.Cosmos.ConsistencyLevel.Eventual);
        }
    }
}
