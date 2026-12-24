//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.SDK.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Uses COSMOSDB_MULTI_REGION (a multi-region Strong account) and only owned resources.
    /// Replica outcomes are injected after real Direct transport responses, not on the service.
    /// </summary>
    [TestClass]
    [TestCategory("MultiRegion")]
    [DoNotParallelize]
    public sealed class ReadBarrierQuorumLiveTests
    {
        private string connectionString;
        private string replicaTestRegion;
        private CosmosClient setupClient;
        private Cosmos.Database database;
        private Container container;

        public TestContext TestContext { get; set; }

        [TestInitialize]
        public async Task InitializeAsync()
        {
            this.connectionString = Environment.GetEnvironmentVariable("COSMOSDB_MULTI_REGION");
            Assert.IsFalse(string.IsNullOrEmpty(this.connectionString),
                "Set COSMOSDB_MULTI_REGION to a multi-region Strong-consistency account connection string.");
            this.TestContext.WriteLine(
                $"Runtime={Environment.Version}; OldBarrierHandling={BarrierRequestHelper.IsOldBarrierRequestHandlingEnabled}");
            this.setupClient = new CosmosClient(this.connectionString);
            AccountProperties account = await this.setupClient.ReadAccountAsync();
            Assert.AreEqual(Cosmos.ConsistencyLevel.Strong, account.Consistency.DefaultConsistencyLevel,
                "The live barrier fixture requires Strong account consistency.");
            Assert.IsTrue(account.ReadableRegions.Count() >= 2,
                "The live barrier fixture requires multiple readable regions.");
            this.replicaTestRegion = account.WritableRegions.First().Name;
            this.database = await this.setupClient.CreateDatabaseAsync("BarrierQuorumLive_" + Guid.NewGuid().ToString("N"));
            this.container = await this.database.CreateContainerAsync(
                new ContainerProperties("items", "/pk"), throughput: 400);
        }

        [TestCleanup]
        public async Task CleanupAsync()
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
                this.setupClient?.Dispose();
            }
        }

        [DataTestMethod]
        [DataRow(ConnectionMode.Gateway)]
        [DataRow(ConnectionMode.Direct)]
        public async Task HealthyReadUsesRequestedTransport(ConnectionMode mode)
        {
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            await this.container.CreateItemAsync(item, new Cosmos.PartitionKey(item.pk));
            int directReads = 0;
            int gatewayReads = 0;
            using HttpClient httpClient = new HttpClient(new GatewayReadObserver(() => Interlocked.Increment(ref gatewayReads)));
            using CosmosClient client = new CosmosClient(this.connectionString, new CosmosClientOptions
            {
                ConnectionMode = mode,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                HttpClientFactory = () => httpClient,
                TransportClientHandlerFactory = transport => new ResponseObserverTransport(
                    transport, (_, request, response) =>
                    {
                        if (request.OperationType == OperationType.Read && request.ResourceType == ResourceType.Document)
                        {
                            Interlocked.Increment(ref directReads);
                        }

                        return Task.FromResult(response);
                    }),
            });

            ItemResponse<ToDoActivity> result = await client.GetContainer(this.database.Id, this.container.Id)
                .ReadItemAsync<ToDoActivity>(item.id, new Cosmos.PartitionKey(item.pk));
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(item.id, result.Resource.id);
            Assert.IsTrue(mode == ConnectionMode.Direct ? directReads > 0 && gatewayReads == 0 : gatewayReads > 0 && directReads == 0,
                $"Requested {mode}; observed Direct reads={directReads}, Gateway reads={gatewayReads}.");
            this.TestContext.WriteLine($"Transport={mode}; DirectReads={directReads}; GatewayReads={gatewayReads}; Runtime={Environment.Version}");
            this.TestContext.WriteLine(result.Diagnostics.ToString());
        }

        [DataTestMethod]
        [DataRow("SSS", true)]
        [DataRow("SSL", true)]
        [DataRow("ESS", true)]
        [DataRow("SLL", false)]
        [DataRow("SLE", false)]
        [DataRow("SEE", false)]
        [DataRow("LLL", false)]
        [DataRow("LLE", false)]
        [DataRow("LEE", false)]
        [DataRow("EEE", false)]
        public async Task ReplicaOutcomesRequireCompleteProof(string outcomes, bool shouldSucceed)
        {
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            await this.container.CreateItemAsync(item, new Cosmos.PartitionKey(item.pk));
            ReplicaScenario scenario = new ReplicaScenario(item.id, outcomes);
            using CosmosClient client = this.CreateInterceptedClient(scenario);
            // Strong-consistency Gone retries have a 60-second budget; do not cancel them prematurely.
            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            Task<ItemResponse<ToDoActivity>> read = client.GetContainer(this.database.Id, this.container.Id)
                .ReadItemAsync<ToDoActivity>(item.id, new Cosmos.PartitionKey(item.pk), cancellationToken: cancellation.Token);
            try
            {
                ItemResponse<ToDoActivity> result = await read;
                Assert.IsTrue(shouldSucceed, $"The live read incorrectly succeeded for {outcomes}.");
                Assert.AreEqual(item.id, result.Resource.id);
                this.TestContext.WriteLine(result.Diagnostics.ToString());
            }
            catch (CosmosException exception)
            {
                Assert.IsFalse(shouldSucceed, exception.ToString());
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, exception.StatusCode, exception.ToString());
                SubStatusCodes expectedSubStatus = outcomes.Contains('E')
                    ? SubStatusCodes.Server_CompletingSplitExceededRetryLimit
                    : SubStatusCodes.Server_ReadBarrierFailed;
                Assert.AreEqual(expectedSubStatus, (SubStatusCodes)exception.SubStatusCode, exception.ToString());
                this.TestContext.WriteLine($"Expected failure: {(int)exception.StatusCode}/{exception.SubStatusCode}");
                this.TestContext.WriteLine(exception.Diagnostics.ToString());
            }

            Assert.IsNull(scenario.InjectionFailure, scenario.InjectionFailure);
            Assert.IsTrue(scenario.HeadResponses >= (shouldSucceed ? 2 : 3),
                "The read must actually execute the required replica barrier responses.");
            if (shouldSucceed)
            {
                Assert.AreEqual(0, scenario.PrimaryHeads, "Complete secondary proof must not need primary fallback.");
            }

            this.TestContext.WriteLine(
                $"Outcomes={outcomes}; SecondaryHeads={scenario.HeadResponses}; PrimaryFallbackHeads={scenario.PrimaryHeads}; Runtime={Environment.Version}");
        }

        [DataTestMethod]
        [DataRow(false, LateReplicaOutcome.Success)]
        [DataRow(false, LateReplicaOutcome.Splitting)]
        [DataRow(true, LateReplicaOutcome.Success)]
        [DataRow(false, LateReplicaOutcome.GoneException)]
        [DataRow(false, LateReplicaOutcome.GoneResponse)]
        public async Task PendingReplicaCannotDefeatProofButCanSupplyMissingGlobalEvidence(
            bool missingGlobalEvidence,
            LateReplicaOutcome lateOutcome)
        {
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            await this.container.CreateItemAsync(item, new Cosmos.PartitionKey(item.pk));
            ReplicaScenario scenario = new ReplicaScenario(item.id, "SSS", holdThird: true,
                missingGlobalEvidence: missingGlobalEvidence, lateOutcome: lateOutcome);
            int lateRefreshes = 0;
            TaskCompletionSource<HttpStatusCode> addressRefresh = new TaskCompletionSource<HttpStatusCode>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using HttpClient httpClient = new HttpClient(new GatewayReadObserver(() => { }, (request, response) =>
            {
                if (scenario.ReleaseThird.Task.IsCompleted &&
                    request.RequestUri.AbsolutePath.TrimEnd('/').EndsWith("/addresses", StringComparison.Ordinal) &&
                    request.Headers.TryGetValues(HttpConstants.HttpHeaders.ForceRefresh, out IEnumerable<string> values) &&
                    values.Any(value => string.Equals(value, bool.TrueString, StringComparison.OrdinalIgnoreCase)))
                {
                    Interlocked.Increment(ref lateRefreshes);
                    addressRefresh.TrySetResult(response.StatusCode);
                }
            }));
            using CosmosClient client = this.CreateInterceptedClient(scenario, httpClient);
            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<ItemResponse<ToDoActivity>> read = client.GetContainer(this.database.Id, this.container.Id)
                .ReadItemAsync<ToDoActivity>(item.id, new Cosmos.PartitionKey(item.pk), cancellationToken: cancellation.Token);
            try
            {
                await scenario.ThirdHeld.Task.WaitAsync(TimeSpan.FromSeconds(15));
                if (missingGlobalEvidence)
                {
                    Assert.IsFalse(read.IsCompleted, "Local quorum alone must not satisfy the global target.");
                    scenario.ReleaseThird.TrySetResult(true);
                }

                ItemResponse<ToDoActivity> result = await read.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.AreEqual(item.id, result.Resource.id);
                if (!missingGlobalEvidence)
                {
                    Assert.IsFalse(scenario.ReleaseThird.Task.IsCompleted, "Success must precede the redundant reply.");
                }

                this.TestContext.WriteLine(result.Diagnostics.ToString());
            }
            finally
            {
                scenario.ReleaseThird.TrySetResult(true);
                if (!read.IsCompleted)
                {
                    cancellation.Cancel();
                    await read.ContinueWith(completed =>
                    {
                        if (completed.IsFaulted)
                        {
                            this.TestContext.WriteLine($"Cleanup observed read failure: {completed.Exception}");
                        }
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }

            await scenario.ThirdDisposed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.IsNull(scenario.InjectionFailure, scenario.InjectionFailure);
            Assert.AreEqual(1, scenario.ThirdDisposals);
            if (lateOutcome == LateReplicaOutcome.Splitting)
            {
                await scenario.ThirdRequestDisposed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.AreEqual(1, scenario.ThirdRequestDisposals, "The SDK must dispose the retained replica request.");
            }

            Assert.AreEqual(0, scenario.PrimaryHeads);
            if (lateOutcome == LateReplicaOutcome.GoneException || lateOutcome == LateReplicaOutcome.GoneResponse)
            {
                Assert.AreEqual(HttpStatusCode.OK, await addressRefresh.Task.WaitAsync(TimeSpan.FromSeconds(15)),
                    "A late Gone must still complete a real, forced address refresh after the read has succeeded.");
                Assert.AreEqual(1, Volatile.Read(ref lateRefreshes));
            }

            this.TestContext.WriteLine(
                $"MissingGlobal={missingGlobalEvidence}; LateOutcome={lateOutcome}; Heads={scenario.HeadResponses}; ThirdDisposals={scenario.ThirdDisposals}; ThirdRequestDisposals={scenario.ThirdRequestDisposals}; LateRefreshes={lateRefreshes}; Runtime={Environment.Version}");
        }

        [TestMethod]
        public async Task BoundedStalenessReadCompletesOnSecondRoundWithRedundantReplyPending()
        {
            ToDoActivity item = ToDoActivity.CreateRandomToDoActivity();
            Cosmos.PartitionKey partitionKey = new Cosmos.PartitionKey(item.pk);
            await this.container.CreateItemAsync(item, partitionKey);
            Dictionary<Uri, (int index, int calls)> replicas = new Dictionary<Uri, (int index, int calls)>();
            TaskCompletionSource<bool> thirdHeld = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> releaseThird = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> thirdDisposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int itemReads = 0;
            int primaryHeads = 0;
            long targetLsn = -1;
            async Task<StoreResponse> ObserveAsync(Uri address, DocumentServiceRequest request, StoreResponse response)
            {
                if (request.OperationType == OperationType.Read && request.ResourceAddress?.Contains(item.id) == true)
                {
                    int readIndex = Interlocked.Increment(ref itemReads);
                    Interlocked.CompareExchange(ref targetLsn, response.LSN, -1);
                    response.Headers.Set(WFConstants.BackendHeaders.LocalLSN,
                        (readIndex == 1 ? targetLsn : targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                    response.Headers.Set(WFConstants.BackendHeaders.ItemLSN, targetLsn.ToString(CultureInfo.InvariantCulture));
                }
                else if (request.OperationType == OperationType.Head)
                {
                    if (address.AbsolutePath.TrimEnd('/').EndsWith("p", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref primaryHeads);
                        return response;
                    }

                    (int index, int calls) replica;
                    lock (replicas)
                    {
                        replica = replicas.TryGetValue(address, out var previous)
                            ? (previous.index, previous.calls + 1) : (replicas.Count, 1);
                        replicas[address] = replica;
                    }

                    bool qualifies = replica.index == 0 || (replica.index == 1 && replica.calls > 1);
                    response.Headers.Set(WFConstants.BackendHeaders.LocalLSN,
                        (qualifies ? targetLsn : targetLsn - 1).ToString(CultureInfo.InvariantCulture));
                    if (replica.calls == 2 && replica.index == 2)
                    {
                        response.ResponseBody = new DisposalObserver(response.ResponseBody ?? Stream.Null, () => thirdDisposed.TrySetResult(true));
                        thirdHeld.TrySetResult(true);
                        await releaseThird.Task;
                    }
                }

                return response;
            }

            using CosmosClient client = new CosmosClient(this.connectionString, new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = Cosmos.ConsistencyLevel.BoundedStaleness,
                ApplicationPreferredRegions = new[] { this.replicaTestRegion },
                TransportClientHandlerFactory = transport => new ResponseObserverTransport(transport, ObserveAsync),
            });
            client.DocumentClient.ConnectionPolicy.EnableReadRequestsFallback = false;
            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<ItemResponse<ToDoActivity>> read = client.GetContainer(this.database.Id, this.container.Id)
                .ReadItemAsync<ToDoActivity>(item.id, partitionKey, cancellationToken: cancellation.Token);
            try
            {
                await thirdHeld.Task.WaitAsync(TimeSpan.FromSeconds(15));
                ItemResponse<ToDoActivity> result = await read.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.AreEqual(item.id, result.Resource.id);
                Assert.IsTrue(targetLsn > 0);
                Assert.AreEqual(0, primaryHeads);
                lock (replicas)
                {
                    CollectionAssert.AreEqual(new[] { 2, 2, 2 }, replicas.Values.Select(replica => replica.calls).ToArray());
                }
            }
            finally
            {
                releaseThird.TrySetResult(true);
                if (!read.IsCompleted)
                {
                    cancellation.Cancel();
                }
            }

            await thirdDisposed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }

        public enum LateReplicaOutcome
        {
            Success,
            Splitting,
            GoneException,
            GoneResponse,
        }

        private CosmosClient CreateInterceptedClient(ReplicaScenario scenario, HttpClient httpClient = null)
        {
            CosmosClientOptions options = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Direct,
                ConsistencyLevel = Cosmos.ConsistencyLevel.Strong,
                ApplicationPreferredRegions = new[] { this.replicaTestRegion },
                RequestTimeout = TimeSpan.FromSeconds(5),
                TransportClientHandlerFactory = transport => new ResponseObserverTransport(transport, scenario.ObserveAsync),
            };
            if (httpClient != null)
            {
                options.HttpClientFactory = () => httpClient;
            }

            CosmosClient client = new CosmosClient(this.connectionString, options);
            // Isolate replica proof from native and outer cross-region retries.
            client.DocumentClient.ConnectionPolicy.EnableReadRequestsFallback = false;
            return client;
        }

        private sealed class ReplicaScenario
        {
            private readonly string itemId;
            private readonly string outcomes;
            private readonly bool holdThird;
            private readonly bool missingGlobalEvidence;
            private readonly LateReplicaOutcome lateOutcome;
            private readonly Dictionary<Uri, int> replicas = new Dictionary<Uri, int>();
            private readonly TaskCompletionSource<bool> firstError = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private long target = -1;
            private int headResponses;
            private int primaryHeads;
            private int thirdDisposals;
            private int thirdRequestDisposals;
            private string injectionFailure;

            public ReplicaScenario(string itemId, string outcomes, bool holdThird = false,
                bool missingGlobalEvidence = false, LateReplicaOutcome lateOutcome = LateReplicaOutcome.Success)
            {
                this.itemId = itemId;
                this.outcomes = outcomes;
                this.holdThird = holdThird;
                this.missingGlobalEvidence = missingGlobalEvidence;
                this.lateOutcome = lateOutcome;
            }

            public TaskCompletionSource<bool> ThirdHeld { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ReleaseThird { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ThirdDisposed { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ThirdRequestDisposed { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public int HeadResponses => Volatile.Read(ref this.headResponses);

            public int PrimaryHeads => Volatile.Read(ref this.primaryHeads);

            public int ThirdDisposals => Volatile.Read(ref this.thirdDisposals);

            public int ThirdRequestDisposals => Volatile.Read(ref this.thirdRequestDisposals);

            public string InjectionFailure => Volatile.Read(ref this.injectionFailure);

            public async Task<StoreResponse> ObserveAsync(Uri address, DocumentServiceRequest request, StoreResponse response)
            {
                if (request.OperationType == OperationType.Read && request.ResourceAddress?.Contains(this.itemId) == true)
                {
                    Interlocked.CompareExchange(ref this.target, response.LSN, -1);
                    this.EnsureInjectableResponse(this.target > 0, response, "A real committed item LSN is required.");
                    SetProgress(response, this.target, this.target - 1);
                    response.Headers.Set(WFConstants.BackendHeaders.ItemLSN, this.target.ToString(CultureInfo.InvariantCulture));
                    response.Headers.Set(WFConstants.BackendHeaders.NumberOfReadRegions, "2");
                }
                else if (request.OperationType == OperationType.Head)
                {
                    if (address.AbsolutePath.TrimEnd('/').EndsWith("p", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref this.primaryHeads);
                        // The existing Strong-read fallback may include primary after secondary convergence fails.
                        SetProgress(response, this.target - 1, this.target - 1);
                        return response;
                    }

                    Interlocked.Increment(ref this.headResponses);
                    int replica;
                    lock (this.replicas)
                    {
                        if (!this.replicas.TryGetValue(address, out replica))
                        {
                            replica = this.replicas.Count;
                            this.replicas.Add(address, replica);
                        }
                    }
                    this.EnsureInjectableResponse(replica < 3, response,
                        "This scenario requires a stable, three-secondary replica set.");
                    char outcome = this.outcomes[replica];
                    SetProgress(response, outcome == 'L' ? this.target - 1 : this.target,
                        this.missingGlobalEvidence && replica != 2 ? this.target - 1 : this.target);
                    if (this.holdThird && replica == 2)
                    {
                        if (this.lateOutcome == LateReplicaOutcome.Splitting)
                        {
                            this.EnsureInjectableResponse(request.Body == null, response, "The HEAD request must not already own a body.");
                            // Fatal replies do not refresh addresses; ordinary Gone HEADs must stay bodyless for cloning.
                            request.Body = new DisposalObserver(Stream.Null, () =>
                            {
                                Interlocked.Increment(ref this.thirdRequestDisposals);
                                this.ThirdRequestDisposed.TrySetResult(true);
                            });
                        }

                        response.ResponseBody = new DisposalObserver(response.ResponseBody ?? Stream.Null, () =>
                        {
                            Interlocked.Increment(ref this.thirdDisposals);
                            this.ThirdDisposed.TrySetResult(true);
                        });
                        this.ThirdHeld.TrySetResult(true);
                        await this.ReleaseThird.Task;
                        if (this.lateOutcome == LateReplicaOutcome.Splitting)
                        {
                            response.ResponseBody.Dispose();
                            throw new PartitionKeyRangeIsSplittingException();
                        }

                        if (this.lateOutcome == LateReplicaOutcome.GoneException)
                        {
                            response.ResponseBody.Dispose();
                            throw new GoneException();
                        }

                        if (this.lateOutcome == LateReplicaOutcome.GoneResponse)
                        {
                            response.Status = (int)HttpStatusCode.Gone;
                            response.Headers.Set(WFConstants.BackendHeaders.SubStatus,
                                ((int)SubStatusCodes.Unknown).ToString(CultureInfo.InvariantCulture));
                        }
                    }

                    if (outcome == 'E')
                    {
                        response.ResponseBody?.Dispose();
                        this.firstError.TrySetResult(true);
                        throw new PartitionKeyRangeIsSplittingException();
                    }

                    if (this.outcomes[0] == 'E')
                    {
                        await this.firstError.Task;
                    }
                }

                return response;
            }

            private void EnsureInjectableResponse(bool valid, StoreResponse response, string message)
            {
                if (!valid)
                {
                    Interlocked.CompareExchange(ref this.injectionFailure, message, null);
                    response.ResponseBody?.Dispose();
                    throw new InvalidOperationException(message);
                }
            }

            private static void SetProgress(StoreResponse response, long lsn, long globalCommittedLsn)
            {
                response.Headers.Set(WFConstants.BackendHeaders.LSN, lsn.ToString(CultureInfo.InvariantCulture));
                response.Headers.Set(WFConstants.BackendHeaders.LocalLSN, lsn.ToString(CultureInfo.InvariantCulture));
                response.Headers.Set(WFConstants.BackendHeaders.GlobalCommittedLSN, globalCommittedLsn.ToString(CultureInfo.InvariantCulture));
            }
        }

        private sealed class ResponseObserverTransport : TransportClient
        {
            private readonly TransportClient inner;
            private readonly Func<Uri, DocumentServiceRequest, StoreResponse, Task<StoreResponse>> observe;

            public ResponseObserverTransport(TransportClient inner,
                Func<Uri, DocumentServiceRequest, StoreResponse, Task<StoreResponse>> observe)
            {
                this.inner = inner;
                this.observe = observe;
            }

            public override void Dispose() => this.inner.Dispose();

            internal override async Task<StoreResponse> InvokeStoreAsync(
                Uri physicalAddress, ResourceOperation resourceOperation, DocumentServiceRequest request)
            {
                StoreResponse response = await this.inner.InvokeStoreAsync(physicalAddress, resourceOperation, request);
                return await this.observe(physicalAddress, request, response);
            }
        }

        private sealed class GatewayReadObserver : DelegatingHandler
        {
            private readonly Action observe;
            private readonly Action<HttpRequestMessage, HttpResponseMessage> observeResponse;

            public GatewayReadObserver(Action observe, Action<HttpRequestMessage, HttpResponseMessage> observeResponse = null)
                : base(new HttpClientHandler())
            {
                this.observe = observe;
                this.observeResponse = observeResponse;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.Contains("/docs/"))
                {
                    this.observe();
                }

                HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
                this.observeResponse?.Invoke(request, response);
                return response;
            }
        }

        private sealed class DisposalObserver : Stream
        {
            private readonly Stream inner;
            private readonly Action dispose;

            public DisposalObserver(Stream inner, Action dispose)
            {
                this.inner = inner;
                this.dispose = dispose;
            }

            public override bool CanRead => this.inner.CanRead;
            public override bool CanSeek => this.inner.CanSeek;
            public override bool CanWrite => this.inner.CanWrite;
            public override long Length => this.inner.Length;
            public override long Position { get => this.inner.Position; set => this.inner.Position = value; }
            public override void Flush() => this.inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => this.inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => this.inner.Seek(offset, origin);
            public override void SetLength(long value) => this.inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count) => this.inner.Write(buffer, offset, count);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    this.inner.Dispose();
                    this.dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}