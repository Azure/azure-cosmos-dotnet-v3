//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class InvalidPartitionExceptionRetryPolicyTests
    {
        [TestMethod]
        public async Task TwoConsecutive410_1000_RetryOnceThenStop()
        {
            InvalidPartitionExceptionRetryPolicy policy = new InvalidPartitionExceptionRetryPolicy(nextPolicy: null);
            DocumentServiceRequest request = CreateRequestWithRoutingHints();
            policy.OnBeforeSendRequest(request);

            ShouldRetryResult first = await policy.ShouldRetryAsync(CreateNameCacheStale(), CancellationToken.None);
            Assert.IsTrue(first.ShouldRetry);
            Assert.AreEqual(TimeSpan.Zero, first.BackoffTime);
            Assert.IsTrue(request.ForceNameCacheRefresh);
            Assert.IsNull(request.PartitionKeyRangeIdentity);
            Assert.IsNull(request.RequestContext.ResolvedPartitionKeyRange);

            policy.OnBeforeSendRequest(request);
            ShouldRetryResult second = await policy.ShouldRetryAsync(CreateNameCacheStale(), CancellationToken.None);
            Assert.IsFalse(second.ShouldRetry, "A second 410/1000 must not be retried");
        }

        [TestMethod]
        public async Task GoneWithOtherSubStatus_IsNotHandledAndLeavesRoutingHints()
        {
            InvalidPartitionExceptionRetryPolicy policy = new InvalidPartitionExceptionRetryPolicy(nextPolicy: null);
            DocumentServiceRequest request = CreateRequestWithRoutingHints();
            policy.OnBeforeSendRequest(request);

            GoneException gone = new GoneException("gone", SubStatusCodes.PartitionKeyRangeGone);
            ShouldRetryResult result = await policy.ShouldRetryAsync(gone, CancellationToken.None);
            Assert.IsFalse(result.ShouldRetry);
            Assert.IsFalse(request.ForceNameCacheRefresh);
            Assert.IsNotNull(request.PartitionKeyRangeIdentity);

            // The once-only budget was not consumed by the unrelated 410.
            ShouldRetryResult nameCacheStale = await policy.ShouldRetryAsync(CreateNameCacheStale(), CancellationToken.None);
            Assert.IsTrue(nameCacheStale.ShouldRetry);
        }

        [TestMethod]
        public async Task NameCacheStale_WithoutOnBeforeSendRequest_Throws()
        {
            InvalidPartitionExceptionRetryPolicy policy = new InvalidPartitionExceptionRetryPolicy(nextPolicy: null);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => policy.ShouldRetryAsync(CreateNameCacheStale(), CancellationToken.None));
        }

        private static DocumentServiceRequest CreateRequestWithRoutingHints()
        {
            DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, "dbs/db/colls/coll/docs/doc", AuthorizationTokenType.PrimaryMasterKey);
            request.RouteTo(new PartitionKeyRangeIdentity("coll", "0"));
            request.RequestContext.ResolvedPartitionKeyRange = new PartitionKeyRange { Id = "0" };
            Assert.IsNotNull(request.PartitionKeyRangeIdentity);
            Assert.IsFalse(request.ForceNameCacheRefresh);
            return request;
        }

        private static DocumentClientException CreateNameCacheStale()
        {
            return new InvalidPartitionException("stale");
        }
    }
}
