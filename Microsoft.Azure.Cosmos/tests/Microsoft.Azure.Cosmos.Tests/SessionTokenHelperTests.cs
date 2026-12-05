//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System.Collections.ObjectModel;
    using Microsoft.Azure.Cosmos.Common;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Client;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class SessionTokenHelperTests
    {
        [DataTestMethod]
        [DataRow("0:1#10,1:1#20,3:1#99", "2:1#20")]
        [DataRow("1:1#20,0:1#10,3:1#99", "2:1#20")]
        [DataRow("2:1#30,0:1#10,1:1#20,3:1#99", "2:1#30")]
        [DataRow("3:1#99", null)]
        public void SetPartitionLocalSessionToken_ExplicitCompoundToken_UsesRangeAndParents(string token, string expected)
        {
            using DocumentServiceRequest request = CreateRequest(token);
            SessionTokenHelper.SetPartitionLocalSessionToken(request, new SessionContainer("test"));
            Assert.AreEqual(expected, request.Headers[HttpConstants.HttpHeaders.SessionToken]);
            Assert.AreEqual(expected == null ? null : expected.Substring(2), request.RequestContext.SessionToken?.ConvertToString());
        }

        [DataTestMethod]
        [DataRow("0:1#10,malformed")]
        [DataRow("0:1#10,3:not-a-token")]
        public void SetPartitionLocalSessionToken_MalformedSegment_Throws(string token)
        {
            using DocumentServiceRequest request = CreateRequest(token);
            Assert.ThrowsException<BadRequestException>(() =>
                SessionTokenHelper.SetPartitionLocalSessionToken(request, new SessionContainer("test")));
        }

        private static DocumentServiceRequest CreateRequest(string token)
        {
            DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                "dbs/db/colls/c/docs/id",
                AuthorizationTokenType.PrimaryMasterKey,
                new RequestNameValueCollection { { HttpConstants.HttpHeaders.SessionToken, token } });
            request.RequestContext.ResolvedPartitionKeyRange = new PartitionKeyRange
            {
                Id = "2",
                Parents = new Collection<string> { "0", "1" }
            };
            return request;
        }
    }
}
