//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------
namespace Microsoft.Azure.Documents
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.Specialized;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Reflection;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Core.Trace;
    using Microsoft.Azure.Documents.Client;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.Azure.Documents.Routing;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using SessionContainer = Microsoft.Azure.Cosmos.Common.SessionContainer;

    /// <summary>
    /// Tests for <see cref="StoreReader"/>
    /// </summary>
    [TestClass]
    public class DirectStoreReaderTests
    {


        /// <summary>
        /// Tests for <see cref="AddressSelector"/>
        /// </summary>
        [TestMethod]
        [Owner("dikshibahl")]
        public async Task VerifyAddressSelectorBackgroundRefreshClonesDocumentServiceRequestAsync()
        {
            // create a real document service request
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);

            // set request charge tracker -  this is referenced in store reader (ReadMultipleReplicaAsync)
            var requestContext = new DocumentServiceRequestContext();
            requestContext.ClientRequestStatistics = new ClientSideRequestStatistics();
            requestContext.RequestChargeTracker = new RequestChargeTracker();
            entity.RequestContext = requestContext;

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);

            // The force refresh should not use the same document service request has the passed in one
            // to avoid any concurrency issues since document service request is not thread safe.
            mockAddressResolver.Setup(x => x.ResolveAsync(
                It.Is<DocumentServiceRequest>(d => !object.ReferenceEquals(entity, d) && !object.ReferenceEquals(entity.Headers, d.Headers)),
                true, // force refresh
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult((PartitionAddressInformation)null));

            AddressSelector addressSelector = new AddressSelector(mockAddressResolver.Object, Protocol.Tcp);
            addressSelector.StartBackgroundAddressRefresh(entity);

            await DirectStoreReaderTests.VerifyBackgroundRefreshHelpAsync(mockAddressResolver);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(false, DisplayName = "Store reader gone exception test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader gone exception test with replica validation enabled.")]
        public async Task StoreReaderGoneExceptionHasSubStatusCodeAsync(bool replicaValidationEnabled)
        {
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);

            // set request charge tracker -  this is referenced in store reader (ReadMultipleReplicaAsync)
            var requestContext = new DocumentServiceRequestContext();
            requestContext.ClientRequestStatistics = new ClientSideRequestStatistics();
            requestContext.RequestChargeTracker = new RequestChargeTracker();
            entity.RequestContext = requestContext;

            // also setup timeout helper, used in store reader
            entity.RequestContext.TimeoutHelper = new TimeoutHelper(new TimeSpan(2, 2, 2));

            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary: true,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false)
            };

            HashSet<TransportAddressUri> transportAddressUriHashset = new HashSet<TransportAddressUri>(addressInformation.Select(x => new TransportAddressUri(new Uri(x.PhysicalUri))));

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);
            mockAddressResolver.Setup(x => x.ResolveAsync(
                entity,
                false,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>(MockBehavior.Strict);

            TransportException transportException = new TransportException(TransportErrorCode.ReceiveFailed,
                                                                            null,
                                                                            Guid.NewGuid(),
                                                                            new Uri(addressInformation[0].PhysicalUri),
                                                                            "Source Description",
                                                                            true,
                                                                            true);

            mockTransportClient.Setup(x => x.InvokeResourceOperationAsync(
            It.Is<TransportAddressUri>(x => transportAddressUriHashset.Contains(x)),
            entity))
            .ThrowsAsync(Rntbd.TransportExceptions.GetGoneException(new Uri(addressInformation[0].PhysicalUri), Guid.NewGuid(), transportException));

            StoreReader storeReader = new StoreReader(
                        mockTransportClient.Object,
                        new AddressSelector(mockAddressResolver.Object, Protocol.Tcp),
                        new AddressEnumerator(),
                        sessionContainer,
                        replicaValidationEnabled);

            DocumentClientException dce = await Assert.ThrowsExceptionAsync<GoneException>(() =>
                storeReader.ReadMultipleReplicaAsync(entity, true, 1, true, false, ReadMode.Any));
            Assert.AreEqual(dce.StatusCode, HttpStatusCode.Gone);
            Assert.AreEqual(dce.GetSubStatus(), SubStatusCodes.TransportGenerated410);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(false, DisplayName = "Store reader capture store result diagnostics test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader capture store result diagnostics test with replica validation enabled.")]
        public async Task StoreReaderCapturesStoreResultDiagnosticsForSplits(bool replicaValidationEnabled)
        {
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            var requestContext = new DocumentServiceRequestContext();
            ClientSideRequestStatistics clientSideRequestStatistics = new ClientSideRequestStatistics();
            requestContext.ClientRequestStatistics = clientSideRequestStatistics;
            requestContext.RequestChargeTracker = new RequestChargeTracker();
            entity.RequestContext = requestContext;
            entity.RequestContext.TimeoutHelper = new TimeoutHelper(new TimeSpan(2, 2, 2));

            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary:  true,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false)
            };

            HashSet<TransportAddressUri> transportAddressUriHashset = new HashSet<TransportAddressUri>(addressInformation.Select(x => new TransportAddressUri(new Uri(x.PhysicalUri))));

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);
            mockAddressResolver.Setup(x => x.ResolveAsync(
                entity,
                false,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>(MockBehavior.Strict);

            mockTransportClient.Setup(x => x.InvokeResourceOperationAsync(
            It.Is<TransportAddressUri>(x => transportAddressUriHashset.Contains(x)),
            entity))
            .ThrowsAsync(new PartitionKeyRangeIsSplittingException());

            StoreReader storeReader = new StoreReader(
                        mockTransportClient.Object,
                        new AddressSelector(mockAddressResolver.Object, Protocol.Tcp),
                        new AddressEnumerator(),
                        sessionContainer,
                        replicaValidationEnabled);

            // Store Reader should throw the exception but should also capture the exception in the ClientSideRequestStats object
            DocumentClientException dce = await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(() =>
                storeReader.ReadMultipleReplicaAsync(entity, true, 1, true, false, ReadMode.Any));
            List<ClientSideRequestStatistics.StoreResponseStatistics> storeResultList =
                (List<ClientSideRequestStatistics.StoreResponseStatistics>)typeof(ClientSideRequestStatistics).GetField("responseStatisticsList", BindingFlags.NonPublic | BindingFlags.Instance)
                                               .GetValue(clientSideRequestStatistics);
            Assert.IsTrue(storeResultList[0].StoreResult.Exception is PartitionKeyRangeIsSplittingException);

            dce = await Assert.ThrowsExceptionAsync<PartitionKeyRangeIsSplittingException>(() =>
                storeReader.ReadPrimaryAsync(entity, false, false));
            Assert.IsTrue(storeResultList[1].StoreResult.Exception is PartitionKeyRangeIsSplittingException);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(false, DisplayName = "Store reader failed replicas test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader failed replicas test with replica validation enabled.")]
        public async Task StoreReaderFailedReplicasTestAsync(bool replicaValidationEnabled)
        {
            DefaultTrace.InitEventListener();

           
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);

            // set request charge tracker -  this is referenced in store reader (ReadMultipleReplicaAsync)
            var requestContext = new DocumentServiceRequestContext();
            requestContext.ClientRequestStatistics = new ClientSideRequestStatistics();
            requestContext.RequestChargeTracker = new RequestChargeTracker();
            entity.RequestContext = requestContext;

            // also setup timeout helper, used in store reader
            entity.RequestContext.TimeoutHelper = new TimeoutHelper(new TimeSpan(2, 2, 2));

            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary:  true,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/1111s",
                    isPrimary:  false,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/2222s",
                    isPrimary:  false,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false)
            };

            HashSet<TransportAddressUri> transportAddressUriHashset = new HashSet<TransportAddressUri>(addressInformation.Select(x => new TransportAddressUri(new Uri(x.PhysicalUri))));

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);
            mockAddressResolver.Setup(x => x.ResolveAsync(
                entity,
                false,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>(MockBehavior.Strict);

            TransportException transportException = new TransportException(TransportErrorCode.ReceiveFailed,
                                                                            null,
                                                                            Guid.NewGuid(),
                                                                            new Uri(addressInformation[0].PhysicalUri),
                                                                            "Source Description",
                                                                            true,
                                                                            true);

            bool throwOnce = false;
            mockTransportClient.Setup(x => x.InvokeResourceOperationAsync(
                It.Is<TransportAddressUri>(x => transportAddressUriHashset.Contains(x)),
                entity))
            .Returns(() =>
            {
                if (!throwOnce)
                {
                    throwOnce = true;
                    throw Rntbd.TransportExceptions.GetGoneException(new Uri(addressInformation[0].PhysicalUri), Guid.NewGuid(), transportException);
                }
                else
                {
                    return Task.FromResult(new StoreResponse());
                }
            });

            StoreReader storeReader = new StoreReader(
                mockTransportClient.Object,
                new AddressSelector(mockAddressResolver.Object, Protocol.Tcp),
                new AddressEnumerator(),
                sessionContainer,
                replicaValidationEnabled);

            // ReadMultipleReplicaAsync for Eventual Consistency
            await storeReader.ReadMultipleReplicaAsync(entity, true, 1, false, false, ReadMode.Any);

            // Assert Failed Endpoint list is being updated
            Assert.AreEqual(entity.RequestContext.FailedEndpoints.Value.Count, 1);

            // ReadMultipleReplicaAsync which requires all 3 replicas. To test the order in which these replicas are called
            IList<ReferenceCountedDisposable<StoreResult>> storeResults = (await storeReader.ReadMultipleReplicaAsync(entity, true, 3, false, false, ReadMode.Any));
            // Test the failed replica is tried at the end
            Assert.AreEqual(storeResults.Count, 3);
            string failedReplicaUri = entity.RequestContext.FailedEndpoints.Value.First().Key.Uri.OriginalString;
            Assert.AreNotEqual(storeResults[0].Target.StorePhysicalAddress.OriginalString,
                                failedReplicaUri);
            Assert.AreNotEqual(storeResults[1].Target.StorePhysicalAddress.OriginalString,
                                failedReplicaUri);
            Assert.AreEqual(storeResults[2].Target.StorePhysicalAddress.OriginalString,
                            failedReplicaUri);
        }

        private sealed class TestTraceListener : TraceListener
        {
            public Action<string> Callback { get; set; }
            public override bool IsThreadSafe => true;
            public override void Write(string message) => Callback(message);
            public override void WriteLine(string message) => Callback(message);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(false, DisplayName = "Store reader address refresh test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader address refresh test with replica validation enabled.")]
        public async Task VerifyStoreReaderAddressRefreshOnCancellationTokenAsync(bool replicaValidationEnabled)
        {
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            var requestContext = new DocumentServiceRequestContext();
            requestContext.ClientRequestStatistics = new ClientSideRequestStatistics();
            requestContext.RequestChargeTracker = new RequestChargeTracker();
            entity.RequestContext = requestContext;

            // Create Timeout helper with cancellation token
            CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
            entity.RequestContext.TimeoutHelper = new TimeoutHelper(new TimeSpan(2, 2, 2), cancellationTokenSource.Token);

            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary: true,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/1111s",
                    isPrimary: false,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/2222s",
                    isPrimary: false,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false)
            };

            HashSet<TransportAddressUri> transportAddressUriHashset = new HashSet<TransportAddressUri>(addressInformation.Select(x => new TransportAddressUri(new Uri(x.PhysicalUri))));

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);
            mockAddressResolver.Setup(x => x.ResolveAsync(
                entity,
                false,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // For Address Refresh
            mockAddressResolver.Setup(x => x.ResolveAsync(
                It.Is<DocumentServiceRequest>(d => !object.ReferenceEquals(entity, d) && !object.ReferenceEquals(entity.Headers, d.Headers)),
                true,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>(MockBehavior.Strict);

            // Throw a gone exception and also cancel the CT
            mockTransportClient.SetupSequence(x => x.InvokeResourceOperationAsync(
                        It.Is<TransportAddressUri>(x => transportAddressUriHashset.Contains(x)),
                        entity))
                .Returns(() =>
                {
                    cancellationTokenSource.Cancel(); // Cancel CT to test if we perform address refresh
                    throw new GoneException("Mock gone exception", SubStatusCodes.Unknown);
                });

            StoreReader storeReader =
                new StoreReader(
                    mockTransportClient.Object,
                    new AddressSelector(mockAddressResolver.Object, Protocol.Tcp),
                    new AddressEnumerator(),
                    sessionContainer,
                    replicaValidationEnabled);

            // Throws OperationCanceledException because Cancellation Requested
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => storeReader.ReadMultipleReplicaAsync(
                    entity: entity,
                    includePrimary: false,
                    replicaCountToRead: 1,
                    requiresValidLsn: true,
                    useSessionToken: false,
                    readMode: ReadMode.Any));

            // But Background refresh is performed
            await DirectStoreReaderTests.VerifyBackgroundRefreshHelpAsync(mockAddressResolver);
            cancellationTokenSource.Dispose();
        }

        /// <summary>
        /// Tests for <see cref="TransportClient"/>
        /// </summary>
        [TestMethod]
        [Owner("dikshibahl")]
        [DataRow(false, DisplayName = "Store reader background address refresh from 410 test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader background address refresh from 410 test with replica validation enabled.")]
        public async Task VerifyStoreReaderBackgroundAddressRefreshFrom410IsThreadSafeAsync(bool replicaValidationEnabled)
        {
            // create a real document service request
            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);

            // set request charge tracker -  this is referenced in store reader (ReadMultipleReplicaAsync)
            var requestContext = new DocumentServiceRequestContext();
            requestContext.ClientRequestStatistics = new ClientSideRequestStatistics();
            requestContext.RequestChargeTracker = new RequestChargeTracker();
            entity.RequestContext = requestContext;

            // also setup timeout helper, used in store reader
            entity.RequestContext.TimeoutHelper = new TimeoutHelper(new TimeSpan(2, 2, 2));

            AddressInformation[] addressInformation = new AddressInformation[]
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary:  true,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/1111s",
                    isPrimary:  false,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/2222s",
                    isPrimary:  false,
                    protocol:  Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false)
            };

            HashSet<TransportAddressUri> transportAddressUriHashset = new HashSet<TransportAddressUri>(addressInformation.Select(x => new TransportAddressUri(new Uri(x.PhysicalUri))));

            Mock<IAddressResolver> mockAddressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);
            mockAddressResolver.Setup(x => x.ResolveAsync(
                entity,
                false,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // The force refresh should not use the same document service request has the passed in one
            // to avoid any concurrency issues since document service request is not thread safe.
            mockAddressResolver.Setup(x => x.ResolveAsync(
                It.Is<DocumentServiceRequest>(d => !object.ReferenceEquals(entity, d) && !object.ReferenceEquals(entity.Headers, d.Headers)),
                true,
                It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(new PartitionAddressInformation(addressInformation)));

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>(MockBehavior.Strict);

            // Document service request should be the same and the address must be from the mocked list
            // Throw a gone exception which will trigger a background address refresh.
            mockTransportClient.SetupSequence(x => x.InvokeResourceOperationAsync(
                        It.Is<TransportAddressUri>(x => transportAddressUriHashset.Contains(x)),
                        entity))
                .Returns(() => throw new GoneException("Mock gone exception", SubStatusCodes.Unknown))
                .Returns(() => Task.FromResult(new StoreResponse()
                {
                    Headers = new StoreResponseNameValueCollection()
                    {
                        LSN = "90",
                        ActivityId = "ACTIVITYID1_1",
                        GlobalCommittedLSN = "90",
                        NumberOfReadRegions = "1",
                    }
                }));

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader =
                new StoreReader(
                    mockTransportClient.Object,
                    new AddressSelector(mockAddressResolver.Object, Protocol.Tcp),
                    new AddressEnumerator(),
                    sessionContainer,
                    replicaValidationEnabled);

            var result = await storeReader.ReadMultipleReplicaAsync(
                    entity: entity,
                    includePrimary: false /*includePrimary*/,
                    replicaCountToRead: 1,
                    requiresValidLsn: true /*requiresValidLSN*/ ,
                    useSessionToken: false /*useSessionToken*/,
                    readMode: ReadMode.Any);

            // make sure we got 1 responses from the store reader
            Assert.AreEqual(1, result.Count);
            mockTransportClient.VerifyAll();
            await DirectStoreReaderTests.VerifyBackgroundRefreshHelpAsync(mockAddressResolver);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(false, DisplayName = "Store reader immediate primary failure test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader immediate primary failure test with replica validation enabled.")]
        public async Task StoreReaderThrowsLeaseNotFoundImmediatelyFromPrimaryAsync(bool usePrimaryRead)
        {
            AddressInformation[] addresses = new[]
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary: true,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
            };

            using DocumentServiceRequest request = DirectStoreReaderTests.CreateStoreReadRequest("West US");
            request.RequestContext.PerformLocalRefreshOnGoneException = true;
            Mock<IAddressResolver> addressResolver = DirectStoreReaderTests.CreateAddressResolver(request, addresses);
            LeaseNotFoundException expectedException = new LeaseNotFoundException();
            Mock<TransportClient> transportClient = new Mock<TransportClient>(MockBehavior.Strict);
            transportClient.Setup(client => client.InvokeResourceOperationAsync(
                    It.IsAny<TransportAddressUri>(),
                    request))
                .ThrowsAsync(expectedException);

            StoreReader storeReader = new StoreReader(
                transportClient.Object,
                new AddressSelector(addressResolver.Object, Protocol.Tcp),
                new OrderedAddressEnumerator(),
                new SessionContainer(string.Empty),
                enableReplicaValidation: false);

            LeaseNotFoundException actualException;
            if (usePrimaryRead)
            {
                actualException = await Assert.ThrowsExceptionAsync<LeaseNotFoundException>(() =>
                    storeReader.ReadPrimaryAsync(request, requiresValidLsn: true, useSessionToken: false));
            }
            else
            {
                actualException = await Assert.ThrowsExceptionAsync<LeaseNotFoundException>(() =>
                    storeReader.ReadMultipleReplicaAsync(
                        request,
                        includePrimary: true,
                        replicaCountToRead: 1,
                        requiresValidLsn: true,
                        useSessionToken: false,
                        readMode: ReadMode.Strong));
            }

            Assert.AreSame(expectedException, actualException);
            transportClient.Verify(client => client.InvokeResourceOperationAsync(
                It.IsAny<TransportAddressUri>(),
                request), Times.Once);
            addressResolver.Verify(resolver => resolver.ResolveAsync(
                It.IsAny<DocumentServiceRequest>(),
                true,
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(2, DisplayName = "Four-replica read quorum")]
        [DataRow(3, DisplayName = "Five-replica read quorum")]
        public async Task StoreReaderThrowsLeaseNotFoundAtDistinctSecondaryQuorumAsync(int readQuorum)
        {
            List<AddressInformation> addresses = new List<AddressInformation>
            {
                new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/0000p",
                    isPrimary: true,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false),
            };

            for (int i = 0; i < readQuorum; i++)
            {
                addresses.Add(new AddressInformation(
                    physicalUri: $"rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/{i + 1:0000}s",
                    isPrimary: false,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false));
            }

            using DocumentServiceRequest request = DirectStoreReaderTests.CreateStoreReadRequest("West US");
            request.RequestContext.PerformLocalRefreshOnGoneException = true;
            Mock<IAddressResolver> addressResolver = DirectStoreReaderTests.CreateAddressResolver(request, addresses.ToArray());
            LeaseNotFoundException expectedException = new LeaseNotFoundException();
            Mock<TransportClient> transportClient = new Mock<TransportClient>(MockBehavior.Strict);
            transportClient.Setup(client => client.InvokeResourceOperationAsync(
                    It.IsAny<TransportAddressUri>(),
                    request))
                .ThrowsAsync(expectedException);

            StoreReader storeReader = new StoreReader(
                transportClient.Object,
                new AddressSelector(addressResolver.Object, Protocol.Tcp),
                new OrderedAddressEnumerator(),
                new SessionContainer(string.Empty),
                enableReplicaValidation: false);

            LeaseNotFoundException actualException = await Assert.ThrowsExceptionAsync<LeaseNotFoundException>(() =>
                storeReader.ReadMultipleReplicaAsync(
                    request,
                    includePrimary: false,
                    replicaCountToRead: readQuorum,
                    requiresValidLsn: true,
                    useSessionToken: false,
                    readMode: ReadMode.Strong));

            Assert.AreSame(expectedException, actualException);
            transportClient.Verify(client => client.InvokeResourceOperationAsync(
                It.IsAny<TransportAddressUri>(),
                request), Times.Exactly(readQuorum));
            addressResolver.Verify(resolver => resolver.ResolveAsync(
                It.IsAny<DocumentServiceRequest>(),
                true,
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        [Owner("askagarw")]
        [DataRow(2)]
        [DataRow(3)]
        public void LeaseNotFoundSecondaryTrackerDeduplicatesAndIsolatesRegions(int requiredReplicaCount)
        {
            DocumentServiceRequestContext context = new DocumentServiceRequestContext();
            List<TransportAddressUri> replicas = new List<TransportAddressUri>(requiredReplicaCount);
            for (int i = 0; i < requiredReplicaCount; i++)
            {
                replicas.Add(new TransportAddressUri(new Uri($"rntbd://replica{i}.documents.azure.com/replicas/{i}")));
            }

            for (int i = 0; i < requiredReplicaCount - 1; i++)
            {
                Assert.IsFalse(context.AddLeaseNotFoundSecondaryReplica("West US", replicas[i], requiredReplicaCount));
            }

            // A new object for the same physical URI must not advance the count.
            Assert.IsFalse(context.AddLeaseNotFoundSecondaryReplica(
                "West US",
                new TransportAddressUri(replicas[0].Uri),
                requiredReplicaCount));

            DocumentServiceRequestContext clone = context.Clone();
            Assert.IsTrue(clone.AddLeaseNotFoundSecondaryReplica(
                "west us",
                replicas[requiredReplicaCount - 1],
                requiredReplicaCount));

            Assert.IsFalse(clone.AddLeaseNotFoundSecondaryReplica(
                "East US",
                replicas[0],
                requiredReplicaCount));
        }

        private static DocumentServiceRequest CreateStoreReadRequest(string regionName)
        {
            DocumentServiceRequest request = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);
            request.RequestContext = new DocumentServiceRequestContext
            {
                ClientRequestStatistics = new ClientSideRequestStatistics(),
                RegionName = regionName,
                RequestChargeTracker = new RequestChargeTracker(),
                TimeoutHelper = new TimeoutHelper(TimeSpan.FromMinutes(2)),
            };

            return request;
        }

        private static Mock<IAddressResolver> CreateAddressResolver(
            DocumentServiceRequest request,
            AddressInformation[] addresses)
        {
            Mock<IAddressResolver> addressResolver = new Mock<IAddressResolver>(MockBehavior.Strict);
            addressResolver.Setup(resolver => resolver.ResolveAsync(
                    request,
                    false,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PartitionAddressInformation(addresses));
            return addressResolver;
        }

        private sealed class OrderedAddressEnumerator : IAddressEnumerator
        {
            public IEnumerable<TransportAddressUri> GetTransportAddresses(
                IReadOnlyList<TransportAddressUri> transportAddressUris,
                Lazy<ConcurrentDictionary<TransportAddressUri, bool>> failedEndpoints,
                bool replicaAddressValidationEnabled)
            {
                return transportAddressUris;
            }
        }

        private static async Task VerifyBackgroundRefreshHelpAsync(Mock<IAddressResolver> mockAddressResolver)
        {
            // The background refresh may take some time to start.
            // Loop until the request is verified or it times out.
            Stopwatch stopwatch = Stopwatch.StartNew();
            do
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50));
                    mockAddressResolver.VerifyAll();
                    return;
                }
                catch (Exception)
                {
                    if (stopwatch.Elapsed > TimeSpan.FromSeconds(1))
                    {
                        throw;
                    }
                }
            } while (true);
        }

        private TransportClient GetMockTransportClientDuringUpgrade(AddressInformation[] addressInformation)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            // create mock store response object
            StoreResponse mockStoreResponseFast = new StoreResponse();
            StoreResponse mockStoreResponseSlow = new StoreResponse();

            // set lsn and activityid on the store response.
            mockStoreResponseFast.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "50"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" }
                });

            // set lsn and activityid on the store response.
            mockStoreResponseSlow.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "30"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" }
                });

            // setup mock transport client for the first replica
            mockTransportClient.Setup(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[0].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponseFast);
            mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new TransportAddressUri(new Uri(addressInformation[0].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync(mockStoreResponseFast);

            // setup mock transport client with a sequence of outputs
            mockTransportClient.SetupSequence(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[1].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // initial read response
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // barrier retry, count 1
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // barrier retry, count 2
                    .Throws(new InvalidPartitionException())                          // throw invalid partition exception to simulate collection recreate with same name
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // new read
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // subsequent barriers
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast));
            mockTransportClient.SetupSequence(
                    client => client.InvokeResourceOperationAsync(
                        new TransportAddressUri(new Uri(addressInformation[1].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // initial read response
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // barrier retry, count 1
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // barrier retry, count 2
                .Throws(new InvalidPartitionException())                          // throw invalid partition exception to simulate collection recreate with same name
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // new read
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))   // subsequent barriers
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast))
                .Returns(Task.FromResult<StoreResponse>(mockStoreResponseFast));

            // After this, the product code should reset target identity, and lsn response

            var queueOfResponses = new Queue<StoreResponse>();

            // let the first 10 responses be slow, and then fast
            for (int i = 0; i < 20; i++)
            {
                queueOfResponses.Enqueue(i <= 2 ? mockStoreResponseSlow : mockStoreResponseFast);
            }

            // setup mock transport client with a sequence of outputs, for the second replica
            // This replica behaves in the following manner:
            // calling InvokeResourceOperationAsync
            // 1st time: returns valid LSN
            // 2nd time: returns InvalidPartitionException
            mockTransportClient.Setup(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[2].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(queueOfResponses.Dequeue());
            mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new TransportAddressUri(new Uri(addressInformation[2].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                .ReturnsAsync(queueOfResponses.Dequeue());

            TransportClient mockTransportClientObject = mockTransportClient.Object;

            return mockTransportClientObject;
        }

        private enum ReadQuorumResultKind
        {
            QuorumMet,
            QuorumSelected,
            QuorumNotSelected
        }

        private TransportClient GetMockTransportClientForGlobalStrongReads(AddressInformation[] addressInformation, ReadQuorumResultKind result)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            // create mock store response object
            StoreResponse mockStoreResponse1 = new StoreResponse();
            StoreResponse mockStoreResponse2 = new StoreResponse();
            StoreResponse mockStoreResponse3 = new StoreResponse();
            StoreResponse mockStoreResponse4 = new StoreResponse();
            StoreResponse mockStoreResponse5 = new StoreResponse();

            // set lsn and activityid on the store response.
            mockStoreResponse1.Headers = new DictionaryNameValueCollection(new NameValueCollection()
            {
                { WFConstants.BackendHeaders.LSN, "100"},
                { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
            });

            mockStoreResponse2.Headers = new DictionaryNameValueCollection(new NameValueCollection()
            {
                { WFConstants.BackendHeaders.LSN, "90"},
                { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_2" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
            });

            mockStoreResponse3.Headers = new DictionaryNameValueCollection(new NameValueCollection()
            {
                { WFConstants.BackendHeaders.LSN, "92"},
                { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_3" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
            });

            mockStoreResponse4.Headers = new DictionaryNameValueCollection(new NameValueCollection()
            {
                { WFConstants.BackendHeaders.LSN, "100"},
                { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_3" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "92" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
            });

            mockStoreResponse5.Headers = new DictionaryNameValueCollection(new NameValueCollection()
            {
                { WFConstants.BackendHeaders.LSN, "100"},
                { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_3" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                { WFConstants.BackendHeaders.CurrentReplicaSetSize, "1" },
                { WFConstants.BackendHeaders.QuorumAckedLSN, "100" },
            });

            if (result == ReadQuorumResultKind.QuorumMet)
            {
                // setup mock transport client for the first replica
                mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new Uri(addressInformation[0].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(mockStoreResponse5);
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[0].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse5);

                mockTransportClient.SetupSequence(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[1].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse5));
                mockTransportClient.SetupSequence(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[1].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse5));

                mockTransportClient.SetupSequence(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[2].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse2))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse2))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse2))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse4))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse5));
                mockTransportClient.SetupSequence(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[2].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse2))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse2))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse2))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse4))
                    .Returns(Task.FromResult<StoreResponse>(mockStoreResponse5));

            }
            if (result == ReadQuorumResultKind.QuorumSelected)
            {
                // setup mock transport client for the first replica
                mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new Uri(addressInformation[0].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(mockStoreResponse2);
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[0].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse2);

                // setup mock transport client with a sequence of outputs
                mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new Uri(addressInformation[1].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(mockStoreResponse1);
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[1].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse1);

                // setup mock transport client with a sequence of outputs
                mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new Uri(addressInformation[2].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(mockStoreResponse2);
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[2].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse2);
            }
            else if (result == ReadQuorumResultKind.QuorumNotSelected)
            {
                // setup mock transport client for the first replica
                mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        new Uri(addressInformation[0].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(mockStoreResponse5);
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[0].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse5);

                mockTransportClient.Setup(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[1].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse5);
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[1].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .ReturnsAsync(mockStoreResponse5);

                mockTransportClient.Setup(
                client => client.InvokeResourceOperationAsync(
                    new Uri(addressInformation[2].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                    .Throws(new GoneException("test", SubStatusCodes.Unknown));
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[2].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                    .Throws(new GoneException("test", SubStatusCodes.Unknown));
            }

            TransportClient mockTransportClientObject = mockTransportClient.Object;

            return mockTransportClientObject;
        }

        private TransportClient GetMockTransportClientForGlobalStrongWrites(
            AddressInformation[] addressInformation,
            int indexOfCaughtUpReplica,
            bool undershootGlobalCommittedLsnDuringBarrier,
            bool overshootLsnDuringBarrier,
            bool overshootGlobalCommittedLsnDuringBarrier)
        {
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            // create mock store response object
            StoreResponse mockStoreResponse1 = new StoreResponse();
            StoreResponse mockStoreResponse2 = new StoreResponse();
            StoreResponse mockStoreResponse3 = new StoreResponse();
            StoreResponse mockStoreResponse4 = new StoreResponse();
            StoreResponse mockStoreResponse5 = new StoreResponse();


            // set lsn and activityid on the store response.
            mockStoreResponse1.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "100"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                });

            mockStoreResponse2.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "100"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_2" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                });

            mockStoreResponse3.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "103"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_3" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "100" },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                });

            mockStoreResponse4.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "103"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_3" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "103" },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                });

            mockStoreResponse5.Headers = new DictionaryNameValueCollection(
                new NameValueCollection()
                {
                    { WFConstants.BackendHeaders.LSN, "106"},
                    { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_3" },
                    { WFConstants.BackendHeaders.GlobalCommittedLSN, "103" },
                    { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                });
            StoreResponse finalResponse = null;
            if (undershootGlobalCommittedLsnDuringBarrier)
            {
                finalResponse = mockStoreResponse1;
            }
            else
            {
                if (overshootLsnDuringBarrier)
                {
                    if (overshootGlobalCommittedLsnDuringBarrier)
                    {
                        finalResponse = mockStoreResponse5;
                    }
                    else
                    {
                        finalResponse = mockStoreResponse3;
                    }
                }
                else
                {
                    if (overshootGlobalCommittedLsnDuringBarrier)
                    {
                        finalResponse = mockStoreResponse4;
                    }
                    else
                    {
                        finalResponse = mockStoreResponse2;
                    }
                }
            }

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i == indexOfCaughtUpReplica)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Returns(Task.FromResult<StoreResponse>(finalResponse));
                    mockTransportClient.Setup(
                            client => client.InvokeResourceOperationAsync(new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Returns(Task.FromResult<StoreResponse>(finalResponse));
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Returns(Task.FromResult<StoreResponse>(mockStoreResponse1));
                }
            }

            return mockTransportClient.Object;
        }

        /// <summary>
        /// We are simulating upgrade scenario where one of the secondary replicas is down.
        /// And one of the other secondary replicas is an XP Primary (lagging behind).
        /// Dyanmic Quorum is in effect, so Write Quorum = 2
        /// </summary>
        /// <returns> array of AddressInformation </returns>
        private AddressInformation[] GetMockAddressInformationDuringUpgrade(int count = 3)
        {
            // setup mocks for address information
            AddressInformation[] addressInformation = new AddressInformation[count];

            // construct URIs that look like the actual uri
            // rntbd://yt1prdddc01-docdb-1.documents.azure.com:14003/apps/ce8ab332-f59e-4ce7-a68e-db7e7cfaa128/services/68cc0b50-04c6-4716-bc31-2dfefd29e3ee/partitions/5604283d-0907-4bf4-9357-4fa9e62de7b5/replicas/131170760736528207s/
            for (int i = 0; i < count; i++)
            {
                addressInformation[i] = new AddressInformation(
                    physicalUri: "rntbd://dummytenant.documents.azure.com:14003/apps/APPGUID/services/SERVICEGUID/partitions/00000000-0000-0000-0000-000000000000/replicas/"
                         + i.ToString("G", CultureInfo.CurrentCulture) + (i == 0 ? "p" : "s") + "/",
                    isPrimary: i == 0 ? true : false,
                    protocol: Protocol.Tcp,
                    isPublic: true,
                    isAuxiliary: false);
            }
            return addressInformation;
        }

        /// <summary>
        /// Given an array of address information, gives mock address cache.
        /// </summary>
        /// <param name="addressInformation"></param>
        /// <returns></returns>
        private Mock<IAddressResolver> GetMockAddressCache(AddressInformation[] addressInformation)
        {
            // Address Selector is an internal sealed class that can't be mocked, but its dependency
            // AddressCache can be mocked.
            Mock<IAddressResolver> mockAddressCache = new Mock<IAddressResolver>();

            mockAddressCache.Setup(
                cache => cache.ResolveAsync(
                    It.IsAny<DocumentServiceRequest>(),
                    It.IsAny<bool>(),/*forceRefresh*/
                    new CancellationToken()))
                    .ReturnsAsync(new PartitionAddressInformation(addressInformation));

            return mockAddressCache;
        }

        /// <summary>
        /// Tests for <see cref="StoreReader"/>
        /// </summary>
        [TestMethod]
        [Owner("dikshibahl")]
        public void StoreResultToStringTest()
        {
            StoreResponseNameValueCollection headers = new StoreResponseNameValueCollection()
            {
                { WFConstants.BackendHeaders.LSN, "100"},
                { WFConstants.BackendHeaders.QuorumAckedLocalLSN, "100"},
                { WFConstants.BackendHeaders.CurrentWriteQuorum, "1"},
                { WFConstants.BackendHeaders.CurrentReplicaSetSize, "4"},
                { HttpConstants.HttpHeaders.RequestCharge, "42.25"},
                { WFConstants.BackendHeaders.ItemLocalLSN, "80"},
                { WFConstants.BackendHeaders.LocalLSN, "85"},
                { HttpConstants.HttpHeaders.SessionToken, "90"},
                { HttpConstants.HttpHeaders.BackendRequestDurationMilliseconds, "9000"},
                { HttpConstants.HttpHeaders.ActivityId, "ACTIVITYID1_1" },
                { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                { HttpConstants.HttpHeaders.Continuation, "+RID:~9lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=" }
            };

            StoreResponse storeResponse = new StoreResponse()
            {
                Status = 200,
                Headers = headers,
            };

            List<string> replicaHealthStatuses = new List<string>()
            {
                "http://storephysicaladdress-1p.com:Connected",
                "http://storephysicaladdress-2s.com:Unknown",
                "http://storephysicaladdress-3s.com:Unhealthy",
                "http://storephysicaladdress-4s.com:Unknown"
            };

            Uri uri = new Uri("http://dummyTargetIdentity1");
            ReferenceCountedDisposable<StoreResult> storeResult = StoreResult.CreateStoreResult(
                storeResponse: storeResponse,
                responseException: null,
                requiresValidLsn: false,
                useLocalLSNBasedHeaders: false,
                replicaHealthStatuses: replicaHealthStatuses,
                storePhysicalAddress: uri);

            string diagnostics = storeResult.Target.ToString();
            StringBuilder stringBuilder = new StringBuilder();
            storeResult.Target.AppendToBuilder(stringBuilder);
            string resultStringFromStringBuilder = stringBuilder.ToString();
            Assert.AreEqual(diagnostics, resultStringFromStringBuilder);

            Assert.IsTrue(diagnostics.Contains("StorePhysicalAddress: " + uri));
            Assert.IsTrue(diagnostics.Contains("LSN: " + headers.LSN));
            Assert.IsTrue(diagnostics.Contains("GlobalCommittedLsn: " + headers.GlobalCommittedLSN));
            Assert.IsTrue(diagnostics.Contains("PartitionKeyRangeId: " + headers.PartitionKeyRangeId));
            Assert.IsTrue(diagnostics.Contains("IsValid: True"));
            Assert.IsTrue(diagnostics.Contains("StatusCode: 200"));
            Assert.IsTrue(diagnostics.Contains("SubStatusCode: 0"));
            Assert.IsTrue(diagnostics.Contains("RequestCharge: " + headers.RequestCharge));
            Assert.IsTrue(diagnostics.Contains("ItemLSN: -1"));
            Assert.IsTrue(diagnostics.Contains("SessionToken: " + headers.SessionToken));
            Assert.IsTrue(diagnostics.Contains("UsingLocalLSN: False"));
            Assert.IsTrue(diagnostics.Contains("TransportException: null"));
            Assert.IsTrue(diagnostics.Contains("BELatencyMs: " + headers.BackendRequestDurationMilliseconds));
            Assert.IsTrue(diagnostics.Contains("ActivityId: " + headers.ActivityId));
            Assert.IsTrue(diagnostics.Contains("ReplicaHealthStatuses: [" + replicaHealthStatuses[0]));
        }


        /// <summary>
        /// Tests for <see cref="StoreReader"/>
        /// </summary>
        [TestMethod]
        [Owner("dikshibahl")]
        [DataRow(false, DisplayName = "Store reader continuation token test with replica validation disabled.")]
        [DataRow(true, DisplayName = "Store reader continuation token test with replica validation enabled.")]
        public async Task StoreReaderContinuationTokenTestAsync(bool replicaValidationEnabled)
        {
            string expectedContinuationToken = "+RID:~6lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=";
            List<string> continuationTokens = new List<string>()
            {
                expectedContinuationToken,
                null,
                "+RID:~6lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=;",
                "+RID:~6lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=;+RID:~6lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=;+RID:~6lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=;"
            };

            foreach (string continuationToken in continuationTokens)
            {
                // create a real document service request
                DocumentServiceRequest entity = DocumentServiceRequest.Create(
                    operationType: OperationType.Query,
                    resourceType: ResourceType.Document,
                    authorizationTokenType: AuthorizationTokenType.PrimaryMasterKey);

                entity.Continuation = continuationToken;

                // set request charge tracker -  this is referenced in store reader (ReadMultipleReplicaAsync)
                var requestContext = new DocumentServiceRequestContext();
                requestContext.ClientRequestStatistics = new ClientSideRequestStatistics();
                requestContext.RequestChargeTracker = new RequestChargeTracker();
                entity.RequestContext = requestContext;

                // also setup timeout helper, used in store reader
                entity.RequestContext.TimeoutHelper = new TimeoutHelper(new TimeSpan(2, 2, 2));

                // when the store reader throws Invalid Partition exception, the higher layer should
                // clear this target identity.
                entity.RequestContext.TargetIdentity = new ServiceIdentity("dummyTargetIdentity1", new Uri("http://dummyTargetIdentity1"), false);
                entity.RequestContext.ResolvedPartitionKeyRange = new PartitionKeyRange();

                AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
                var mockAddressCache = GetMockAddressCache(addressInformation);

                // validate that the mock works
                PartitionAddressInformation partitionAddressInformation = await mockAddressCache.Object.ResolveAsync(entity, false, new CancellationToken());
                var addressInfo = partitionAddressInformation.AllAddresses;

                Assert.IsTrue(addressInfo[0] == addressInformation[0]);

                AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);
                Uri primaryAddress = (await addressSelector.ResolvePrimaryTransportAddressUriAsync(entity, false /*forceAddressRefresh*/))?.Uri;

                // check if the address return from Address Selector matches the original address info
                Assert.IsTrue(primaryAddress.Equals(addressInformation[0].PhysicalUri));

                // create objects for all the dependencies of the StoreReader
                Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

                // setup mock transport client for the first replica
                mockTransportClient.Setup(
                    client => client.InvokeResourceOperationAsync(
                        It.IsAny<Uri>(),
                        entity))
                    .Callback<Uri, DocumentServiceRequest>((uri, dsr) =>
                    {
                        if (dsr.Continuation != null)
                        {
                            Assert.IsTrue(string.Equals(expectedContinuationToken, dsr.Continuation, StringComparison.Ordinal));
                        }
                    })
                    .ReturnsAsync(() =>
                    {
                        StoreResponse mockStoreResponse = new StoreResponse();
                        mockStoreResponse.Headers = new StoreResponseNameValueCollection()
                        {
                            { WFConstants.BackendHeaders.LSN, "100"},
                            { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            { HttpConstants.HttpHeaders.Continuation, "+RID:~9lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=" }
                        };

                        return mockStoreResponse;
                    });
                mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            It.IsAny<TransportAddressUri>(),
                            entity))
                    .Callback<TransportAddressUri, DocumentServiceRequest>((uri, dsr) =>
                    {
                        if (dsr.Continuation != null)
                        {
                            Assert.IsTrue(string.Equals(expectedContinuationToken, dsr.Continuation, StringComparison.Ordinal));
                        }
                    })
                    .ReturnsAsync(() =>
                    {
                        StoreResponse mockStoreResponse = new StoreResponse();
                        mockStoreResponse.Headers = new StoreResponseNameValueCollection()
                        {
                            { WFConstants.BackendHeaders.LSN, "100"},
                            { WFConstants.BackendHeaders.ActivityId, "ACTIVITYID1_1" },
                            { WFConstants.BackendHeaders.GlobalCommittedLSN, "90" },
                            { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            { HttpConstants.HttpHeaders.Continuation, "+RID:~9lALAKW5J-UBAAAAAAAAAA==#RT:1#TRC:1#ISV:2#IEO:65551#FPC:AQEAAAAAAAAAAwAAAAAAAAA=" }
                        };

                        return mockStoreResponse;
                    });

                // create a real session container - we don't need session for this test anyway
                ISessionContainer sessionContainer = new SessionContainer(string.Empty);

                // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
                StoreReader storeReader =
                    new StoreReader(mockTransportClient.Object,
                        addressSelector,
                        new AddressEnumerator(),
                        sessionContainer,
                        replicaValidationEnabled);

                // reads always go to read quorum (2) replicas
                int replicaCountToRead = 2;

                try
                {
                    IList<ReferenceCountedDisposable<StoreResult>> result = await storeReader.ReadMultipleReplicaAsync(
                        entity,
                        false /*includePrimary*/,
                        replicaCountToRead,
                        true /*requiresValidLSN*/ ,
                        false /*useSessionToken*/,
                        ReadMode.Any);

                    // make sure we got 2 responses from the store reader
                    Assert.IsTrue(result.Count == 2);
                }
                catch (BadRequestException be)
                {
                    int semicolonCount = continuationToken.Count(x => x == ';');
                    Assert.IsTrue(semicolonCount > 0 && semicolonCount < 3);
                    Assert.IsTrue(be.ToString().Contains(continuationToken));
                }
            }
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {

            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
            var mockAddressCache = GetMockAddressCache(addressInformation);

            AddressSelector addressSelector = new AddressSelector(mockAddressCache.Object, Protocol.Tcp);

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            Mock<IServiceConfigurationReaderExtension> mockServiceConfigReader = new Mock<IServiceConfigurationReaderExtension>();

            ConsistencyLevel consistencyLevel = (ConsistencyLevel)(-1);
            if (isConsistencyLevelOverriden)
            {
                _ = Enum.TryParse(overridenConsistencyLevelString, out consistencyLevel);
            }

            _ = Enum.TryParse(defaultConsistencyLevelString, out ConsistencyLevel defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.DefaultConsistencyLevel).Returns(defaultConsistencyLevel);
            mockServiceConfigReader.Setup(x => x.TryGetConsistencyLevel(It.IsAny<DocumentServiceRequest>(), out consistencyLevel))
                .Returns(isConsistencyLevelOverriden);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new Mock<IAuthorizationTokenProvider>();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            var mockTransportClient = GetMockTransportClientForGlobalStrongWrites(addressInformation, 0, false, false, false);
            StoreReader storeReader = new StoreReader(mockTransportClient, addressSelector, new AddressEnumerator(), sessionContainer, false);
            ConsistencyWriter consistencyWriter = new ConsistencyWriter(addressSelector, sessionContainer, mockTransportClient, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object, false, false);

            ReferenceCountedDisposable<StoreResult> newStoreResult = StoreResult.CreateForTesting(new TransportRequestStats());

            DocumentServiceRequest entity = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.SystemAll);
            Assert.AreEqual(expectedStrongWrite, consistencyWriter.ShouldPerformWriteBarrierForGlobalStrong(newStoreResult.Target, entity));
        }

        private QuorumReader PrepareQuorumReader(
            AddressSelector addressSelector,
            AddressInformation[] addressInformation,
            int responsesFailedCount,
            int lsn,
            int globalLsn,
            Action createAction,
            Action disposeAction)
        {
            // create objects for all the dependencies of the StoreReader
            Mock<TransportClient> mockTransportClient = new Mock<TransportClient>();

            for (int i = 0; i < addressInformation.Length; i++)
            {
                if (i < addressInformation.Length - responsesFailedCount)
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .ReturnsAsync(() => new StoreResponse()
                        {
                            ResponseBody = new TestMemoryStream()
                            {
                                DisposeAction = disposeAction
                            },
                            Headers = new DictionaryNameValueCollection(new NameValueCollection()
                            {
                                { WFConstants.BackendHeaders.LSN, lsn.ToString()},
                                { WFConstants.BackendHeaders.ActivityId, $"ACTIVITYID1_{i}" },
                                { WFConstants.BackendHeaders.GlobalCommittedLSN, globalLsn.ToString() },
                                { WFConstants.BackendHeaders.NumberOfReadRegions, "1" },
                            })
                        })
                        .Callback(() => createAction());
                }
                else
                {
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new Uri(addressInformation[i].PhysicalUri), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                    mockTransportClient.Setup(
                        client => client.InvokeResourceOperationAsync(
                            new TransportAddressUri(new Uri(addressInformation[i].PhysicalUri)), It.IsAny<DocumentServiceRequest>()))
                        .Throws(new Exception());
                }
            }

            // create a real session container - we don't need session for this test anyway
            ISessionContainer sessionContainer = new SessionContainer(string.Empty);

            // create store reader with mock transport client, real address selector (that has mock address cache), and real session container
            StoreReader storeReader = new(
                mockTransportClient.Object,
                addressSelector,
                new AddressEnumerator(),
                sessionContainer,
                false);

            Mock<IAuthorizationTokenProvider> mockAuthorizationTokenProvider = new();
            mockAuthorizationTokenProvider.Setup(provider => provider.AddSystemAuthorizationHeaderAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.FromResult(0));

            // setup max replica set size on the config reader
            ReplicationPolicy replicationPolicy = new();
            replicationPolicy.MaxReplicaSetSize = 4;
            Mock<IServiceConfigurationReader> mockServiceConfigReader = new();
            mockServiceConfigReader.SetupGet(x => x.UserReplicationPolicy).Returns(replicationPolicy);

            return new(mockTransportClient.Object, addressSelector, storeReader, mockServiceConfigReader.Object, mockAuthorizationTokenProvider.Object);
        }

        private sealed class TestMemoryStream : MemoryStream
        {
            public Action DisposeAction { get; set; }

            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                this.DisposeAction?.Invoke();
            }
        }

        internal sealed class TraceEventListener : TraceListener
        {
            public ConcurrentQueue<(string, object[])> Warnings { get; } = new ConcurrentQueue<(string, object[])>();

            public ConcurrentQueue<(string, object[])> Errors { get; } = new ConcurrentQueue<(string, object[])>();

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string format, params object[] args)
            {
                switch (eventType)
                {
                    case TraceEventType.Warning:
                        this.Warnings.Enqueue((format, args));
                        break;
                    case TraceEventType.Error:
                        this.Errors.Enqueue((format, args));
                        break;
                }
            }

            public override void TraceEvent(TraceEventCache eventCache, string source, TraceEventType eventType, int id, string message)
            {
                this.TraceEvent(eventCache, source, eventType, id, message, null);
            }

            public override void Write(string message)
            {
            }

            public override void WriteLine(string message)
            {
            }
        }

        [TestMethod]
        [Owner("dibilla")]
        [DataRow(true, "Strong", "Eventual", true)]
        [DataRow(false, "", "Eventual", false)]
        [DataRow(true, "Eventual", "Strong", false)]
        [DataRow(false, "", "Strong", true)]
        public void TestConsistencyLevelOverrideIsHonoredRequest(
            bool isConsistencyLevelOverriden,
            string overridenConsistencyLevelString,
            string defaultConsistencyLevelString,
            bool expectedStrongWrite)
        {
            AddressInformation[] addressInformation = GetMockAddressInformationDuringUpgrade();
           