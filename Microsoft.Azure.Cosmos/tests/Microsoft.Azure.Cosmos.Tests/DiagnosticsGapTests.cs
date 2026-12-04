//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Diagnostics.Tracing;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.Handlers;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Client;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    [DoNotParallelize]
    public class DiagnosticsGapTests
    {
        private bool previousActivitySourceEnabled;

        [TestInitialize]
        public void EnableActivitySource()
        {
            AppContext.TryGetSwitch("Azure.Experimental.EnableActivitySource", out this.previousActivitySourceEnabled);
            AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);
            global::Azure.Core.ActivityExtensions.ResetFeatureSwitch();
        }

        [TestCleanup]
        public void RestoreActivitySource()
        {
            AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", this.previousActivitySourceEnabled);
            global::Azure.Core.ActivityExtensions.ResetFeatureSwitch();
        }

        [DataTestMethod]
        [DataRow(3.0, 3.0)]
        [DataRow(0.5, 1.0)]
        public void ToCosmosResponseMessageFloorsRequestChargeToTrackerTotal(double trackedCharge, double expectedCharge)
        {
            RequestChargeTracker tracker = new RequestChargeTracker();
            tracker.AddCharge(trackedCharge);
            StoreResponseNameValueCollection headers = new StoreResponseNameValueCollection();
            headers[HttpConstants.HttpHeaders.RequestCharge] = "1";
            using DocumentServiceResponse serviceResponse = new DocumentServiceResponse(null, headers, HttpStatusCode.OK);
            using RequestMessage request = new RequestMessage(HttpMethod.Get, new Uri("/dbs/db/colls/container/docs/item", UriKind.Relative));
            using ResponseMessage response = serviceResponse.ToCosmosResponseMessage(request, tracker);
            Assert.AreEqual(expectedCharge, response.Headers.RequestCharge);
        }

        [TestMethod]
        public async Task ClientReadItemRetryAfterThrottleIsCapturedInOperationTrace()
        {
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient();
            List<ClientSideRequestStatisticsTraceDatum> attemptStatistics = new List<ClientSideRequestStatisticsTraceDatum>();
            List<TimeSpan> attemptTimes = new List<TimeSpan>();
            Stopwatch stopwatch = Stopwatch.StartNew();
            Mock<IStoreModelExtension> storeModel = new Mock<IStoreModelExtension>();
            storeModel
                .Setup(model => model.ProcessMessageAsync(It.IsAny<DocumentServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns<DocumentServiceRequest, CancellationToken>((serviceRequest, cancellationToken) =>
                {
                    attemptStatistics.Add((ClientSideRequestStatisticsTraceDatum)serviceRequest.RequestContext.ClientRequestStatistics);
                    attemptTimes.Add(stopwatch.Elapsed);
                    StoreResponseNameValueCollection headers = new StoreResponseNameValueCollection();
                    HttpStatusCode statusCode = HttpStatusCode.OK;
                    if (attemptStatistics.Count == 1)
                    {
                        statusCode = (HttpStatusCode)429;
                        headers[HttpConstants.HttpHeaders.RetryAfterInMilliseconds] = "200";
                    }

                    return Task.FromResult(new DocumentServiceResponse(
                        new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"id\":\"item\",\"pk\":\"pk\"}")),
                        headers,
                        statusCode));
                });
            client.DocumentClient.StoreModel = storeModel.Object;

            ItemResponse<object> response = await client.GetContainer("database", "container")
                .ReadItemAsync<object>("item", new Cosmos.PartitionKey("pk"));

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(2, attemptStatistics.Count);
            TimeSpan retryInterval = attemptTimes[1] - attemptTimes[0];
            // Leave ample margin for coarse Windows timers while still detecting a missing backoff.
            Assert.IsTrue(retryInterval >= TimeSpan.FromMilliseconds(100), "The throttled attempt must delay the retry.");

            ITrace root = ((CosmosTraceDiagnostics)response.Diagnostics).Value;
            Assert.IsNull(root.Parent, "Diagnostics must expose the SDK-owned operation root.");
            Assert.AreEqual("ReadItemAsync", root.Name);
            Assert.IsTrue(response.Diagnostics.GetClientElapsedTime() >= retryInterval, "Operation diagnostics must include the observed retry interval.");
            Assert.AreEqual(root.Duration, response.Diagnostics.GetClientElapsedTime());
            Assert.AreEqual(root.StartTime, response.Diagnostics.GetStartTimeUtc());

            ((Cosmos.Tracing.Trace)root).SetWalkingStateRecursively();
            List<ITrace> transportTraces = Flatten(root)
                .Where(trace => trace.Name.EndsWith(" Transport Request", StringComparison.Ordinal))
                .ToList();
            Assert.AreEqual(2, transportTraces.Count, "Both the throttled and successful attempts must be in the operation trace.");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.AreSame(attemptStatistics[attempt], transportTraces[attempt].Data["Client Side Request Stats"]);
                ITrace ancestor = transportTraces[attempt];
                while (ancestor.Parent != null)
                {
                    Assert.IsTrue(ancestor.Parent.Children.Contains(ancestor), "Trace parent and child links must agree.");
                    ancestor = ancestor.Parent;
                }

                Assert.AreSame(root, ancestor, "Each attempt must belong to the SDK-owned operation root.");
            }
        }

        private static IEnumerable<ITrace> Flatten(ITrace trace)
        {
            yield return trace;
            foreach (ITrace child in trace.Children)
            {
                foreach (ITrace descendant in Flatten(child))
                {
                    yield return descendant;
                }
            }
        }

        [DataTestMethod]
        [DataRow(true, ConnectionMode.Gateway, false)]
        [DataRow(true, ConnectionMode.Direct, false)]
        [DataRow(true, ConnectionMode.Gateway, true)]
        [DataRow(true, ConnectionMode.Direct, true)]
        [DataRow(false, ConnectionMode.Gateway, false)]
        [DataRow(false, ConnectionMode.Direct, false)]
        public async Task OperationActivityGatedByDisableDistributedTracing(bool disabled, ConnectionMode mode, bool metricsEnabled)
        {
            List<Activity> activities = new List<Activity>();
            using ActivityListener listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Azure.Cosmos.Operation",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => activities.Add(activity),
            };
            ActivitySource.AddActivityListener(listener);
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(builder =>
            {
                if (mode == ConnectionMode.Gateway)
                {
                    builder.WithConnectionModeGateway();
                }

                builder.WithClientTelemetryOptions(new CosmosClientTelemetryOptions { DisableDistributedTracing = disabled, IsClientMetricsEnabled = metricsEnabled });
                builder.AddCustomHandlers(new TestHandler((request, cancellationToken) => TestHandler.ReturnSuccess()));
            });
            await client.GetContainer("database", "container").ReadItemAsync<object>("item", new Cosmos.PartitionKey("pk"));
            Assert.AreEqual(disabled ? 0 : 1, activities.Count);
            if (!disabled)
            {
                Assert.AreEqual(mode == ConnectionMode.Gateway ? ActivityKind.Internal : ActivityKind.Client, activities[0].Kind);
                Assert.AreEqual("read_item container", activities[0].DisplayName);
            }
        }

        [TestMethod]
        public async Task UnknownStabilityModeFallsBackToDatabaseAttributes()
        {
            const string variable = "OTEL_SEMCONV_STABILITY_OPT_IN";
            string previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, "bogus");
                TracesStabilityFactory.RefreshStabilityMode();
                List<Activity> activities = new List<Activity>();
                using ActivityListener listener = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == "Azure.Cosmos.Operation",
                    Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
                    ActivityStopped = activity => activities.Add(activity),
                };
                ActivitySource.AddActivityListener(listener);
                using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(builder => builder
                    .WithClientTelemetryOptions(new CosmosClientTelemetryOptions { DisableDistributedTracing = false })
                    .AddCustomHandlers(new TestHandler((request, cancellationToken) => TestHandler.ReturnSuccess())));
                await client.GetContainer("database", "container").ReadItemAsync<object>("item", new Cosmos.PartitionKey("pk"));
                Assert.AreEqual(1, activities.Count);
                Assert.AreEqual("database", activities[0].GetTagItem("db.namespace"));
                Assert.IsFalse(activities[0].TagObjects.Any(tag => tag.Key == "db.name"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
                TracesStabilityFactory.RefreshStabilityMode();
            }
        }

        [DataTestMethod]
        [DataRow(503, 1.0, 3)]
        [DataRow(200, 50.0, 2)]
        [DataRow(200, 1.0, 0)]
        public void RecordDiagnosticsSelectsEventByStatusAndThresholds(int status, double charge, int eventId)
        {
            using CapturingEventListener listener = new CapturingEventListener(CosmosDbEventSource.EventSourceName);
            using ITrace trace = Cosmos.Tracing.Trace.GetRootTrace("threshold-test");
            CosmosDbEventSource.RecordDiagnosticsForRequests(
                new CosmosThresholdOptions
                {
                    RequestChargeThreshold = 10,
                    PointOperationLatencyThreshold = TimeSpan.FromDays(1),
                    NonPointOperationLatencyThreshold = TimeSpan.FromDays(1),
                },
                Documents.OperationType.Read,
                new OpenTelemetryAttributes
                {
                    StatusCode = (HttpStatusCode)status,
                    RequestCharge = charge,
                    Diagnostics = new CosmosTraceDiagnostics(trace),
                });
            Assert.AreEqual(eventId == 0 ? 0 : 1, listener.Events.Count);
            if (eventId != 0)
            {
                Assert.AreEqual(eventId, listener.Events[0].EventId);
            }
        }

        [TestMethod]
        public void EmittedRequestEventRedactsAuthorization()
        {
            using CapturingEventListener listener = new CapturingEventListener("DocumentDBClient");
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "https://localhost/");
            request.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.Authorization, "secret-token");
            DocumentClientEventSource.Instance.Request(
                Guid.NewGuid(), Guid.NewGuid(), request.RequestUri.ToString(), "Document", request.Headers);
            Assert.AreEqual(1, listener.Events.Count);
            Assert.AreEqual(1, listener.Events[0].EventId);
            string payload = string.Join(",", listener.Events[0].Payload);
            StringAssert.Contains(payload, "REDACTED");
            Assert.IsFalse(payload.Contains("secret-token", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task FailedRequestCountMatchesDirectFailures()
        {
            Mock<IAddressResolver> addresses = new Mock<IAddressResolver>();
            addresses.Setup(resolver => resolver.ResolveAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PartitionAddressInformation(new[]
                {
                    new AddressInformation(
                        isPublic: false,
                        isPrimary: true,
                        physicalUri: "rntbd://localhost:14003/apps/00000000-0000-0000-0000-000000000001/services/00000000-0000-0000-0000-000000000002/partitions/00000000-0000-0000-0000-000000000003/replicas/1p/",
                        protocol: Protocol.Tcp),
                }));
            Mock<IServiceConfigurationReader> configuration = new Mock<IServiceConfigurationReader>();
            configuration.SetupGet(reader => reader.DefaultConsistencyLevel).Returns(Documents.ConsistencyLevel.Eventual);
            configuration.SetupGet(reader => reader.UserReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 1, MinReplicaSetSize = 1 });
            Mock<TransportClient> transport = new Mock<TransportClient>();
            int calls = 0;
            Task<StoreResponse> SendAsync()
            {
                if (++calls <= 2)
                {
                    return Task.FromException<StoreResponse>(new GoneException());
                }

                return Task.FromResult(new StoreResponse
                {
                    Status = (int)HttpStatusCode.Created,
                    Headers = new RequestNameValueCollection
                    {
                        { WFConstants.BackendHeaders.LSN, "1" },
                        { WFConstants.BackendHeaders.GlobalCommittedLSN, "1" },
                        { WFConstants.BackendHeaders.CurrentReplicaSetSize, "1" },
                        { WFConstants.BackendHeaders.CurrentWriteQuorum, "1" },
                    },
                });
            }

            transport.Setup(client => client.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns(SendAsync);
            transport.Setup(client => client.InvokeResourceOperationAsync(It.IsAny<Uri>(), It.IsAny<DocumentServiceRequest>()))
                .Returns(SendAsync);
            StoreClient store = new StoreClient(
                addresses.Object,
                Mock.Of<ISessionContainer>(),
                configuration.Object,
                Mock.Of<IAuthorizationTokenProvider>(),
                Protocol.Tcp,
                transport.Object);
            using ITrace trace = Cosmos.Tracing.Trace.GetRootTrace("CreateItem");
            ClientSideRequestStatisticsTraceDatum statistics = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, trace);
            trace.AddDatum("Client Side Request Stats", statistics);
            using DocumentServiceRequest request = DocumentServiceRequest.CreateFromName(
                Documents.OperationType.Create, "dbs/db/colls/container/docs/item",
                Documents.ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            request.RequestContext.ClientRequestStatistics = statistics;
            using DocumentServiceResponse response = await store.ProcessMessageAsync(request, CancellationToken.None);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            Assert.AreEqual(3, calls);
            Assert.AreEqual(2, new CosmosTraceDiagnostics(trace).GetFailedRequestCount());

            transport.Setup(client => client.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                .ThrowsAsync(new NotFoundException());
            transport.Setup(client => client.InvokeResourceOperationAsync(It.IsAny<Uri>(), It.IsAny<DocumentServiceRequest>()))
                .ThrowsAsync(new NotFoundException());
            using ITrace notFoundTrace = Cosmos.Tracing.Trace.GetRootTrace("ReadItem");
            ClientSideRequestStatisticsTraceDatum notFoundStatistics = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, notFoundTrace);
            notFoundTrace.AddDatum("Client Side Request Stats", notFoundStatistics);
            using DocumentServiceRequest notFoundRequest = DocumentServiceRequest.CreateFromName(
                Documents.OperationType.Read, "dbs/db/colls/container/docs/missing",
                Documents.ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            notFoundRequest.RequestContext.ClientRequestStatistics = notFoundStatistics;
            await Assert.ThrowsExceptionAsync<NotFoundException>(() => store.ProcessMessageAsync(notFoundRequest, CancellationToken.None));
            Assert.AreEqual(0, new CosmosTraceDiagnostics(notFoundTrace).GetFailedRequestCount());
        }

        private sealed class CapturingEventListener : EventListener
        {
            private readonly string sourceName;

            public CapturingEventListener(string sourceName)
            {
                this.sourceName = sourceName;
                foreach (EventSource source in EventSource.GetSources())
                {
                    this.OnEventSourceCreated(source);
                }
            }

            public List<EventWrittenEventArgs> Events { get; } = new List<EventWrittenEventArgs>();

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == this.sourceName)
                {
                    this.EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData) => this.Events.Add(eventData);
        }
    }
}