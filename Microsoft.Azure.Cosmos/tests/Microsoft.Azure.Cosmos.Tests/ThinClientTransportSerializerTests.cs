//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Telemetry;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class ThinClientTransportSerializerTests
    {
        // A single base64-encoded RNTBD response representing an HTTP 201 (Created) in RNTBD format.
        private const string base64MockResponse =
            "9AEAAMkAAAAIvhHfD23jSaynaR+gyTZ3AAAAAQIAByFUaHUsIDEzIEZlYiAyMDI1IDE0OjI1OjI4LjAyNCBHTVQEAAgmACIwMDAwYWQzZS0wMDAwLTAyMDAtMDAwMC02N2FlNjRjMDAwMDAiDgAIVABkb2N1bWVudFNpemU9NTEyMDA7ZG9jdW1lbnRzU2l6ZT01MjQyODgwMDtkb2N1bWVudHNDb3VudD0tMTtjb2xsZWN0aW9uU2l6ZT01MjQyODgwMDsPAAhBAGRvY3VtZW50U2l6ZT0wO2RvY3VtZW50c1NpemU9MTtkb2N1bWVudHNDb3VudD04O2NvbGxlY3Rpb25TaXplPTM7EAAHBDEuMTkTAAUKAAAAAAAAABUADgzDMAzDMBxAFwAIOgBkYnMvdGhpbi1jbGllbnQtdGVzdC1kYi9jb2xscy90aGluLWNsaWVudC10ZXN0LWNvbnRhaW5lci0xGAAIDABOSDF1QUo2QU5tMD0aAAUJAAAAAAAAAB4AAgMAAAAfAAIEAAAAIQAIAQAwJgACAQAAACkABQkAAAAAAAAAMAACAAAAADUAAgEAAAA6AAUKAAAAAAAAADsABQkAAAAAAAAAPgAIBQAtMSMxMFEADkjhehSuRxBAYwAIAQAweAAF//////////89AQAAeyJpZCI6IjNiMTFiNDM2LTViMTUtNGQwZS1iZWYwLWY1MzVmNjA0MTQxYyIsInBrIjoicGsiLCJuYW1lIjoiODM2MzI0NTA2IiwiZW1haWwiOiJhYmNAZGVmLmNvbSIsImJvZHkiOiJibGFibGEiLCJfcmlkIjoiTkgxdUFKNkFObTBKQUFBQUFBQUFBQT09IiwiX3NlbGYiOiJkYnMvTkgxdUFBPT0vY29sbHMvTkgxdUFKNkFObTA9L2RvY3MvTkgxdUFKNkFObTBKQUFBQUFBQUFBQT09LyIsIl9ldGFnIjoiXCIwMDAwYWQzZS0wMDAwLTAyMDAtMDAwMC02N2FlNjRjMDAwMDBcIiIsIl9hdHRhY2htZW50cyI6ImF0dGFjaG1lbnRzLyIsIl90cyI6MTczOTQ4MjMwNH0=";

        [TestMethod]
        public async Task SerializeProxyRequestAsync_ShouldThrowIfNoPartitionKeyInPointOperation()
        {
            // Arrange
            HttpRequestMessage message = new HttpRequestMessage
            {
                RequestUri = new Uri("https://localhost/dbs/TestDb/colls/TestColl/docs/TestDoc")
            };
            message.Headers.Add(ThinClientConstants.ProxyOperationType, OperationType.Read.ToString());
            message.Headers.Add(ThinClientConstants.ProxyResourceType, ResourceType.Document.ToString());
            message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());

            ThinClientTransportSerializer.BufferProviderWrapper bufferProvider = new();

            Mock<ISessionContainer> sessionContainerMock = new Mock<ISessionContainer>();
            Mock<IStoreModel> storeModelMock = new Mock<IStoreModel>();
            Mock<ICosmosAuthorizationTokenProvider> tokenProviderMock = new Mock<ICosmosAuthorizationTokenProvider>();
            Mock<IRetryPolicyFactory> retryPolicyFactoryMock = new Mock<IRetryPolicyFactory>();
            TelemetryToServiceHelper telemetry = null; // or mock if needed

            Mock<ClientCollectionCache> clientCollectionCacheMock = new Mock<ClientCollectionCache>(
                sessionContainerMock.Object,
                storeModelMock.Object,
                tokenProviderMock.Object,
                retryPolicyFactoryMock.Object,
                telemetry,
                true,
                null,
                null)
            {
                CallBase = true
            };

            clientCollectionCacheMock
              .Setup(c => c.ResolveCollectionAsync(
                  It.IsAny<DocumentServiceRequest>(),
                  It.IsAny<CancellationToken>(),
                  It.IsAny<ITrace>()))
              .ReturnsAsync(this.GetMockContainerProperties());

            // Act & Assert
            await Assert.ThrowsExceptionAsync<InternalServerErrorException>(
                () => ThinClientTransportSerializer.SerializeProxyRequestAsync(
                    bufferProvider,
                    "MockAccount",
                    clientCollectionCacheMock.Object,
                    message),
                "Expected an InternalServerErrorException for missing PartitionKey in point operation");
        }

        [TestMethod]
        public async Task SerializeProxyRequestAsync_ShouldNotThrowIfPartitionKeyProvided()
        {
            // Arrange
            HttpRequestMessage message = new HttpRequestMessage
            {
                Content = new StringContent("Test Body"),
                RequestUri = new Uri("https://localhost/dbs/TestDb/colls/TestColl/docs/TestDoc")
            };
            message.Headers.Add(ThinClientConstants.ProxyOperationType, OperationType.Read.ToString());
            message.Headers.Add(ThinClientConstants.ProxyResourceType, ResourceType.Document.ToString());
            message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.PartitionKey, "[\"SamplePk\"]");
            message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());

            ThinClientTransportSerializer.BufferProviderWrapper bufferProvider = new();

            Mock<ISessionContainer> sessionContainerMock = new Mock<ISessionContainer>();
            Mock<IStoreModel> storeModelMock = new Mock<IStoreModel>();
            Mock<ICosmosAuthorizationTokenProvider> tokenProviderMock = new Mock<ICosmosAuthorizationTokenProvider>();
            Mock<IRetryPolicyFactory> retryPolicyFactoryMock = new Mock<IRetryPolicyFactory>();
            TelemetryToServiceHelper telemetry = null;

            Mock<ClientCollectionCache> clientCollectionCacheMock = new Mock<ClientCollectionCache>(
                sessionContainerMock.Object,
                storeModelMock.Object,
                tokenProviderMock.Object,
                retryPolicyFactoryMock.Object,
                telemetry,
                true,
                null,
                null)
            {
                CallBase = true
            };

            clientCollectionCacheMock
                .Setup(c => c.ResolveCollectionAsync(
                    It.IsAny<DocumentServiceRequest>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<ITrace>()))
                .ReturnsAsync(this.GetMockContainerProperties());

            // Act
            Stream resultStream = await ThinClientTransportSerializer.SerializeProxyRequestAsync(
                bufferProvider,
                "MockAccount",
                clientCollectionCacheMock.Object,
                message);

            // Assert
            Assert.IsNotNull(resultStream, "Expected a valid stream result.");
            Assert.IsTrue(resultStream.Length > 0, "Stream should contain RNTBD-serialized bytes.");
        }

        [TestMethod]
        public async Task SerializeProxyRequestAsync_WithExistingCollectionRid_ShouldEncodeResolvedCollectionRid()
        {
            byte[] payload = await this.SerializeWithExtraHeadersAsync(
                new Dictionary<string, string>
                {
                    { WFConstants.BackendHeaders.CollectionRid, "ccZ1ANCszwk=" }
                });
            ProxyRequestTokens tokens = new ProxyRequestTokens(payload);

            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes(this.GetMockContainerProperties().ResourceId),
                tokens.GetRequiredBytes(RntbdConstants.RequestIdentifiers.CollectionRid));
        }

        [DataTestMethod]
        [DataRow(nameof(OperationType.Query), null, null, "05C1D0", "05C1E0", "05C1D0", "05C1E0",
            DisplayName = "Query: physical range fallback")]
        [DataRow(nameof(OperationType.Query), "05C1D8", "05C1DC", "05C1D0", "05C1E0", "05C1D8", "05C1DC",
            DisplayName = "Query: preserve narrower range and replace existing headers")]
        [DataRow(nameof(OperationType.Query), "05C1D8", "05C1D9", "05C1D0", "05C1E0", "05C1D8", "05C1D9",
            DisplayName = "Query: adjacent explicit bounds remain a range filter")]
        [DataRow(nameof(OperationType.Query), "", "05C1DC", "", "FF", "", "05C1DC",
            DisplayName = "Query: sub-range with empty minimum boundary")]
        [DataRow(nameof(OperationType.Query), "05C1D8", "FF", "", "FF", "05C1D8", "FF",
            DisplayName = "Query: sub-range ending at maximum boundary")]
        [DataRow(nameof(OperationType.Query), null, null, "", "FF", "", "FF",
            DisplayName = "Query: physical range fallback with empty minimum boundary")]
        [DataRow(nameof(OperationType.Query), "05C1D0", "05C1E0", "05C1D0", "05C1E0", "05C1D0", "05C1E0",
            DisplayName = "Query: physical range filtering is redundant")]
        [DataRow(nameof(OperationType.ReadFeed), null, null, "05C1D0", "05C1E0", "05C1D0", "05C1E0",
            DisplayName = "Incremental change feed: physical range fallback")]
        [DataRow(nameof(OperationType.ReadFeed), "05C1D8", "05C1DC", "05C1D0", "05C1E0", "05C1D8", "05C1DC",
            DisplayName = "Incremental change feed: preserve narrower range and replace existing headers")]
        [DataRow(nameof(OperationType.ReadFeed), "05C1D0", "05C1E0", "05C1D0", "05C1E0", "05C1D0", "05C1E0",
            DisplayName = "Incremental change feed: physical range filtering is redundant")]
        public async Task SerializeProxyRequestAsync_ShouldEncodeExpectedEpkRange(
            string operationName,
            string requestedMin,
            string requestedMax,
            string physicalMin,
            string physicalMax,
            string expectedMin,
            string expectedMax)
        {
            OperationType operationType = Enum.Parse<OperationType>(operationName);
            using HttpRequestMessage message = new HttpRequestMessage
            {
                Content = operationType == OperationType.Query
                    ? new StringContent("{\"query\":\"SELECT * FROM c\"}")
                    : null,
                RequestUri = new Uri("https://localhost/dbs/TestDb/colls/TestColl/docs")
            };
            message.Headers.Add(ThinClientConstants.ProxyOperationType, operationType.ToString());
            message.Headers.Add(ThinClientConstants.ProxyResourceType, ResourceType.Document.ToString());
            message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
            message.Headers.TryAddWithoutValidation(ThinClientConstants.ProxyStartEpk, physicalMin);
            message.Headers.TryAddWithoutValidation(ThinClientConstants.ProxyEndEpk, physicalMax);

            if (operationType == OperationType.ReadFeed)
            {
                message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.A_IM, HttpConstants.A_IMHeaderValues.IncrementalFeed);
            }

            if (requestedMin != null)
            {
                message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.ReadFeedKeyType, "EffectivePartitionKeyRange");
                message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.StartEpk, requestedMin);
                message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.EndEpk, requestedMax);
            }

            Mock<ClientCollectionCache> clientCollectionCacheMock = this.CreateClientCollectionCacheMock();

            using Stream resultStream = await ThinClientTransportSerializer.SerializeProxyRequestAsync(
                new ThinClientTransportSerializer.BufferProviderWrapper(),
                "MockAccount",
                clientCollectionCacheMock.Object,
                message);

            using MemoryStream serializedStream = new MemoryStream();
            await resultStream.CopyToAsync(serializedStream);
            ProxyRequestTokens tokens = new ProxyRequestTokens(serializedStream.ToArray());

            bool backendFilterRequired = requestedMin != null
                && (requestedMin != physicalMin || requestedMax != physicalMax);
            RntbdToken readKeyType = tokens.Get(RntbdConstants.RequestIdentifiers.ReadFeedKeyType);
            Assert.AreEqual(backendFilterRequired, readKeyType.isPresent, "Proxy routing alone must not select backend filtering.");
            if (backendFilterRequired)
            {
                Assert.AreEqual((byte)3, readKeyType.value.valueByte);
            }

            CollectionAssert.AreEqual(
                Convert.FromHexString(expectedMin),
                tokens.GetRequiredBytes(RntbdConstants.RequestIdentifiers.StartEpkHash));
            CollectionAssert.AreEqual(
                Convert.FromHexString(expectedMax),
                tokens.GetRequiredBytes(RntbdConstants.RequestIdentifiers.EndEpkHash));
            RntbdToken startEpk = tokens.Get(RntbdConstants.RequestIdentifiers.StartEpk);
            Assert.AreEqual(backendFilterRequired && expectedMin.Length != 0, startEpk.isPresent);
            if (startEpk.isPresent)
            {
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(expectedMin), startEpk.value.valueBytes.ToArray());
            }

            RntbdToken endEpk = tokens.Get(RntbdConstants.RequestIdentifiers.EndEpk);
            Assert.AreEqual(backendFilterRequired, endEpk.isPresent);
            if (backendFilterRequired)
            {
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(expectedMax), endEpk.value.valueBytes.ToArray());
            }
        }

        [DataTestMethod]
        [DataRow(nameof(OperationType.Query))]
        [DataRow(nameof(OperationType.ReadFeed))]
        [DataRow(nameof(OperationType.Read))]
        public async Task RoutingCompleteKeyUsesProxyEpkWithoutBackendRangeAsync(string operation)
        {
            using HttpRequestMessage message = new HttpRequestMessage(HttpMethod.Post, "https://localhost/dbs/TestDb/colls/TestColl/docs")
            {
                Content = new StringContent("{\"query\":\"SELECT VALUE COUNT(1) FROM c\"}")
            };
            message.Headers.Add(ThinClientConstants.ProxyOperationType, operation);
            message.Headers.Add(ThinClientConstants.ProxyResourceType, ResourceType.Document.ToString());
            message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
            message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.PartitionKey, "[\"SamplePk\"]");
            message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.PartitionKeyRangeId, "7");
            message.Headers.TryAddWithoutValidation(ThinClientConstants.ProxyStartEpk, "");
            message.Headers.TryAddWithoutValidation(ThinClientConstants.ProxyEndEpk, "FF");

            using Stream serialized = await ThinClientTransportSerializer.SerializeProxyRequestAsync(
                new ThinClientTransportSerializer.BufferProviderWrapper(), "MockAccount", this.CreateClientCollectionCacheMock().Object, message);
            using MemoryStream copy = new MemoryStream();
            await serialized.CopyToAsync(copy);
            ProxyRequestTokens tokens = new ProxyRequestTokens(copy.ToArray());
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("[\"SamplePk\"]"),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x002B));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("7"),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x002C));
            Assert.IsTrue(tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x005A).Length > 0);
            foreach (ushort absent in new ushort[] { 0x0062, 0x0063, 0x0064, 0x00D2, 0x00D3 })
            {
                Assert.IsFalse(tokens.Get((RntbdConstants.RequestIdentifiers)absent).isPresent, $"Unexpected token 0x{absent:X4}.");
            }
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public async Task RoutingPartialKeyPreservesPpkFallbackAndProxyHashesAsync(int physicalRelation)
        {
            ContainerProperties properties = this.GetMockContainerProperties();
            properties.PartitionKeyPaths = new[] { "/tenantId", "/id" };
            Documents.Routing.Range<string> prefix = new PartitionKeyBuilder().Add("abc").Build()
                .InternalKey.GetEPKRangeForPrefixPartitionKey(properties.PartitionKey);
            string physicalMin = physicalRelation == 1 ? prefix.Min : "";
            string physicalMax = physicalRelation switch
            {
                1 => prefix.Max,
                2 => prefix.Min + "80",
                _ => "FF",
            };
            ProxyRequestTokens tokens = await this.SerializeRangeFeedAsync(
                new Dictionary<string, string>
                {
                    { "x-ms-documentdb-partialpartitionkey", "[\"abc\"]" },
                    { HttpConstants.HttpHeaders.StartEpk, prefix.Min },
                    { HttpConstants.HttpHeaders.EndEpk, prefix.Max },
                    { HttpConstants.HttpHeaders.ReadFeedKeyType, "EffectivePartitionKeyRange" },
                },
                properties, physicalMin, physicalMax);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("[\"abc\"]"),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x0108));
            tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x002C);
            CollectionAssert.AreEqual(Convert.FromHexString(physicalMin),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x00D2));
            CollectionAssert.AreEqual(Convert.FromHexString(physicalMax),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x00D3));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(prefix.Min),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x0062));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(prefix.Max),
                tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x0063));
            Assert.AreEqual((byte)3, tokens.Get((RntbdConstants.RequestIdentifiers)0x0064).value.valueByte);
            foreach (ushort absent in new ushort[] { 0x002B, 0x005A })
            {
                Assert.IsFalse(tokens.Get((RntbdConstants.RequestIdentifiers)absent).isPresent, $"Unexpected token 0x{absent:X4}.");
            }
        }

        [DataTestMethod]
        [DataRow(true, false, "EffectivePartitionKeyRange")]
        [DataRow(false, true, "EffectivePartitionKeyRange")]
        [DataRow(true, true, null)]
        [DataRow(true, true, "EffectivePartitionKey")]
        [DataRow(true, true, "unrecognized-key-type")]
        public async Task RoutingRawRangeCompatibilityDoesNotAddClientRejectionAsync(bool start, bool end, string keyType)
        {
            Dictionary<string, string> headers = new Dictionary<string, string>();
            if (start)
            {
                headers.Add(HttpConstants.HttpHeaders.StartEpk, "05C1D8");
            }

            if (end)
            {
                headers.Add(HttpConstants.HttpHeaders.EndEpk, "05C1DC");
            }

            if (keyType != null)
            {
                headers.Add(HttpConstants.HttpHeaders.ReadFeedKeyType, keyType);
            }

            ProxyRequestTokens tokens = await this.SerializeRangeFeedAsync(headers);
            tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x002C);
            tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x00D2);
            tokens.GetRequiredBytes((RntbdConstants.RequestIdentifiers)0x00D3);
        }

        private async Task<ProxyRequestTokens> SerializeRangeFeedAsync(
            IDictionary<string, string> headers,
            ContainerProperties properties = null,
            string physicalMin = "05C1D0",
            string physicalMax = "05C1E0")
        {
            using HttpRequestMessage message = new HttpRequestMessage(HttpMethod.Post, "https://localhost/dbs/TestDb/colls/TestColl/docs")
            {
                Content = new StringContent("{\"query\":\"SELECT VALUE COUNT(1) FROM c\"}")
            };
            message.Headers.Add(ThinClientConstants.ProxyOperationType, OperationType.Query.ToString());
            message.Headers.Add(ThinClientConstants.ProxyResourceType, ResourceType.Document.ToString());
            message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());
            message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.PartitionKeyRangeId, "7");
            message.Headers.TryAddWithoutValidation(ThinClientConstants.ProxyStartEpk, physicalMin);
            message.Headers.TryAddWithoutValidation(ThinClientConstants.ProxyEndEpk, physicalMax);
            foreach (KeyValuePair<string, string> header in headers)
            {
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            Mock<ClientCollectionCache> cache = this.CreateClientCollectionCacheMock();
            cache.Setup(value => value.ResolveCollectionAsync(
                It.IsAny<DocumentServiceRequest>(), It.IsAny<CancellationToken>(), It.IsAny<ITrace>()))
                .ReturnsAsync(properties ?? this.GetMockContainerProperties());
            using Stream serialized = await ThinClientTransportSerializer.SerializeProxyRequestAsync(
                new ThinClientTransportSerializer.BufferProviderWrapper(), "MockAccount", cache.Object, message);
            using MemoryStream copy = new MemoryStream();
            await serialized.CopyToAsync(copy);
            return new ProxyRequestTokens(copy.ToArray());
        }

        private sealed class ProxyRequestTokens : RntbdTokenStream<RntbdConstants.RequestIdentifiers>
        {
            public ProxyRequestTokens(byte[] serialized)
            {
                // Proxy requests omit the replica path and transport request ID required by direct requests.
                this.tokens = new RntbdConstants.Request().tokens
                    .Select(token => token == null ? null : new RntbdToken(false, token.GetTokenType(), token.GetTokenIdentifier()))
                    .ToArray();

                int headerLength = BitConverter.ToInt32(serialized, 0);
                Rntbd.BytesDeserializer reader = new Rntbd.BytesDeserializer(serialized, headerLength);
                reader.ReadBytes(24);
                this.ParseFrom(ref reader);
            }

            public override int RequiredTokenCount => 0;

            public RntbdToken Get(RntbdConstants.RequestIdentifiers identifier) => this.tokens[(int)identifier];

            public byte[] GetRequiredBytes(RntbdConstants.RequestIdentifiers identifier)
            {
                RntbdToken token = this.Get(identifier);
                Assert.IsTrue(token.isPresent, $"Missing token: {identifier}");
                return token.value.valueBytes.ToArray();
            }
        }

        [TestMethod]
        public void GetEffectivePartitionKeyHash_ShouldReturnHash()
        {
            // Arrange
            string pkJson = "[\"TestValue\"]";

            // Act
            string epkHash = ThinClientTransportSerializer.GetEffectivePartitionKeyHash(
                pkJson,
                this.GetMockContainerProperties().PartitionKey);

            // Assert
            Assert.IsNotNull(epkHash, "EPK hash should not be null for a valid JSON partition key.");
            Assert.IsTrue(epkHash.Length > 0, "EPK hash should have a non-empty value.");
        }

        [TestMethod]
        public async Task ConvertProxyResponseAsync_ShouldThrowIfStatusMismatch()
        {
            // Arrange
            HttpResponseMessage httpResponse = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Convert.FromBase64String(base64MockResponse))
            };

            // Act & Assert
            await Assert.ThrowsExceptionAsync<InternalServerErrorException>(() =>
                ThinClientTransportSerializer.ConvertProxyResponseAsync(httpResponse));
        }

        [TestMethod]
        public async Task ConvertProxyResponseAsync_ShouldReturnHttpResponse_WhenValid()
        {
            // Arrange
            HttpResponseMessage httpResponse = new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new ByteArrayContent(Convert.FromBase64String(base64MockResponse))
            };

            // Act
            HttpResponseMessage converted = await ThinClientTransportSerializer.ConvertProxyResponseAsync(httpResponse);

            // Assert
            Assert.AreEqual(HttpStatusCode.Created, converted.StatusCode, "Expected matched 201 status code.");
            Assert.IsNotNull(converted.Content, "Converted response should have content.");

            Assert.IsTrue(
                converted.Headers.Any(h => h.Key == ThinClientConstants.RoutedViaProxy),
                "Expected 'x-ms-thinclient-route-via-proxy' header to be set in the converted response.");
        }

        private ContainerProperties GetMockContainerProperties()
        {
            ContainerProperties containerProperties = new ContainerProperties
            {
                PartitionKey = new PartitionKeyDefinition
                {
                    Paths = new Collection<string> { "/pk" }
                }
            };

            typeof(ContainerProperties)
                .GetProperty("ResourceId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?.SetValue(containerProperties, "-Jlvm9pqHGk=");

            return containerProperties;
        }

        /// <summary>
        /// Verifies that when the <c>x-ms-cosmos-read-consistency-strategy</c> header is set on the
        /// outbound <see cref="HttpRequestMessage"/>, the RNTBD payload built by
        /// <see cref="ThinClientTransportSerializer.SerializeProxyRequestAsync"/> contains the
        /// corresponding RNTBD token. Token layout for byte-typed RNTBD identifiers is
        /// <c>[identifier (uint16 LE)][type (1 byte)][value (1 byte)]</c>. ReadConsistencyStrategy
        /// has identifier <c>254</c> (<c>0x00FE</c>) and type <c>Byte</c> (<c>0x00</c>).
        /// </summary>
        [TestMethod]
        [DataRow("Eventual", (byte)1, DisplayName = "Eventual -> 1")]
        [DataRow("Session", (byte)2, DisplayName = "Session -> 2")]
        [DataRow("LatestCommitted", (byte)3, DisplayName = "LatestCommitted -> 3")]
        [DataRow("GlobalStrong", (byte)4, DisplayName = "GlobalStrong -> 4")]
        public async Task SerializeProxyRequestAsync_ShouldEncodeReadConsistencyStrategy(string strategyName, byte expectedRntbdValue)
        {
            byte[] payload = await this.SerializeWithExtraHeadersAsync(
                new Dictionary<string, string>
                {
                    { HttpConstants.HttpHeaders.ReadConsistencyStrategy, strategyName }
                });

            byte[] expectedToken = { 0xFE, 0x00, 0x00, expectedRntbdValue };

            Assert.IsTrue(
                ContainsSequence(payload, expectedToken),
                $"Expected to find ReadConsistencyStrategy RNTBD token bytes [FE 00 00 {expectedRntbdValue:X2}] for strategy '{strategyName}' in the serialized proxy request payload.");
        }

        private async Task<byte[]> SerializeWithExtraHeadersAsync(IDictionary<string, string> extraHeaders)
        {
            HttpRequestMessage message = new HttpRequestMessage
            {
                Content = new StringContent("{\"id\":\"item\"}"),
                RequestUri = new Uri("https://localhost/dbs/TestDb/colls/TestColl/docs/TestDoc")
            };
            message.Headers.Add(ThinClientConstants.ProxyOperationType, OperationType.Read.ToString());
            message.Headers.Add(ThinClientConstants.ProxyResourceType, ResourceType.Document.ToString());
            message.Headers.TryAddWithoutValidation(HttpConstants.HttpHeaders.PartitionKey, "[\"SamplePk\"]");
            message.Headers.Add(HttpConstants.HttpHeaders.ActivityId, Guid.NewGuid().ToString());

            foreach (KeyValuePair<string, string> header in extraHeaders)
            {
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            Mock<ClientCollectionCache> clientCollectionCacheMock = this.CreateClientCollectionCacheMock();

            ThinClientTransportSerializer.BufferProviderWrapper bufferProvider = new();

            using Stream resultStream = await ThinClientTransportSerializer.SerializeProxyRequestAsync(
                bufferProvider,
                "MockAccount",
                clientCollectionCacheMock.Object,
                message);

            Assert.IsTrue(resultStream.CanSeek, "Expected a seekable stream.");
            resultStream.Position = 0;

            using MemoryStream copy = new MemoryStream();
            await resultStream.CopyToAsync(copy);
            return copy.ToArray();
        }

        private Mock<ClientCollectionCache> CreateClientCollectionCacheMock()
        {
            Mock<ISessionContainer> sessionContainerMock = new Mock<ISessionContainer>();
            Mock<IStoreModel> storeModelMock = new Mock<IStoreModel>();
            Mock<ICosmosAuthorizationTokenProvider> tokenProviderMock = new Mock<ICosmosAuthorizationTokenProvider>();
            Mock<IRetryPolicyFactory> retryPolicyFactoryMock = new Mock<IRetryPolicyFactory>();
            TelemetryToServiceHelper telemetry = null;

            Mock<ClientCollectionCache> clientCollectionCacheMock = new Mock<ClientCollectionCache>(
                sessionContainerMock.Object,
                storeModelMock.Object,
                tokenProviderMock.Object,
                retryPolicyFactoryMock.Object,
                telemetry,
                true,
                null,
                null)
            {
                CallBase = true
            };

            clientCollectionCacheMock
                .Setup(c => c.ResolveCollectionAsync(
                    It.IsAny<DocumentServiceRequest>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<ITrace>()))
                .ReturnsAsync(this.GetMockContainerProperties());

            return clientCollectionCacheMock;
        }

        private static bool ContainsSequence(byte[] haystack, byte[] needle)
        {
            if (haystack == null || needle == null || needle.Length == 0 || haystack.Length < needle.Length)
            {
                return false;
            }

            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }
            }

            return false;
        }

    }
}
