// ------------------------------------------------------------
//  Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Documents
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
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
        public void RetryWith449_BackoffDoublesFrom10msAndCapsAt1s()
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy =
                new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(disableRetryWithPolicy: false, waitTimeInSecondsOverride: 60);
            DocumentServiceRequest request = DocumentServiceRequest.Create(OperationType.Create, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);

            // First retry is not penalised; then 10, 20, 40, ... ms (+1..4 ms salt), capped at 1000 ms.
            int[] expectedBase = new[] { 0, 10, 20, 40, 80, 160, 320, 640, 1000, 1000, 1000 };
            for (int i = 0; i < expectedBase.Length; i++)
            {
                Assert.IsTrue(retryPolicy.TryHandleResponseSynchronously(request, null, new RetryWithException("449"), out ShouldRetryResult result));
                Assert.IsTrue(result.ShouldRetry, $"attempt {i}");
                double backoffMs = result.BackoffTime.TotalMilliseconds;
                if (expectedBase[i] == 0 || expectedBase[i] == 1000)
                {
                    Assert.AreEqual(expectedBase[i], backoffMs, $"attempt {i}");
                }
                else
                {
                    Assert.IsTrue(backoffMs > expectedBase[i] && backoffMs < expectedBase[i] + 5, $"attempt {i}: backoff {backoffMs} ms, expected {expectedBase[i]}+salt(1..4)");
                }
            }

            // Negative control: a 410 Gone on the same policy shape uses the 1 s Gone schedule, not the 10 ms RetryWith schedule.
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> gonePolicy =
                new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(disableRetryWithPolicy: false, waitTimeInSecondsOverride: 60);
            Assert.IsTrue(gonePolicy.TryHandleResponseSynchronously(request, null, new GoneException("410", SubStatusCodes.Unknown), out ShouldRetryResult goneFirst));
            Assert.AreEqual(TimeSpan.Zero, goneFirst.BackoffTime);
            Assert.IsTrue(gonePolicy.TryHandleResponseSynchronously(request, null, new GoneException("410", SubStatusCodes.Unknown), out ShouldRetryResult goneSecond));
            Assert.AreEqual(1000, goneSecond.BackoffTime.TotalMilliseconds);
        }

        [TestMethod]
        public async Task RetryWith449_BudgetExhausted_SurfacesRetryWithException()
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy =
                new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(disableRetryWithPolicy: false, waitTimeInSecondsOverride: 1);
            DocumentServiceRequest request = DocumentServiceRequest.Create(OperationType.Create, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);

            for (int i = 0; i < 2; i++)
            {
                Assert.IsTrue(retryPolicy.TryHandleResponseSynchronously(request, null, new RetryWithException("449"), out ShouldRetryResult early));
                Assert.IsTrue(early.ShouldRetry, "Within budget, 449 is retried");
            }

            await Task.Delay(RetryWaitTimeMilliseconds);

            RetryWithException last = new RetryWithException("last 449");
            Assert.IsTrue(retryPolicy.TryHandleResponseSynchronously(request, null, last, out ShouldRetryResult exhausted));
            Assert.IsFalse(exhausted.ShouldRetry, "449 must stop being retried once the wait budget is exhausted");
            Assert.AreSame(last, exhausted.ExceptionToThrow);
            Assert.AreEqual((System.Net.HttpStatusCode)StatusCodes.RetryWith, ((DocumentClientException)exhausted.ExceptionToThrow).StatusCode);
        }

        [TestMethod]
        public void RetryWith449_DisabledPolicy_DoesNotRetry()
        {
            GoneAndRetryWithRequestRetryPolicy<StoreResponse> retryPolicy =
                new GoneAndRetryWithRequestRetryPolicy<StoreResponse>(disableRetryWithPolicy: true, waitTimeInSecondsOverride: 60);
            DocumentServiceRequest request = DocumentServiceRequest.Create(OperationType.Create, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            RetryWithException retryWith = new RetryWithException("449");

            Assert.IsTrue(retryPolicy.TryHandleResponseSynchronously(request, null, retryWith, out ShouldRetryResult result));
            Assert.IsFalse(result.ShouldRetry);
            Assert.AreEqual(TimeSpan.Zero, result.BackoffTime);

            // No replacement exception: the caller propagates the original 449 to the user.
            Assert.IsNull(result.ExceptionToThrow);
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