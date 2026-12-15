//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.EmulatorTests.Query
{
    using System;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Cosmos.Tracing.TraceData;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    [DoNotParallelize]
    public sealed class QueryRoutingDiagnosticsTests
    {
        [TestMethod]
        public void KnownServiceIssueOptInSelectsOnlyAffectedCases()
        {
            const string variable = "AZURE_COSMOS_QUERY_ROUTING_RUN_KNOWN_SVC_ISSUE";
            string original = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, "false");
                Assert.IsTrue(QueryRoutingLiveTests.GetCases().Any(row => (int)row[2] == 0));

                Environment.SetEnvironmentVariable(variable, "true");
                CollectionAssert.AreEquivalent(
                    new[] { "V2_EPK_OFF/HPK/2/False", "V2_EPK_ON/HPK/2/False", "V2_EPK_OFF/HPK/2/True" },
                    QueryRoutingLiveTests.GetCases().Select(row => string.Join("/", row)).ToArray());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, original);
            }
        }

        [TestMethod]
        public void ActivityIdsComeFromNestedTraceDataWithoutSerializingDiagnostics()
        {
            Guid pointActivityId = Guid.NewGuid();
            Guid storeActivityId = Guid.NewGuid();
            Guid httpActivityId = Guid.NewGuid();
            using ITrace root = Trace.GetRootTrace("Query");
            using ITrace child = root.StartChild("Transport");
            using ITrace grandchild = child.StartChild("Response");
            root.AddDatum("Unrenderable diagnostics", new UnrenderableTraceDatum());
            foreach (string activityId in new[] { pointActivityId.ToString("B").ToUpperInvariant(), pointActivityId.ToString(), "not-a-guid", null })
            {
                child.AddDatum($"Point {activityId}", new PointOperationStatisticsTraceDatum(
                    activityId: activityId,
                    statusCode: HttpStatusCode.OK,
                    subStatusCode: SubStatusCodes.Unknown,
                    responseTimeUtc: DateTime.UtcNow,
                    requestCharge: 1,
                    errorMessage: null,
                    method: HttpMethod.Post,
                    requestUri: "https://localhost/",
                    requestSessionToken: null,
                    responseSessionToken: null,
                    beLatencyInMs: null));
            }

            ClientSideRequestStatisticsTraceDatum statistics = new ClientSideRequestStatisticsTraceDatum(DateTime.UtcNow, grandchild);
            grandchild.AddDatum("Client statistics", statistics);
            StoreResponse storeResponse = new StoreResponse
            {
                Status = (int)HttpStatusCode.OK,
                Headers = new RequestNameValueCollection(),
            };
            storeResponse.Headers.Set(HttpConstants.HttpHeaders.ActivityId, storeActivityId.ToString());
            using ReferenceCountedDisposable<StoreResult> storeResult = StoreResult.CreateStoreResult(
                storeResponse, responseException: null, requiresValidLsn: false, useLocalLSNBasedHeaders: false, replicaHealthStatuses: null);
            using DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Query, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            statistics.RecordResponse(request, storeResult.Target, DateTime.UtcNow, DateTime.UtcNow);
            statistics.RecordResponse(request, storeResult: null, DateTime.UtcNow, DateTime.UtcNow);
            using HttpRequestMessage httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://localhost/");
            using HttpResponseMessage httpResponse = new HttpResponseMessage(HttpStatusCode.OK);
            httpResponse.Headers.Add(HttpConstants.HttpHeaders.ActivityId, httpActivityId.ToString());
            statistics.RecordHttpResponse(httpRequest, httpResponse, ResourceType.Document, DateTime.UtcNow);

            CollectionAssert.AreEquivalent(
                new[] { pointActivityId.ToString(), storeActivityId.ToString(), httpActivityId.ToString() },
                QueryRoutingTestSupport.GetActivityIds(root).ToArray());
        }

        private sealed class UnrenderableTraceDatum : TraceDatum
        {
            internal override void Accept(ITraceDatumVisitor traceDatumVisitor)
            {
                throw new InvalidOperationException("ActivityId extraction must not serialize diagnostics.");
            }
        }
    }
}
