//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Test
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Collections.Specialized;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Common;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Client;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    /// <summary>
    /// Asserts the x-ms-session-token header that Direct mode hands to the TransportClient,
    /// and the replica fan-out ConsistencyReader picks for each read consistency strategy.
    /// </summary>
    [TestClass]
    public class DirectSessionTokenWireTests
    {
        private const string CollectionFullname = "dbs/db1/colls/coll1";
        private static readonly string CollectionRid = ResourceId.NewDocumentCollectionId(42, 129).DocumentCollectionId.ToString();

        private static readonly AddressInformation[] Replicas = new AddressInformation[]
        {
            new AddressInformation("rntbd://replica1/p/", isPrimary: true, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
            new AddressInformation("rntbd://replica2/s/", isPrimary: false, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
            new AddressInformation("rntbd://replica3/s/", isPrimary: false, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
            new AddressInformation("rntbd://replica4/s/", isPrimary: false, protocol: Protocol.Tcp, isPublic: true, isAuxiliary: false),
        };

        // B-SESSION-004: after a split, a Direct Session read to child range '1' with no cached token
        // for '1' must carry the parent-derived token, relabelled with the child range id.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task DirectSessionRead_ChildRangeAfterSplit_SendsParentDerivedToken()
        {
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100");
            Harness harness = new Harness(ConsistencyLevel.Session, rangeId: "1", parents: new[] { "0" });

            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            await harness.CreateReader(sessionContainer).ReadAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false, false);

            Assert.AreEqual(1, harness.Sent.Count);
            Assert.AreEqual("1:1#100", harness.Sent[0].SessionToken);
            Assert.AreEqual(100, request.RequestContext.SessionToken.LSN);
        }

        // Negative control for B-SESSION-004: the parent lineage is the only source of the token.
        // Without Parents, the same container and child range produce no session token on the wire.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task DirectSessionRead_ChildRangeWithoutParents_SendsNoSessionToken()
        {
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100");
            Harness harness = new Harness(ConsistencyLevel.Session, rangeId: "1", parents: null);

            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            await harness.CreateReader(sessionContainer).ReadAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false, false);

            Assert.AreEqual(1, harness.Sent.Count);
            Assert.IsNull(harness.Sent[0].SessionToken);
            Assert.IsNull(request.RequestContext.SessionToken);
        }

        // B-SESSION-004 (merge): a child with two parents gets the merge of both parents' tokens.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public async Task DirectSessionRead_ChildRangeAfterMerge_SendsMergedParentToken()
        {
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100", "1:1#120", "3:1#999");
            Harness harness = new Harness(ConsistencyLevel.Session, rangeId: "2", parents: new[] { "0", "1" });

            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            await harness.CreateReader(sessionContainer).ReadAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false, false);

            Assert.AreEqual(1, harness.Sent.Count);
            Assert.AreEqual("2:1#120", harness.Sent[0].SessionToken, "Merge of parents 0 and 1 only; unrelated range 3 must not leak in.");
        }

        // B-SESSION-006 (a)-(c): ConsistencyWriter's session header decision on the wire.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow(false, (int)OperationType.Create, (int)ConsistencyLevel.Session, null, DisplayName = "(a) single-master Create, Session account -> no token")]
        [DataRow(false, (int)OperationType.Upsert, (int)ConsistencyLevel.Session, null, DisplayName = "(a) single-master Upsert, Session account -> no token")]
        [DataRow(false, (int)OperationType.Batch, (int)ConsistencyLevel.Session, "0:1#100", DisplayName = "(b) single-master Batch, Session account -> partition-local token")]
        [DataRow(true, (int)OperationType.Create, (int)ConsistencyLevel.Session, "0:1#100", DisplayName = "(c) multi-write Create, Session account -> partition-local token")]
        [DataRow(true, (int)OperationType.Batch, (int)ConsistencyLevel.Session, "0:1#100", DisplayName = "(c) multi-write Batch, Session account -> partition-local token")]
        [DataRow(true, (int)OperationType.Create, (int)ConsistencyLevel.Eventual, null, DisplayName = "multi-write Create, Eventual account -> no token")]
        [DataRow(false, (int)OperationType.Batch, (int)ConsistencyLevel.Eventual, null, DisplayName = "single-master Batch, Eventual account -> no token")]
        public async Task DirectWrite_SessionTokenHeaderMatrix(
            bool useMultipleWriteLocations,
            int operationTypeValue,
            int accountConsistencyValue,
            string expectedWireToken)
        {
            OperationType operationType = (OperationType)operationTypeValue;
            ConsistencyLevel accountConsistency = (ConsistencyLevel)accountConsistencyValue;
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100");
            Harness harness = new Harness(accountConsistency, rangeId: "0", parents: null);

            using DocumentServiceRequest request = CreateRequest(operationType);
            ConsistencyWriter writer = harness.CreateWriter(sessionContainer, useMultipleWriteLocations);
            await writer.WriteAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false);

            Assert.AreEqual(1, harness.Sent.Count);
            Assert.AreEqual(expectedWireToken, harness.Sent[0].SessionToken);
        }

        // B-SESSION-006 (a)/(c) with a caller-supplied header: single-master writes strip it,
        // multi-write writes send only the partition-local component.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow(false, null, DisplayName = "single-master Create strips a caller-supplied token")]
        [DataRow(true, "0:1#50", DisplayName = "multi-write Create sends the caller's token for the resolved range only")]
        public async Task DirectWrite_CallerSuppliedSessionToken(bool useMultipleWriteLocations, string expectedWireToken)
        {
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100");
            Harness harness = new Harness(ConsistencyLevel.Session, rangeId: "0", parents: null);

            using DocumentServiceRequest request = CreateRequest(OperationType.Create);
            request.Headers[HttpConstants.HttpHeaders.SessionToken] = "0:1#50,1:1#70";
            await harness.CreateWriter(sessionContainer, useMultipleWriteLocations)
                .WriteAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false);

            Assert.AreEqual(1, harness.Sent.Count);
            Assert.AreEqual(expectedWireToken, harness.Sent[0].SessionToken);
            Assert.AreEqual("0:1#50,1:1#70", request.Headers[HttpConstants.HttpHeaders.SessionToken], "WriteAsync restores the caller's original header.");
        }

        // B-SESSION-006 (d)/(e) and B-SESSION-009 (ConsistencyReader): the read mode chosen per account
        // consistency drives both the session header and the number of replicas contacted.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow((int)ConsistencyLevel.Session, "0:1#100", 1, DisplayName = "(e) Session read -> partition-local token, single replica")]
        [DataRow((int)ConsistencyLevel.Eventual, null, 1, DisplayName = "Eventual read -> no token, single replica")]
        [DataRow((int)ConsistencyLevel.ConsistentPrefix, null, 1, DisplayName = "ConsistentPrefix read -> no token, single replica")]
        [DataRow((int)ConsistencyLevel.BoundedStaleness, null, 2, DisplayName = "(d) BoundedStaleness read -> no token, quorum of 2")]
        [DataRow((int)ConsistencyLevel.Strong, null, 2, DisplayName = "(d) Strong read -> no token, quorum of 2")]
        public async Task DirectRead_SessionTokenAndReplicaFanOutByAccountConsistency(
            int accountConsistencyValue,
            string expectedWireToken,
            int expectedReplicaReads)
        {
            ConsistencyLevel accountConsistency = (ConsistencyLevel)accountConsistencyValue;
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100");
            Harness harness = new Harness(accountConsistency, rangeId: "0", parents: null);

            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            request.Headers[HttpConstants.HttpHeaders.SessionToken] = "0:1#100";
            await harness.CreateReader(sessionContainer).ReadAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false, false);

            Assert.AreEqual(expectedReplicaReads, harness.Sent.Count);
            Assert.AreEqual(expectedReplicaReads, harness.Sent.Select(s => s.Uri).Distinct().Count(), "Each read in a quorum hits a distinct replica.");
            foreach (SentRequest sent in harness.Sent)
            {
                Assert.AreEqual(expectedWireToken, sent.SessionToken);
            }
        }

        // B-SESSION-009 (ConsistencyReader): an explicit ReadConsistencyStrategy overrides the account default.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow((int)ConsistencyLevel.Strong, (int)ReadConsistencyStrategy.Session, "0:1#100", 1, DisplayName = "Strong account, Session strategy -> token, single replica")]
        [DataRow((int)ConsistencyLevel.Strong, (int)ReadConsistencyStrategy.Eventual, null, 1, DisplayName = "Strong account, Eventual strategy -> no token, single replica")]
        [DataRow((int)ConsistencyLevel.Session, (int)ReadConsistencyStrategy.LatestCommitted, null, 2, DisplayName = "Session account, LatestCommitted -> quorum")]
        [DataRow((int)ConsistencyLevel.Session, (int)ReadConsistencyStrategy.LastCommittedSingleWriteRegion, null, 2, DisplayName = "Session account, LastCommittedSingleWriteRegion -> quorum")]
        [DataRow((int)ConsistencyLevel.Strong, (int)ReadConsistencyStrategy.GlobalStrong, null, 2, DisplayName = "Strong account, GlobalStrong -> quorum")]
        public async Task DirectRead_ExplicitReadConsistencyStrategySelectsReadMode(
            int accountConsistencyValue,
            int strategyValue,
            string expectedWireToken,
            int expectedReplicaReads)
        {
            ConsistencyLevel accountConsistency = (ConsistencyLevel)accountConsistencyValue;
            ReadConsistencyStrategy strategy = (ReadConsistencyStrategy)strategyValue;
            SessionContainer sessionContainer = CreateSessionContainer("0:1#100");
            Harness harness = new Harness(accountConsistency, rangeId: "0", parents: null);

            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            request.RequestContext.ReadConsistencyStrategy = strategy;
            await harness.CreateReader(sessionContainer).ReadAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false, false);

            Assert.AreEqual(expectedReplicaReads, harness.Sent.Count);
            foreach (SentRequest sent in harness.Sent)
            {
                Assert.AreEqual(expectedWireToken, sent.SessionToken);
            }
        }

        // B-SESSION-009: GlobalStrong on a non-Strong account is rejected before any replica is contacted.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow((int)ConsistencyLevel.Session)]
        [DataRow((int)ConsistencyLevel.BoundedStaleness)]
        [DataRow((int)ConsistencyLevel.Eventual)]
        [DataRow((int)ConsistencyLevel.ConsistentPrefix)]
        public async Task DirectRead_GlobalStrongOnNonStrongAccount_ThrowsBadRequestWithoutTransportCall(int accountConsistencyValue)
        {
            ConsistencyLevel accountConsistency = (ConsistencyLevel)accountConsistencyValue;
            Harness harness = new Harness(accountConsistency, rangeId: "0", parents: null);

            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            request.RequestContext.ReadConsistencyStrategy = ReadConsistencyStrategy.GlobalStrong;

            await Assert.ThrowsExceptionAsync<BadRequestException>(
                () => harness.CreateReader(CreateSessionContainer("0:1#100")).ReadAsync(request, new TimeoutHelper(TimeSpan.FromSeconds(10)), false, false));
            Assert.AreEqual(0, harness.Sent.Count);
        }

        // B-SESSION-009: RequestHelper.GetReadConsistencyStrategyToUse mapping. Header consistency wins over the
        // account default; the account default applies only when no header is set.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        [DataRow((int)ConsistencyLevel.Strong, null, (int)ReadConsistencyStrategy.GlobalStrong)]
        [DataRow((int)ConsistencyLevel.BoundedStaleness, null, (int)ReadConsistencyStrategy.LatestCommitted)]
        [DataRow((int)ConsistencyLevel.Session, null, (int)ReadConsistencyStrategy.Session)]
        [DataRow((int)ConsistencyLevel.ConsistentPrefix, null, (int)ReadConsistencyStrategy.Eventual)]
        [DataRow((int)ConsistencyLevel.Eventual, null, (int)ReadConsistencyStrategy.Eventual)]
        [DataRow((int)ConsistencyLevel.Strong, "Eventual", (int)ReadConsistencyStrategy.Eventual)]
        [DataRow((int)ConsistencyLevel.Strong, "ConsistentPrefix", (int)ReadConsistencyStrategy.Eventual)]
        [DataRow((int)ConsistencyLevel.Strong, "Session", (int)ReadConsistencyStrategy.Session)]
        [DataRow((int)ConsistencyLevel.Strong, "BoundedStaleness", (int)ReadConsistencyStrategy.LatestCommitted)]
        [DataRow((int)ConsistencyLevel.Eventual, "Strong", (int)ReadConsistencyStrategy.GlobalStrong)]
        public void GetReadConsistencyStrategyToUse_MapsHeaderThenAccountDefault(
            int accountConsistencyValue,
            string consistencyHeader,
            int expectedValue)
        {
            ConsistencyLevel accountConsistency = (ConsistencyLevel)accountConsistencyValue;
            ReadConsistencyStrategy expected = (ReadConsistencyStrategy)expectedValue;
            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            if (consistencyHeader != null)
            {
                request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = consistencyHeader;
            }

            Assert.AreEqual(expected, RequestHelper.GetReadConsistencyStrategyToUse(CreateConfig(accountConsistency), request));
        }

        // B-SESSION-009: explicit strategy beats both header and account; GlobalStrong is only valid on Strong accounts.
        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public void GetReadConsistencyStrategyToUse_ExplicitStrategyValidation()
        {
            foreach (ConsistencyLevel account in Enum.GetValues(typeof(ConsistencyLevel)))
            {
                foreach (ReadConsistencyStrategy strategy in Enum.GetValues(typeof(ReadConsistencyStrategy)))
                {
                    using DocumentServiceRequest request = CreateRequest(OperationType.Read);
                    request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = ConsistencyLevel.Eventual.ToString();
                    request.RequestContext.ReadConsistencyStrategy = strategy;

                    bool shouldThrow = strategy == ReadConsistencyStrategy.GlobalStrong && account != ConsistencyLevel.Strong;
                    if (shouldThrow)
                    {
                        Assert.ThrowsException<BadRequestException>(
                            () => RequestHelper.GetReadConsistencyStrategyToUse(CreateConfig(account), request),
                            $"account={account} strategy={strategy}");
                    }
                    else
                    {
                        Assert.AreEqual(
                            strategy,
                            RequestHelper.GetReadConsistencyStrategyToUse(CreateConfig(account), request),
                            $"account={account} strategy={strategy}");
                    }
                }
            }
        }

        [TestMethod]
        [Owner("cosmosdbcomputeteam")]
        public void GetReadConsistencyStrategyToUse_InvalidHeader_ThrowsBadRequest()
        {
            using DocumentServiceRequest request = CreateRequest(OperationType.Read);
            request.Headers[HttpConstants.HttpHeaders.ConsistencyLevel] = "NotALevel";

            Assert.ThrowsException<BadRequestException>(
                () => RequestHelper.GetReadConsistencyStrategyToUse(CreateConfig(ConsistencyLevel.Session), request));
        }

        private static SessionContainer CreateSessionContainer(params string[] tokens)
        {
            SessionContainer sessionContainer = new SessionContainer("127.0.0.1");
            foreach (string token in tokens)
            {
                sessionContainer.SetSessionToken(
                    CollectionRid,
                    CollectionFullname,
                    new RequestNameValueCollection() { { HttpConstants.HttpHeaders.SessionToken, token } });
            }

            return sessionContainer;
        }

        private static DocumentServiceRequest CreateRequest(OperationType operationType)
        {
            DocumentServiceRequest request = DocumentServiceRequest.Create(
                operationType,
                CollectionRid,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey,
                null);
            request.RequestContext = new DocumentServiceRequestContext
            {
                RequestChargeTracker = new RequestChargeTracker(),
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromSeconds(10)),
            };
            return request;
        }

        private static IServiceConfigurationReader CreateConfig(ConsistencyLevel accountConsistency)
        {
            Mock<IServiceConfigurationReader> config = new Mock<IServiceConfigurationReader>();
            config.SetupGet(c => c.DefaultConsistencyLevel).Returns(accountConsistency);
            config.SetupGet(c => c.UserReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 4 });
            config.SetupGet(c => c.SystemReplicationPolicy).Returns(new ReplicationPolicy { MaxReplicaSetSize = 4 });
            return config.Object;
        }

        private sealed class SentRequest
        {
            public string Uri { get; set; }

            public string SessionToken { get; set; }
        }

        private sealed class Harness
        {
            private readonly IServiceConfigurationReader config;
            private readonly Mock<IAddressResolver> resolver = new Mock<IAddressResolver>();
            private readonly Mock<IAuthorizationTokenProvider> auth = new Mock<IAuthorizationTokenProvider>();
            private readonly Mock<TransportClient> transport = new Mock<TransportClient>(MockBehavior.Strict);
            private readonly ConcurrentQueue<SentRequest> sent = new ConcurrentQueue<SentRequest>();

            public Harness(ConsistencyLevel accountConsistency, string rangeId, string[] parents)
            {
                this.config = CreateConfig(accountConsistency);

                this.resolver
                    .Setup(r => r.ResolveAsync(It.IsAny<DocumentServiceRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Callback((DocumentServiceRequest r, bool force, CancellationToken ct) =>
                    {
                        // Real address resolution populates the resolved range; emulate the post-split topology.
                        r.RequestContext.ResolvedPartitionKeyRange = new PartitionKeyRange
                        {
                            Id = rangeId,
                            Parents = parents == null ? null : new Collection<string>(parents.ToList()),
                        };
                        r.RequestContext.ResolvedCollectionRid = CollectionRid;
                    })
                    .ReturnsAsync(new PartitionAddressInformation(Replicas));

                this.auth
                    .Setup(p => p.AddSystemAuthorizationHeaderAsync(
                        It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                    .Returns(Task.CompletedTask);

                this.transport
                    .Setup(t => t.InvokeResourceOperationAsync(It.IsAny<TransportAddressUri>(), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync((TransportAddressUri uri, DocumentServiceRequest r) =>
                    {
                        this.sent.Enqueue(new SentRequest
                        {
                            Uri = uri.ToString(),
                            SessionToken = r.Headers[HttpConstants.HttpHeaders.SessionToken],
                        });

                        return new StoreResponse
                        {
                            Status = r.OperationType == OperationType.Read ? 200 : 201,
                            Headers = new DictionaryNameValueCollection(new NameValueCollection
                            {
                                { WFConstants.BackendHeaders.LSN, "100" },
                                { WFConstants.BackendHeaders.ItemLSN, "100" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                                { WFConstants.BackendHeaders.LocalLSN, "100" },
                                { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
                                { WFConstants.BackendHeaders.CurrentReplicaSetSize, "4" },
                                { WFConstants.BackendHeaders.CurrentWriteQuorum, "3" },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "0" },
                                { HttpConstants.HttpHeaders.SessionToken, r.RequestContext.ResolvedPartitionKeyRange.Id + ":1#100" },
                            }),
                        };
                    });
            }

            public IReadOnlyList<SentRequest> Sent => this.sent.ToList();

            public ConsistencyReader CreateReader(ISessionContainer sessionContainer)
            {
                return new ConsistencyReader(
                    new AddressSelector(this.resolver.Object, Protocol.Tcp),
                    sessionContainer,
                    this.transport.Object,
                    this.config,
                    this.auth.Object,
                    enableReplicaValidation: false);
            }

            public ConsistencyWriter CreateWriter(ISessionContainer sessionContainer, bool useMultipleWriteLocations)
            {
                return new ConsistencyWriter(
                    new AddressSelector(this.resolver.Object, Protocol.Tcp),
                    sessionContainer,
                    this.transport.Object,
                    this.config,
                    this.auth.Object,
                    useMultipleWriteLocations: useMultipleWriteLocations,
                    enableReplicaValidation: false);
            }
        }
    }
}
