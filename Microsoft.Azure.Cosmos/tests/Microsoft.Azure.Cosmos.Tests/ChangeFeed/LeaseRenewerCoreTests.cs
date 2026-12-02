//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.ChangeFeed.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.ChangeFeed.Exceptions;
    using Microsoft.Azure.Cosmos.ChangeFeed.FeedManagement;
    using Microsoft.Azure.Cosmos.ChangeFeed.LeaseManagement;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class LeaseRenewerCoreTests
    {
        [TestMethod]
        [Timeout(10000)]
        public async Task RenewLoopContinuesAfterTransientFailureAndRethrowsLeaseLost()
        {
            DocumentServiceLease lease = new DocumentServiceLeaseCore { LeaseToken = "0" };
            Mock<DocumentServiceLeaseManager> manager = new Mock<DocumentServiceLeaseManager>(MockBehavior.Strict);
            LeaseLostException lost = new LeaseLostException();
            TimeSpan interval = TimeSpan.FromMilliseconds(20);
            Stopwatch elapsed = Stopwatch.StartNew();
            List<TimeSpan> renewalTimes = new List<TimeSpan>();
            int calls = 0;
            manager.Setup(m => m.RenewAsync(lease)).Returns(() =>
            {
                renewalTimes.Add(elapsed.Elapsed);
                calls++;
                return calls switch
                {
                    2 => Task.FromException<DocumentServiceLease>(new CosmosException("transient", HttpStatusCode.ServiceUnavailable, 0, string.Empty, 0)),
                    4 => Task.FromException<DocumentServiceLease>(lost),
                    _ => Task.FromResult(lease),
                };
            });

            LeaseRenewerCore renewer = new LeaseRenewerCore(lease, manager.Object, interval);
            using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            LeaseLostException caught = await Assert.ThrowsExceptionAsync<LeaseLostException>(() => renewer.RunAsync(timeout.Token));

            Assert.AreSame(lost, caught);
            manager.Verify(m => m.RenewAsync(lease), Times.Exactly(4));
            for (int i = 1; i < renewalTimes.Count; i++)
            {
                Assert.IsTrue(renewalTimes[i] - renewalTimes[i - 1] >= interval, "Renewal must wait a full interval between attempts.");
            }
        }

        [TestMethod]
        public async Task RenewLoopCompletesWhenCanceledBeforeFirstRenewal()
        {
            Mock<DocumentServiceLeaseManager> manager = new Mock<DocumentServiceLeaseManager>(MockBehavior.Strict);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            LeaseRenewerCore renewer = new LeaseRenewerCore(
                new DocumentServiceLeaseCore { LeaseToken = "0" }, manager.Object, TimeSpan.FromSeconds(1));

            await renewer.RunAsync(cancellation.Token);

            manager.Verify(m => m.RenewAsync(It.IsAny<DocumentServiceLease>()), Times.Never);
        }
    }
}
