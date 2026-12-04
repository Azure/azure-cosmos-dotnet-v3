//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Common;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    /// <summary>
    /// B-SESSION-010: the collection-cache retry policy clears a name-based collection's session
    /// tokens on a terminal 404/1002 (the name may have been reused by a recreated collection).
    /// </summary>
    [TestClass]
    public class ClearingSessionContainerClientRetryPolicyTests
    {
        private const string CollectionFullname = "dbs/db1/colls/coll1";
        private static readonly string CollectionRid = ResourceId.NewDocumentCollectionId(42, 129).DocumentCollectionId.ToString();

        [TestMethod]
        public async Task NameBased404_1002_InnerNoRetry_ClearsTokenExactlyOnceAndReturnsInnerResult()
        {
            Mock<ISessionContainer> sessionContainer = new Mock<ISessionContainer>(MockBehavior.Strict);
            string clearedAddress = null;
            sessionContainer
                .Setup(s => s.ClearTokenByCollectionFullname(It.IsAny<string>()))
                .Callback<string>(a => clearedAddress = a);

            ShouldRetryResult innerResult = ShouldRetryResult.NoRetry();
            Mock<IDocumentClientRetryPolicy> inner = CreateInner(innerResult);
            ClearingSessionContainerClientRetryPolicy policy = new ClearingSessionContainerClientRetryPolicy(sessionContainer.Object, inner.Object);

            using DocumentServiceRequest request = CreateNameBasedRequest();
            policy.OnBeforeSendRequest(request);
            inner.Verify(i => i.OnBeforeSendRequest(request), Times.Once);

            for (int i = 0; i < 3; i++)
            {
                ShouldRetryResult result = await policy.ShouldRetryAsync(Create404_1002(), CancellationToken.None);
                Assert.AreSame(innerResult, result, "The inner policy's decision must be returned unchanged.");
            }

            sessionContainer.Verify(s => s.ClearTokenByCollectionFullname(It.IsAny<string>()), Times.Once);
            Assert.AreEqual(request.ResourceAddress, clearedAddress);
            Assert.IsTrue(request.IsNameBased);
        }

        [TestMethod]
        public async Task NameBased404_1002_InnerNoRetry_RealContainerLosesCollectionToken()
        {
            SessionContainer sessionContainer = new SessionContainer("127.0.0.1");
            sessionContainer.SetSessionToken(
                CollectionRid,
                CollectionFullname,
                new RequestNameValueCollection { { HttpConstants.HttpHeaders.SessionToken, "0:1#100" } });
            Assert.AreEqual("0:1#100", sessionContainer.GetSessionToken(CollectionFullname));

            ClearingSessionContainerClientRetryPolicy policy = new ClearingSessionContainerClientRetryPolicy(
                sessionContainer, CreateInner(ShouldRetryResult.NoRetry()).Object);
            using DocumentServiceRequest request = CreateNameBasedRequest();
            policy.OnBeforeSendRequest(request);

            await policy.ShouldRetryAsync(Create404_1002(), CancellationToken.None);

            Assert.AreEqual(string.Empty, sessionContainer.GetSessionToken(CollectionFullname));
        }

        // Negative controls: each condition (inner NoRetry, name-based, 404, 1002, OnBeforeSendRequest) is required.
        [TestMethod]
        [DataRow(true, true, 404, 1002, true, DisplayName = "inner policy retries -> no clear")]
        [DataRow(false, false, 404, 1002, true, DisplayName = "RID-based request -> no clear")]
        [DataRow(false, true, 404, 0, true, DisplayName = "404/0 -> no clear")]
        [DataRow(false, true, 404, 1003, true, DisplayName = "404/1003 -> no clear")]
        [DataRow(false, true, 410, 1002, true, DisplayName = "410/1002 -> no clear")]
        [DataRow(false, true, 404, 1002, false, DisplayName = "OnBeforeSendRequest not called -> no clear")]
        public async Task DoesNotClearTokenUnlessAllConditionsHold(
            bool innerRetries,
            bool nameBased,
            int statusCode,
            int subStatusCode,
            bool callOnBeforeSend)
        {
            Mock<ISessionContainer> sessionContainer = new Mock<ISessionContainer>(MockBehavior.Strict);
            ShouldRetryResult innerResult = innerRetries ? ShouldRetryResult.RetryAfter(TimeSpan.Zero) : ShouldRetryResult.NoRetry();
            ClearingSessionContainerClientRetryPolicy policy = new ClearingSessionContainerClientRetryPolicy(
                sessionContainer.Object, CreateInner(innerResult).Object);

            using DocumentServiceRequest request = nameBased ? CreateNameBasedRequest() : CreateRidBasedRequest();
            Assert.AreEqual(nameBased, request.IsNameBased);
            if (callOnBeforeSend)
            {
                policy.OnBeforeSendRequest(request);
            }

            DocumentClientException exception = CreateException((HttpStatusCode)statusCode, (SubStatusCodes)subStatusCode);
            ShouldRetryResult result = await policy.ShouldRetryAsync(exception, CancellationToken.None);

            Assert.AreSame(innerResult, result);
            sessionContainer.Verify(s => s.ClearTokenByCollectionFullname(It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task NonDocumentClientException_DoesNotClearToken()
        {
            Mock<ISessionContainer> sessionContainer = new Mock<ISessionContainer>(MockBehavior.Strict);
            ClearingSessionContainerClientRetryPolicy policy = new ClearingSessionContainerClientRetryPolicy(
                sessionContainer.Object, CreateInner(ShouldRetryResult.NoRetry()).Object);
            using DocumentServiceRequest request = CreateNameBasedRequest();
            policy.OnBeforeSendRequest(request);

            await policy.ShouldRetryAsync(new InvalidOperationException(), CancellationToken.None);

            sessionContainer.Verify(s => s.ClearTokenByCollectionFullname(It.IsAny<string>()), Times.Never);
        }

        private static Mock<IDocumentClientRetryPolicy> CreateInner(ShouldRetryResult result)
        {
            Mock<IDocumentClientRetryPolicy> inner = new Mock<IDocumentClientRetryPolicy>(MockBehavior.Strict);
            inner.Setup(i => i.OnBeforeSendRequest(It.IsAny<DocumentServiceRequest>()));
            inner.Setup(i => i.ShouldRetryAsync(It.IsAny<Exception>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);
            return inner;
        }

        private static DocumentServiceRequest CreateNameBasedRequest()
        {
            return DocumentServiceRequest.Create(OperationType.Read, ResourceType.Collection, CollectionFullname, AuthorizationTokenType.PrimaryMasterKey);
        }

        private static DocumentServiceRequest CreateRidBasedRequest()
        {
            return DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Collection,
                PathsHelper.GeneratePath(ResourceType.Collection, CollectionRid, false),
                AuthorizationTokenType.PrimaryMasterKey);
        }

        private static DocumentClientException Create404_1002()
        {
            return CreateException(HttpStatusCode.NotFound, SubStatusCodes.ReadSessionNotAvailable);
        }

        private static DocumentClientException CreateException(HttpStatusCode statusCode, SubStatusCodes subStatusCode)
        {
            DocumentClientException exception = new DocumentClientException(
                "test", innerException: null, new RequestNameValueCollection(), statusCode, subStatusCode);
            Assert.AreEqual(statusCode, exception.StatusCode);
            Assert.AreEqual(subStatusCode, exception.GetSubStatus());
            return exception;
        }
    }
}
