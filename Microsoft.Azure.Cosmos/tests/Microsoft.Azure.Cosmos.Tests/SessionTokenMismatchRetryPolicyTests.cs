//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class SessionTokenMismatchRetryPolicyTests
    {
        [TestMethod]
        public async Task RemoteRegionPreferred_MaxInRegionRetryCount_Budget()
        {
            SessionRetryOptions options = new SessionRetryOptions
            {
                RemoteRegionPreferred = true,
                MaxInRegionRetryCount = 2,
                MinInRegionRetryTime = TimeSpan.Zero
            };
            SessionTokenMismatchRetryPolicy policy = new SessionTokenMismatchRetryPolicy(
                waitTimeInMilliSeconds: 10000, sessionRetryOptions: options);
            NotFoundException missing = SessionUnavailable();
            Assert.IsTrue((await policy.ShouldRetryAsync(missing, CancellationToken.None)).ShouldRetry);
            Assert.IsTrue((await policy.ShouldRetryAsync(missing, CancellationToken.None)).ShouldRetry);
            Assert.IsFalse((await policy.ShouldRetryAsync(missing, CancellationToken.None)).ShouldRetry);
            foreach (int count in new[] { 0, -1 })
            {
                options.MaxInRegionRetryCount = count;
                policy = new SessionTokenMismatchRetryPolicy(sessionRetryOptions: options);
                Assert.IsFalse((await policy.ShouldRetryAsync(missing, CancellationToken.None)).ShouldRetry);
            }

            policy = new SessionTokenMismatchRetryPolicy(sessionRetryOptions: options);
            Assert.IsFalse((await policy.ShouldRetryAsync(new NotFoundException(), CancellationToken.None)).ShouldRetry);
        }

        [TestMethod]
        public async Task LegacyRetry_BackoffAndElapsedBudget()
        {
            const string childMarker = "COSMOS_UNIT_GAP_SESSION_CHILD";
            if (Environment.GetEnvironmentVariable(childMarker) != "1")
            {
                await SessionTokenEnvironmentTests.RunInFreshProcessAsync(
                    "Microsoft.Azure.Cosmos.Tests.SessionTokenMismatchRetryPolicyTests.LegacyRetry_BackoffAndElapsedBudget",
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        { "AZURE_COSMOS_SESSION_RETRY_INITIAL_BACKOFF", "5" },
                        { "AZURE_COSMOS_SESSION_RETRY_MAXIMUM_BACKOFF", "500" }
                    });
                return;
            }

            SessionTokenMismatchRetryPolicy policy = new SessionTokenMismatchRetryPolicy(
                waitTimeInMilliSeconds: 10000,
                sessionRetryOptions: new SessionRetryOptions { RemoteRegionPreferred = false, MaxInRegionRetryCount = 0 });
            foreach (int delay in new[] { 0, 5, 25, 125, 500, 500 })
            {
                ShouldRetryResult result = await policy.ShouldRetryAsync(SessionUnavailable(), CancellationToken.None);
                Assert.IsTrue(result.ShouldRetry);
                Assert.AreEqual(TimeSpan.FromMilliseconds(delay), result.BackoffTime);
            }

            policy = new SessionTokenMismatchRetryPolicy(waitTimeInMilliSeconds: 100);
            Assert.IsTrue((await policy.ShouldRetryAsync(SessionUnavailable(), CancellationToken.None)).ShouldRetry);
            await Task.Delay(150);
            Assert.IsFalse((await policy.ShouldRetryAsync(SessionUnavailable(), CancellationToken.None)).ShouldRetry);
            policy = new SessionTokenMismatchRetryPolicy();
            Assert.IsFalse((await policy.ShouldRetryAsync(new NotFoundException(), CancellationToken.None)).ShouldRetry);
        }

        private static NotFoundException SessionUnavailable()
        {
            return new NotFoundException("session unavailable", new RequestNameValueCollection
            {
                { WFConstants.BackendHeaders.SubStatus, "1002" }
            }, new Uri("http://localhost"));
        }
    }
}
