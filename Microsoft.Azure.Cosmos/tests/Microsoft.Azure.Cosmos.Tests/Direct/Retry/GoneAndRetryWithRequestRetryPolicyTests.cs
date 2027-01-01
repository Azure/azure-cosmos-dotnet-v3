// ------------------------------------------------------------
//  Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Documents
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Net;
    using System.Reflection;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Rntbd;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class GoneAndRetryWithRequestRetryPolicyTests
    {
        private const int RetryWaitTimeMilliseconds = 2000;

        [TestMethod]
        public void Gone410_BackoffProgression_AndDefaultBudget()
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> policy = new(false);
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> shortBudget = new(false, waitTimeInSecondsOverride: 1);
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> exhaustedBudget = new(false, waitTimeInSecondsOverride: 0);
            FieldInfo durationTimer = typeof(GoneAndRetryWithRequestRetryPolicy<StoreResponse>)
                .GetField("durationTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(durationTimer);
            // Stopped timers keep the remaining budget independent of runner scheduling.
            foreach (GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy in new[] { policy, shortBudget, exhaustedBudget })
            {
                durationTimer.SetValue(retryPolicy, new Stopwatch());
            }

            Assert.AreEqual(TimeSpan.FromSeconds(30), policy.ExecuteContext.RemainingTimeInMsOnClientRequest);
            using DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            foreach (int seconds in new[] { 0, 1, 2, 4, 8, 15, 15 })
            {
                Assert.IsTrue(policy.TryHandleResponseSynchronously(
                    request, null, new GoneException("gone"), out ShouldRetryResult result));
                Assert.IsTrue(result.ShouldRetry);
                Assert.AreEqual(TimeSpan.FromSeconds(seconds), result.BackoffTime);
                Assert.AreEqual(TimeSpan.FromSeconds(30 - seconds), policy.ExecuteContext.RemainingTimeInMsOnClientRequest);
                Assert.IsTrue(policy.ExecuteContext.RemainingTimeInMsOnClientRequest > TimeSpan.Zero);
            }

            Assert.IsTrue(shortBudget.TryHandleResponseSynchronously(
                request, null, new GoneException("gone"), out ShouldRetryResult first));
            Assert.IsTrue(first.ShouldRetry);
            Assert.AreEqual(TimeSpan.Zero, first.BackoffTime);
            foreach (int nominalSeconds in new[] { 1, 2, 4 })
            {
                Assert.IsTrue(shortBudget.TryHandleResponseSynchronously(
                    request, null, new GoneException("gone"), out ShouldRetryResult bounded));
                Assert.IsTrue(bounded.ShouldRetry);
                Assert.AreEqual(TimeSpan.FromSeconds(1), bounded.BackoffTime,
                    $"The nominal {nominalSeconds}-second backoff must not exceed the one-second remaining budget.");
            }

            Assert.IsTrue(exhaustedBudget.TryHandleResponseSynchronously(
                request, null, new GoneException("gone"), out ShouldRetryResult immediate));
            Assert.IsTrue(immediate.ShouldRetry, "The first retry is allowed even at the budget boundary.");
            Assert.AreEqual(TimeSpan.Zero, immediate.BackoffTime);
            Assert.IsTrue(exhaustedBudget.TryHandleResponseSynchronously(
                request, null, new GoneException("gone"), out ShouldRetryResult exhausted));
            Assert.IsFalse(exhausted.ShouldRetry);
            Assert.IsInstanceOfType(exhausted.ExceptionToThrow, typeof(ServiceUnavailableException));
        }

        [TestMethod]
        [DataRow((int)SubStatusCodes.LeaseNotFound, false)]
        [DataRow((int)SubStatusCodes.TransportGenerated410, true)]
        public void WrappedGone_FirstAttempt_OnlyLeaseNotFoundBypassesLocalRetry(int subStatus, bool expectedRetry)
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> policy = new(disableRetryWithPolicy: false);
            using DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            GoneException wrapped = new GoneException(new Exception(), (SubStatusCodes)subStatus);

            Assert.IsTrue(policy.TryHandleResponseSynchronously(request, null, wrapped, out ShouldRetryResult result));
            Assert.AreEqual(expectedRetry, result.ShouldRetry);
            if (expectedRetry)
            {
                Assert.IsNull(result.ExceptionToThrow);
                Assert.AreEqual(TimeSpan.Zero, result.BackoffTime);
                Assert.IsTrue(policy.ExecuteContext.ForceRefresh);
            }
            else
            {
                Assert.IsInstanceOfType(result.ExceptionToThrow, typeof(ServiceUnavailableException));
                ServiceUnavailableException failure = (ServiceUnavailableException)result.ExceptionToThrow;
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
                Assert.AreEqual(SubStatusCodes.LeaseNotFound, failure.GetSubStatus());
            }
        }

        [TestMethod]
        [DataRow(3, 2, true)]
        [DataRow(3, 1, false)]
        [DataRow(null, 2, false)]
        public async Task ConnectivityDetectionUsesResolvedReplicaSetSize(
            int? targetReplicaSetSize,
            int failedReplicaCount,
            bool expectedConnectivityDetection)
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy =
                new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(
                    disableRetryWithPolicy: false,
                    waitTimeInSecondsOverride: 1,
                    detectConnectivityIssues: true);

            HashSet<TransportAddressUri> failedReplicas = new HashSet<TransportAddressUri>();
            for (int i = 0; i < failedReplicaCount; i++)
            {
                failedReplicas.Add(new TransportAddressUri(new Uri($"http://replica{i}.com")));
            }

            Mock<IClientSideRequestStatistics> statistics = new Mock<IClientSideRequestStatistics>();
            statistics.SetupGet(s => s.FailedReplicas).Returns(failedReplicas);
            statistics.SetupGet(s => s.RegionsContacted).Returns(new HashSet<(string, Uri)>());

            DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);
            request.RequestContext.ClientRequestStatistics = statistics.Object;
            request.RequestContext.ResolvedPartitionTargetReplicaSetSize = targetReplicaSetSize;

            for (int i = 0; i < 2; i++)
            {
                Assert.IsTrue(retryPolicy.TryHandleResponseSynchronously(
                    request,
                    new StoreResponse(),
                    new GoneException("message", SubStatusCodes.Unknown),
                    out ShouldRetryResult initialResult));
                Assert.IsTrue(initialResult.ShouldRetry);
            }

            await Task.Delay(RetryWaitTimeMilliseconds);

            Assert.IsTrue(retryPolicy.TryHandleResponseSynchronously(
                request,
                new StoreResponse(),
                new GoneException("message", SubStatusCodes.Unknown),
                out ShouldRetryResult retryResult));
            Assert.IsFalse(retryResult.ShouldRetry);
            Assert.IsInstanceOfType(retryResult.ExceptionToThrow, typeof(ServiceUnavailableException));
            Assert.AreEqual(
                expectedConnectivityDetection,
                retryResult.ExceptionToThrow.Message.Contains("unable to establish connections"));
        }

        [TestMethod]
        [Owner("askagarw")]
        public async Task ServiceUnavailableExceptionHasSubStatus()
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy = new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(false, waitTimeInSecondsOverride: 1);
            await Task.Delay(2000); // wait out the entire waittime to throw exception the second time.
            DocumentServiceRequest dsr = DocumentServiceRequest.Create(OperationType.Create, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            GoneException goneException = new GoneException(new Exception(), SubStatusCodes.TransportGenerated410);
            retryPolicy.TryHandleResponseSynchronously(dsr, null, goneException, out ShouldRetryResult shouldRetryResult); // first try

            retryPolicy.TryHandleResponseSynchronously(dsr, null, goneException, out shouldRetryResult);
            Assert.AreEqual(shouldRetryResult.ShouldRetry, false);
            Assert.IsTrue(shouldRetryResult.ExceptionToThrow is ServiceUnavailableException);
            ServiceUnavailableException sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.TransportGenerated410);

            PartitionKeyRangeIsSplittingException pkRangeSplitEx = new PartitionKeyRangeIsSplittingException();
            retryPolicy.TryHandleResponseSynchronously(dsr, null, pkRangeSplitEx, out shouldRetryResult);
            sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.Server_CompletingSplitExceededRetryLimit);

            InvalidPartitionException invalidPartitionEx = new InvalidPartitionException();
            retryPolicy.TryHandleResponseSynchronously(dsr, null, invalidPartitionEx, out shouldRetryResult);
            sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.Server_NameCacheIsStaleExceededRetryLimit);

            PartitionIsMigratingException partitionMigratingEx = new PartitionIsMigratingException();
            retryPolicy.TryHandleResponseSynchronously(dsr, null, partitionMigratingEx, out shouldRetryResult);
            sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.Server_CompletingPartitionMigrationExceededRetryLimit);

            LeaseNotFoundException leaseNotFoundEx = new LeaseNotFoundException();
            retryPolicy.TryHandleResponseSynchronously(dsr, null, leaseNotFoundEx, out shouldRetryResult);
            sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.LeaseNotFound);

            ArchivalPartitionNotPresentException archivalPartitionNotPresentEx = new ArchivalPartitionNotPresentException();
            retryPolicy.TryHandleResponseSynchronously(dsr, null, archivalPartitionNotPresentEx, out shouldRetryResult);
            sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.ArchivalPartitionNotPresent);
        }

        [TestMethod]
        [Owner("askagarw")]
        public async Task PreviousExceptionThrownOnTimeout()
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy = new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(false, waitTimeInSecondsOverride: 1);
            await Task.Delay(2000); // wait out the entire waittime to throw exception the second time.
            DocumentServiceRequest dsr = DocumentServiceRequest.Create(OperationType.Create, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            GoneException goneException = new GoneException(new Exception(), SubStatusCodes.TransportGenerated410);
            retryPolicy.TryHandleResponseSynchronously(dsr, null, goneException, out ShouldRetryResult shouldRetryResult); // first try

            // Timeout Gone Exception
            goneException = new GoneException(new Exception(), SubStatusCodes.TimeoutGenerated410);
            retryPolicy.TryHandleResponseSynchronously(dsr, null, goneException, out shouldRetryResult);
            ServiceUnavailableException sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
            Assert.AreEqual(sue.GetSubStatus(), SubStatusCodes.TransportGenerated410); // The first excception is thrown
        }

        [TestMethod]
        [Owner("aavasthy")]

        [DataRow(false, true)] // disableArchivalPartitionNotFoundRetry = false, Should retry
        [DataRow(true, false)] // disableArchivalPartitionNotFoundRetry = true, Should not retry
        public async Task ArchivalPartitionNotPresentRetryBehavior(bool disableArchivalPartitionNotFoundRetry, bool expectedRetry)
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy =
                new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(false, waitTimeInSecondsOverride: 1);

            DocumentServiceRequest dsr = DocumentServiceRequest.Create(
                OperationType.Create,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);
            dsr.DisableArchivalPartitionNotFoundRetry = disableArchivalPartitionNotFoundRetry;
            ArchivalPartitionNotPresentException archivalEx = new ArchivalPartitionNotPresentException();

            // First attempt
            retryPolicy.TryHandleResponseSynchronously(dsr, null, archivalEx, out ShouldRetryResult shouldRetryResult);
            Assert.AreEqual(shouldRetryResult.ShouldRetry, expectedRetry, $"Expected retry behavior mismatch for disableArchivalPartitionNotFoundRetry = {disableArchivalPartitionNotFoundRetry}");

            if (expectedRetry)
            {
                // Wait for the retry time to expire
                await Task.Delay(RetryWaitTimeMilliseconds);

                // Second attempt should fail
                retryPolicy.TryHandleResponseSynchronously(dsr, null, archivalEx, out shouldRetryResult);
                Assert.IsFalse(shouldRetryResult.ShouldRetry, "Should not retry after max retry time");
                Assert.IsInstanceOfType(shouldRetryResult.ExceptionToThrow, typeof(ServiceUnavailableException));
                ServiceUnavailableException sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
                Assert.AreEqual(SubStatusCodes.ArchivalPartitionNotPresent, sue.GetSubStatus());
            }
            else
            {
                Assert.IsInstanceOfType(shouldRetryResult.ExceptionToThrow, typeof(ServiceUnavailableException));
                ServiceUnavailableException sue = shouldRetryResult.ExceptionToThrow as ServiceUnavailableException;
                Assert.AreEqual(SubStatusCodes.ArchivalPartitionNotPresent, sue.GetSubStatus());
            }
        }
    }
}