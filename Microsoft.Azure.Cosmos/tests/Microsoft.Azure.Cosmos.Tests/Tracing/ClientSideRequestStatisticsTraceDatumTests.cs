namespace Microsoft.Azure.Cosmos.Tests.Tracing
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class ClientSideRequestStatisticsTraceDatumTests
    {
        private static readonly HttpResponseMessage response = new HttpResponseMessage();
        private static readonly HttpRequestMessage request = new HttpRequestMessage();
        private static readonly Uri uri = new Uri("http://someUri1.com");
        private static readonly DocumentServiceRequest requestDsr = DocumentServiceRequest.Create(OperationType.Read, resourceType: ResourceType.Document, authorizationTokenType: AuthorizationTokenType.PrimaryMasterKey);
        private static readonly StoreResult storeResult = StoreResult.CreateForTesting(storeResponse: new StoreResponse()).Target;

        [DataTestMethod]
        [DataRow(HttpStatusCode.OK, null, 0)]
        [DataRow(HttpStatusCode.NoContent, "0", 0)]
        [DataRow(HttpStatusCode.NotModified, "0", 1)]
        [DataRow(HttpStatusCode.BadRequest, "0", 1)]
        [DataRow(HttpStatusCode.NotFound, null, 0)]
        [DataRow(HttpStatusCode.NotFound, "0", 0)]
        [DataRow(HttpStatusCode.NotFound, "1002", 1)]
        [DataRow(HttpStatusCode.Conflict, "0", 0)]
        [DataRow(HttpStatusCode.Conflict, "1002", 1)]
        [DataRow(HttpStatusCode.PreconditionFailed, "0", 0)]
        [DataRow(HttpStatusCode.PreconditionFailed, "1002", 1)]
        [DataRow(HttpStatusCode.TooManyRequests, "0", 1)]
        [DataRow(HttpStatusCode.ServiceUnavailable, "0", 1)]
        public void RecordHttpResponse_FailedRequestCountMatchesDirect(
            HttpStatusCode statusCode,
            string subStatusCode,
            int expectedCount)
        {
            using ITrace gatewayTrace = Trace.GetRootTrace("Gateway");
            ClientSideRequestStatisticsTraceDatum gatewayDatum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, gatewayTrace);
            gatewayTrace.AddDatum("stats", gatewayDatum);
            using HttpRequestMessage httpRequest = new HttpRequestMessage(HttpMethod.Get, uri);
            using HttpResponseMessage httpResponse = new HttpResponseMessage(statusCode);
            INameValueCollection directHeaders = new DictionaryNameValueCollection();
            if (subStatusCode != null)
            {
                httpResponse.Headers.Add(WFConstants.BackendHeaders.SubStatus, subStatusCode);
                directHeaders.Add(WFConstants.BackendHeaders.SubStatus, subStatusCode);
            }

            using ITrace directTrace = Trace.GetRootTrace("Direct");
            ClientSideRequestStatisticsTraceDatum directDatum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, directTrace);
            using DocumentServiceRequest directRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);
            using ReferenceCountedDisposable<StoreResult> directResult = StoreResult.CreateForTesting(new StoreResponse
            {
                Status = (int)statusCode,
                Headers = directHeaders,
            });
            directDatum.RecordResponse(directRequest, directResult.Target, DateTime.UtcNow, DateTime.UtcNow);
            Assert.AreEqual(expectedCount, new CosmosTraceDiagnostics(directTrace).GetFailedRequestCount(), "Direct control");

            gatewayDatum.RecordHttpResponse(httpRequest, httpResponse, ResourceType.Document, DateTime.UtcNow);
            CosmosTraceDiagnostics diagnostics = new CosmosTraceDiagnostics(gatewayTrace);
            Assert.AreEqual(expectedCount, diagnostics.GetFailedRequestCount());
            _ = diagnostics.ToString();
            Assert.AreEqual(expectedCount, diagnostics.GetFailedRequestCount(), "Reading diagnostics must not count an attempt again.");
        }

        [TestMethod]
        public void RecordHttpException_IncrementsFailedRequestCount()
        {
            using ITrace trace = Trace.GetRootTrace(nameof(RecordHttpException_IncrementsFailedRequestCount));
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
            using HttpRequestMessage httpRequest = new HttpRequestMessage(HttpMethod.Get, uri);
            datum.RecordHttpException(httpRequest, new HttpRequestException("Synthetic transport failure"), ResourceType.Document, DateTime.UtcNow);

            Assert.AreEqual(1, new CosmosTraceDiagnostics(trace).GetFailedRequestCount());
            Assert.AreEqual(1, datum.HttpResponseStatisticsList.Count);
        }

        [TestMethod]
        public void RecordHttpFailures_CountEachAttemptOnceAcrossChildTraces()
        {
            using ITrace rootTrace = Trace.GetRootTrace(nameof(RecordHttpFailures_CountEachAttemptOnceAcrossChildTraces));
            using ITrace childTrace = rootTrace.StartChild("Gateway");
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, childTrace);
            childTrace.AddDatum("stats", datum);
            CosmosTraceDiagnostics diagnostics = new CosmosTraceDiagnostics(rootTrace);
            using HttpRequestMessage httpRequest = new HttpRequestMessage(HttpMethod.Get, uri);
            using HttpResponseMessage failure = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            using HttpResponseMessage success = new HttpResponseMessage(HttpStatusCode.OK);
            HttpRequestException exception = new HttpRequestException("Synthetic transport failure");

            datum.RecordHttpResponse(httpRequest, failure, ResourceType.Document, DateTime.UtcNow);
            Assert.AreEqual(1, diagnostics.GetFailedRequestCount());
            datum.RecordHttpException(httpRequest, exception, ResourceType.Document, DateTime.UtcNow);
            Assert.AreEqual(2, diagnostics.GetFailedRequestCount());
            datum.RecordHttpResponse(httpRequest, success, ResourceType.Document, DateTime.UtcNow);
            Assert.AreEqual(2, diagnostics.GetFailedRequestCount());
            Assert.AreEqual(3, datum.HttpResponseStatisticsList.Count);
            Assert.AreSame(exception, datum.HttpResponseStatisticsList[1].Exception);
            _ = diagnostics.ToString();
            Assert.AreEqual(2, diagnostics.GetFailedRequestCount());
        }

        [TestMethod]
        [Owner("nalutripician")]
        public void RecordAddressResolutionEnd_WithUnknownIdentifier_DoesNotThrow()
        {
            // Regression for #6067: address resolution statistics are diagnostics bookkeeping only.
            // A background address refresh can outlive the attempt that started it, at which point
            // the statistics instance on the request has already been replaced and the identifier
            // recorded at start is not present on the instance seen at end. That must never fault.
            ClientSideRequestStatisticsTraceDatum datum = new (
                DateTime.UtcNow,
                Trace.GetRootTrace(nameof(RecordAddressResolutionEnd_WithUnknownIdentifier_DoesNotThrow)));

            datum.RecordAddressResolutionEnd(Guid.NewGuid().ToString());
            datum.RecordAddressResolutionEnd(null);

            Assert.AreEqual(0, datum.EndpointToAddressResolutionStatistics.Count);
        }

        /// <summary>
        /// This test is needed because different parts of the SDK use the same ClientSideRequestStatisticsTraceDatum across multiple
        /// threads. It's even possible that there are background threads referencing the same instance.
        /// </summary>
        [TestMethod]
        [Timeout(20000)]
        public async Task ConcurrentUpdateEndpointToAddressResolutionStatisticsTests()
        {
            await this.ConcurrentUpdateTestHelper<KeyValuePair<string, ClientSideRequestStatisticsTraceDatum.AddressResolutionStatistics>>(
                (clientSideRequestStatistics, cancellationToken) => this.UpdateAddressesInBackground(clientSideRequestStatistics, cancellationToken),
                (clientSideRequestStatistics) => clientSideRequestStatistics.EndpointToAddressResolutionStatistics);
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task ConcurrentUpdateHttpResponseStatisticsListTests()
        {
            await this.ConcurrentUpdateTestHelper<ClientSideRequestStatisticsTraceDatum.HttpResponseStatistics>(
                (clientSideRequestStatistics, cancellationToken) => this.UpdateHttpResponsesInBackground(clientSideRequestStatistics, cancellationToken),
                (clientSideRequestStatistics) => clientSideRequestStatistics.HttpResponseStatisticsList);
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task ConcurrentUpdateContactedReplicasDuringSerializationDoesNotThrow()
        {
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(
                DateTime.UtcNow,
                Trace.GetRootTrace(nameof(ConcurrentUpdateContactedReplicasDuringSerializationDoesNotThrow)));
            ITrace trace = Trace.GetRootTrace(nameof(ConcurrentUpdateContactedReplicasDuringSerializationDoesNotThrow));
            trace.AddDatum("stats", datum);

            // Same Direct helper StoreReader uses, so this exercises the production writer path.
            IClientSideRequestStatistics statistics = datum;

            using CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
            using ManualResetEventSlim firstReplicaAppended = new ManualResetEventSlim();
            Task backgroundTask = Task.Run(() =>
            {
                int replica = 0;
                while (!cancellationTokenSource.Token.IsCancellationRequested)
                {
                    if (replica % 64 == 0)
                    {
                        // Write-path reset (as in ConsistencyWriter) keeps the copied list small.
                        statistics.RecordContactedReplicas(Array.Empty<TransportAddressUri>());
                    }

                    statistics.AppendContactedReplica(new TransportAddressUri(new Uri($"http://storephysicaladdress{replica++}.com")));
                    firstReplicaAppended.Set();
                }
            });

            try
            {
                Assert.IsTrue(firstReplicaAppended.Wait(TimeSpan.FromSeconds(5)), "Background updater never started.");

                for (int i = 0; i < 100; i++)
                {
                    _ = new CosmosTraceDiagnostics(trace).ToString();
                }
            }
            finally
            {
                cancellationTokenSource.Cancel();
                await backgroundTask;
            }

            Assert.IsTrue(datum.ContactedReplicas.Count > 0, "Replicas appended through the Direct helper were not recorded on the datum.");
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task ConcurrentReplicaAndRegionUpdatesDuringSerializationDoNotThrow()
        {
            ITrace trace = Trace.GetRootTrace(nameof(ConcurrentReplicaAndRegionUpdatesDuringSerializationDoNotThrow));
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
            trace.AddDatum("stats", datum);
            IClientSideRequestStatistics statistics = datum;

            TransportAddressUri[] replicas = Enumerable.Range(0, 8)
                .Select(i => new TransportAddressUri(new Uri($"http://storephysicaladdress{i}.com")))
                .ToArray();

            using CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
            using ManualResetEventSlim firstPassCompleted = new ManualResetEventSlim();
            Task backgroundTask = Task.Run(() =>
            {
                for (int i = 0; !cancellationTokenSource.IsCancellationRequested; i++)
                {
                    TransportAddressUri replica = replicas[i % replicas.Length];
                    if (i % 64 == 0)
                    {
                        // Mirrors ConsistencyWriter replacing the list, and keeps it bounded.
                        statistics.RecordContactedReplicas(replicas);
                    }

                    statistics.AppendContactedReplica(replica);
                    statistics.AppendFailedReplica(replica);
                    statistics.AppendRegionContacted($"region{i % replicas.Length}", replica.Uri);
                    if (i == replicas.Length - 1)
                    {
                        // Every replica and region asserted below has now been recorded.
                        firstPassCompleted.Set();
                    }
                }
            });

            try
            {
                Assert.IsTrue(firstPassCompleted.Wait(TimeSpan.FromSeconds(5)), "Background updater never completed its first pass.");

                for (int i = 0; i < 100; i++)
                {
                    _ = new CosmosTraceDiagnostics(trace).ToString();
                    _ = TraceWriter.TraceToText(trace);
                }
            }
            finally
            {
                cancellationTokenSource.Cancel();
                await backgroundTask;
            }

            JToken stats = JObject.Parse(new CosmosTraceDiagnostics(trace).ToString())["data"]["stats"];
            Assert.IsTrue(stats["ContactedReplicas"].Any());
            Assert.AreEqual(replicas.Length, stats["FailedReplicas"].Count());
            Assert.AreEqual(replicas.Length, stats["RegionsContacted"].Count());
        }

        [TestMethod]
        public void DirectStatisticsHelpers_RecordOnDatumAndGettersReturnSnapshots()
        {
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(
                DateTime.UtcNow,
                Trace.GetRootTrace(nameof(DirectStatisticsHelpers_RecordOnDatumAndGettersReturnSnapshots)));
            IClientSideRequestStatistics statistics = datum;
            TransportAddressUri replica1 = new TransportAddressUri(new Uri("http://storephysicaladdress1.com"));
            TransportAddressUri replica2 = new TransportAddressUri(new Uri("http://storephysicaladdress2.com"));
            Uri regionEndpoint = new Uri("http://region1.com");

            Assert.IsInstanceOfType(statistics, typeof(IClientSideRequestStatisticsExtension));

            statistics.RecordContactedReplicas(new[] { replica1, replica2 });
            statistics.AppendContactedReplica(replica2);
            statistics.AppendFailedReplica(replica1);
            statistics.AppendFailedReplica(replica1);
            statistics.AppendRegionContacted("region1", regionEndpoint);
            statistics.AppendRegionContacted("region1", regionEndpoint);

            CollectionAssert.AreEqual(new[] { replica1, replica2, replica2 }, datum.ContactedReplicas);
            CollectionAssert.AreEqual(new[] { replica1 }, datum.FailedReplicas.ToList());
            CollectionAssert.AreEqual(new[] { ("region1", regionEndpoint) }, datum.RegionsContacted.ToList());

            statistics.ContactedReplicas = new List<TransportAddressUri> { replica1 };
            CollectionAssert.AreEqual(new[] { replica1 }, datum.ContactedReplicas);

            datum.ContactedReplicas.Add(replica2);
            datum.FailedReplicas.Add(replica2);
            datum.RegionsContacted.Add(("region2", regionEndpoint));
            Assert.AreEqual(1, datum.ContactedReplicas.Count);
            Assert.AreEqual(1, datum.FailedReplicas.Count);
            Assert.AreEqual(1, datum.RegionsContacted.Count);
        }

        [TestMethod]
        public void DuplicateContactedReplicasTests()
        {
            ClientSideRequestStatisticsTraceDatum clientSideRequestStatisticsTraceDatum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, Trace.GetRootTrace(nameof(DuplicateContactedReplicasTests)));
            clientSideRequestStatisticsTraceDatum.AppendContactedReplica(new TransportAddressUri(new Uri("http://storephysicaladdress1.com")));
            clientSideRequestStatisticsTraceDatum.AppendContactedReplica(new TransportAddressUri(new Uri("http://storephysicaladdress2.com")));
            clientSideRequestStatisticsTraceDatum.AppendContactedReplica(new TransportAddressUri(new Uri("http://storephysicaladdress2.com")));
            clientSideRequestStatisticsTraceDatum.AppendContactedReplica(new TransportAddressUri(new Uri("http://storephysicaladdress2.com")));
            clientSideRequestStatisticsTraceDatum.AppendContactedReplica(new TransportAddressUri(new Uri("http://storephysicaladdress2.com")));
            clientSideRequestStatisticsTraceDatum.AppendContactedReplica(new TransportAddressUri(new Uri("http://storephysicaladdress3.com")));
            ITrace trace = Trace.GetRootTrace("test");
            trace.AddDatum("stats", clientSideRequestStatisticsTraceDatum);
            string json = new CosmosTraceDiagnostics(trace).ToString();
            JObject jobject = JObject.Parse(json);
            JToken contactedReplicas = jobject["data"]["stats"]["ContactedReplicas"];
            Assert.AreEqual(3, contactedReplicas.Count());
            int count = contactedReplicas[0]["Count"].Value<int>();
            Assert.AreEqual(1, count);
            string uri = contactedReplicas[0]["Uri"].Value<string>();
            Assert.AreEqual("http://storephysicaladdress1.com/", uri);

            count = contactedReplicas[1]["Count"].Value<int>();
            Assert.AreEqual(4, count);
            uri = contactedReplicas[1]["Uri"].Value<string>();
            Assert.AreEqual("http://storephysicaladdress2.com/", uri);

            count = contactedReplicas[2]["Count"].Value<int>();
            Assert.AreEqual(1, count);
            uri = contactedReplicas[2]["Uri"].Value<string>();
            Assert.AreEqual("http://storephysicaladdress3.com/", uri);
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task ConcurrentUpdateStoreResponseStatisticsListTests()
        {
            await this.ConcurrentUpdateTestHelper<ClientSideRequestStatisticsTraceDatum.StoreResponseStatistics>(
                (clientSideRequestStatistics, cancellationToken) => this.UpdateStoreResponseStatisticsListInBackground(clientSideRequestStatistics, cancellationToken),
                (clientSideRequestStatistics) => clientSideRequestStatistics.StoreResponseStatisticsList);
        }

        [TestMethod]
        public void VerifyIClientSideRequestStatisticsNullTests()
        {
            IClientSideRequestStatistics clientSideRequestStatistics = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, Trace.GetRootTrace(nameof(VerifyIClientSideRequestStatisticsNullTests)));
            Assert.IsNotNull(clientSideRequestStatistics.ContactedReplicas);
            Assert.IsNotNull(clientSideRequestStatistics.FailedReplicas);
            Assert.IsNotNull(clientSideRequestStatistics.RegionsContacted);
        }

        [TestMethod]
        public void RecordHttpResponseEmitsDtxRequestHeaders()
        {
            using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, ClientSideRequestStatisticsTraceDatumTests.uri);
            requestMessage.Headers.Add(DistributedTransactionConstants.IsDtxRetry, new[] { "true", "false" });
            requestMessage.Headers.Add(DistributedTransactionConstants.IsDtxCrossRegionRedirect, "false");
            requestMessage.Headers.Add("x-ms-cosmos-internal-something-else", "true");

            ITrace trace = Trace.GetRootTrace(nameof(RecordHttpResponseEmitsDtxRequestHeaders));
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);

            using HttpResponseMessage responseMessage = new HttpResponseMessage();
            datum.RecordHttpResponse(requestMessage, responseMessage, ResourceType.Document, DateTime.UtcNow);

            trace.AddDatum("stats", datum);
            JToken httpResponseStat = JObject.Parse(new CosmosTraceDiagnostics(trace).ToString())
                ["data"]["stats"]["HttpResponseStats"][0];

            Assert.AreEqual("true", httpResponseStat["IsDtxRetry"].Value<string>());
            Assert.AreEqual("false", httpResponseStat["IsDtxCrossRegionRedirect"].Value<string>());
            Assert.IsNull(httpResponseStat["x-ms-cosmos-internal-something-else"]);
        }

        [TestMethod]
        public void RecordHttpResponseOmitsDtxRequestHeadersWhenAbsent()
        {
            using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, ClientSideRequestStatisticsTraceDatumTests.uri);
            requestMessage.Headers.Add("x-ms-version", "2020-07-15");

            ITrace trace = Trace.GetRootTrace(nameof(RecordHttpResponseOmitsDtxRequestHeadersWhenAbsent));
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);

            using HttpResponseMessage responseMessage = new HttpResponseMessage();
            datum.RecordHttpResponse(requestMessage, responseMessage, ResourceType.Document, DateTime.UtcNow);

            trace.AddDatum("stats", datum);
            JToken httpResponseStat = JObject.Parse(new CosmosTraceDiagnostics(trace).ToString())
                ["data"]["stats"]["HttpResponseStats"][0];

            Assert.IsNull(httpResponseStat["IsDtxRetry"]);
            Assert.IsNull(httpResponseStat["IsDtxCrossRegionRedirect"]);
        }

        [TestMethod]
        public void RecordHttpExceptionEmitsDtxRequestHeaders()
        {
            using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, ClientSideRequestStatisticsTraceDatumTests.uri);
            requestMessage.Headers.Add(DistributedTransactionConstants.IsDtxRetry, "true");

            ITrace trace = Trace.GetRootTrace(nameof(RecordHttpExceptionEmitsDtxRequestHeaders));
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);

            datum.RecordHttpException(requestMessage, new OperationCanceledException(), ResourceType.Document, DateTime.UtcNow);

            trace.AddDatum("stats", datum);
            JToken httpResponseStat = JObject.Parse(new CosmosTraceDiagnostics(trace).ToString())
                ["data"]["stats"]["HttpResponseStats"][0];

            Assert.AreEqual("true", httpResponseStat["IsDtxRetry"].Value<string>());
        }

        [TestMethod]
        public void TraceToTextEmitsDtxRequestHeaders()
        {
            using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, ClientSideRequestStatisticsTraceDatumTests.uri);
            requestMessage.Headers.Add(DistributedTransactionConstants.IsDtxRetry, "true");

            Trace trace = Trace.GetRootTrace(nameof(TraceToTextEmitsDtxRequestHeaders));
            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);

            using HttpResponseMessage responseMessage = new HttpResponseMessage();
            datum.RecordHttpResponse(requestMessage, responseMessage, ResourceType.Document, DateTime.UtcNow);

            trace.AddDatum("stats", datum);

            // TraceWriter reads trace data directly, which callers must mark as walkable first. In production
            // CosmosTraceDiagnostics does this before serializing.
            trace.SetWalkingStateRecursively();
            string[] lines = TraceWriter.TraceToText(trace).Split(Environment.NewLine);

            Assert.IsTrue(
                lines.Any(line => line.EndsWith("IsDtxRetry: true")),
                "The captured request header was not emitted.");
        }

        private async Task ConcurrentUpdateTestHelper<T>(
            Action<ClientSideRequestStatisticsTraceDatum, CancellationToken> backgroundUpdater,
            Func<ClientSideRequestStatisticsTraceDatum, IEnumerable<T>> getList)
        {
            using CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();

            ClientSideRequestStatisticsTraceDatum datum = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, Trace.GetRootTrace(nameof(ConcurrentUpdateTestHelper)));

            Task backgroundTask = Task.Run(() => backgroundUpdater(datum, cancellationTokenSource.Token));

            // Wait for the background thread to start
            for (int i = 0; i < 100; i++)
            {
                if (getList(datum).Any())
                {
                    break;
                }

                if (backgroundTask.Exception != null || backgroundTask.IsCompleted || backgroundTask.IsFaulted || backgroundTask.IsCanceled)
                {
                    Assert.Fail($"BackgroundTask stopped running. {backgroundTask.Exception}");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }

            Assert.IsTrue(getList(datum).Any(), $"BackgroundTask never started running.");

            foreach (T item in getList(datum))
            {
                Assert.IsNotNull(item);
            }

            int count = getList(datum).Count();
            using (IEnumerator<T> enumerator = getList(datum).GetEnumerator())
            {
                // Wait for the background thread to start
                for (int i = 0; i < 100; i++)
                {
                    // IEnumerator should not block items being added to the list
                    if (getList(datum).Count() != count)
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(50));
                }

                Assert.IsTrue(getList(datum).Count() > count, "Background task never updated the list.");
            }

            cancellationTokenSource.Cancel();
        }

        private void UpdateAddressesInBackground(
            ClientSideRequestStatisticsTraceDatum datum,
            CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string key = datum.RecordAddressResolutionStart(ClientSideRequestStatisticsTraceDatumTests.uri);
                datum.RecordAddressResolutionEnd(key);
            }
        }

        private void UpdateHttpResponsesInBackground(
            ClientSideRequestStatisticsTraceDatum datum,
            CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                datum.RecordHttpResponse(
                    ClientSideRequestStatisticsTraceDatumTests.request,
                    ClientSideRequestStatisticsTraceDatumTests.response,
                    Documents.ResourceType.Document,
                    DateTime.UtcNow - TimeSpan.FromSeconds(5));
            }
        }

        private void UpdateStoreResponseStatisticsListInBackground(
            ClientSideRequestStatisticsTraceDatum datum,
            CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                datum.RecordRequest(ClientSideRequestStatisticsTraceDatumTests.requestDsr);
                datum.RecordResponse(
                    ClientSideRequestStatisticsTraceDatumTests.requestDsr,
                    ClientSideRequestStatisticsTraceDatumTests.storeResult,
                    DateTime.MinValue,
                    DateTime.MaxValue);
            }
        }
    }
}