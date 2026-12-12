//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.ChangeFeed
{
    using System;
    using Microsoft.Azure.Cosmos.ChangeFeed;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class ChangeFeedRequestContractTests
    {
        [TestMethod]
        public void FullFidelitySetsGatewayAndWireFormatWhileIncrementalDoesNot()
        {
            using RequestMessage fullFidelity = new RequestMessage();
            ChangeFeedMode.AllVersionsAndDeletes.Accept(fullFidelity);

            Assert.IsTrue(fullFidelity.UseGatewayMode);
            Assert.AreEqual(HttpConstants.A_IMHeaderValues.FullFidelityFeed, fullFidelity.Headers[HttpConstants.HttpHeaders.A_IM]);
            Assert.AreEqual(Constants.ChangeFeedWireFormatVersions.SeparateMetadataWithCrts, fullFidelity.Headers[HttpConstants.HttpHeaders.ChangeFeedWireFormatVersion]);

            using RequestMessage incremental = new RequestMessage();
            ChangeFeedMode.Incremental.Accept(incremental);

            Assert.IsNull(incremental.UseGatewayMode);
            Assert.AreEqual(HttpConstants.A_IMHeaderValues.IncrementalFeed, incremental.Headers[HttpConstants.HttpHeaders.A_IM]);
            Assert.IsNull(incremental.Headers[HttpConstants.HttpHeaders.ChangeFeedWireFormatVersion]);
        }

        [TestMethod]
        public void StartFromTimeUsesSecondPrecisionAndBeginningOmitsTime()
        {
            using RequestMessage timed = new RequestMessage();
            ChangeFeedStartFrom.Time(new DateTime(2024, 1, 1, 10, 0, 0, 999, DateTimeKind.Utc))
                .Accept(new ChangeFeedStartFromRequestOptionPopulator(timed));
            Assert.AreEqual("Mon, 01 Jan 2024 10:00:00 GMT", timed.Headers[HttpConstants.HttpHeaders.IfModifiedSince]);

            using RequestMessage minimum = new RequestMessage();
            ChangeFeedStartFrom.Time(DateTime.MinValue.ToUniversalTime())
                .Accept(new ChangeFeedStartFromRequestOptionPopulator(minimum));
            Assert.IsNull(minimum.Headers[HttpConstants.HttpHeaders.IfModifiedSince]);

            using RequestMessage beginning = new RequestMessage();
            ChangeFeedStartFrom.Beginning().Accept(new ChangeFeedStartFromRequestOptionPopulator(beginning));
            Assert.IsNull(beginning.Headers[HttpConstants.HttpHeaders.IfModifiedSince]);
        }
    }
}
