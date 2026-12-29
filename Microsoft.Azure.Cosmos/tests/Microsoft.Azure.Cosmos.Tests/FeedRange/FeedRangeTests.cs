//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.FeedRange
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Microsoft.Azure.Cosmos.Routing;
    using Moq;
    using Microsoft.Azure.Cosmos.Tracing;
    using Newtonsoft.Json;
    using System.Text;
    using System.IO;
    using System.Net.Http;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class FeedRangeTests
    {
        [TestMethod]
        public void FeedRangeEPK_Range()
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("AA", "BB", true, false);
            FeedRangeEpk feedRangeEPK = new FeedRangeEpk(range);
            Assert.AreEqual(range, feedRangeEPK.Range);
        }

        [TestMethod]
        public void FeedRangeEPK_TryCreateFromPartialPartitionKey()
        {
            Documents.PartitionKeyDefinition partitionKeyDefinition =
                new Documents.PartitionKeyDefinition
                {
                    Kind = Documents.PartitionKind.MultiHash,
                };
            partitionKeyDefinition.Paths.Add("/tenant");
            partitionKeyDefinition.Paths.Add("/user");
            PartitionKey partialPartitionKey = new PartitionKeyBuilder()
                .Add("tenant-a")
                .Build();

            bool created = FeedRangeEpk.TryCreateFromPartialPartitionKey(
                new FeedRangePartitionKey(partialPartitionKey),
                partitionKeyDefinition,
                out FeedRangeEpk feedRangeEpk);

            Assert.IsTrue(created);
            Assert.IsNotNull(feedRangeEpk);
            Assert.AreEqual(
                partialPartitionKey.InternalKey.GetEPKRangeForPrefixPartitionKey(
                    partitionKeyDefinition),
                feedRangeEpk.Range);
        }

        [TestMethod]
        public void FeedRangeEPK_TryCreateFromCompletePartitionKeyReturnsNull()
        {
            Documents.PartitionKeyDefinition partitionKeyDefinition =
                new Documents.PartitionKeyDefinition
                {
                    Kind = Documents.PartitionKind.MultiHash,
                };
            partitionKeyDefinition.Paths.Add("/tenant");
            partitionKeyDefinition.Paths.Add("/user");
            PartitionKey partitionKey = new PartitionKeyBuilder()
                .Add("tenant-a")
                .Add("user-a")
                .Build();

            bool created = FeedRangeEpk.TryCreateFromPartialPartitionKey(
                new FeedRangePartitionKey(partitionKey),
                partitionKeyDefinition,
                out FeedRangeEpk feedRangeEpk);

            Assert.IsFalse(created);
            Assert.IsNull(feedRangeEpk);
        }

        [DataTestMethod]
        [DataRow(true, "AA00", "DD000")]
        [DataRow(false, "AA000", "DD00")]
        public void FeedRangeEPK_GetClippedRange(
            bool useLengthAwareRangeComparer,
            string expectedMin,
            string expectedMax)
        {
            FeedRangeEpk parentFeedRange = new FeedRangeEpk(
                new Documents.Routing.Range<string>("AA000", "DD00", true, false));

            FeedRangeEpk clippedRange = parentFeedRange.GetClippedRange(
                new Documents.Routing.Range<string>("AA00", "DD000", true, false),
                useLengthAwareRangeComparer);

            Assert.AreEqual(expectedMin, clippedRange.Range.Min);
            Assert.AreEqual(expectedMax, clippedRange.Range.Max);
        }

        [TestMethod]
        public void FeedRangePK_PK()
        {
            PartitionKey partitionKey = new PartitionKey("test");
            FeedRangePartitionKey feedRangePartitionKey = new FeedRangePartitionKey(partitionKey);
            Assert.AreEqual(partitionKey, feedRangePartitionKey.PartitionKey);
        }

        [TestMethod]
        public void FeedRangePKRangeId_PKRange()
        {
            string pkRangeId = Guid.NewGuid().ToString();
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(pkRangeId);
            Assert.AreEqual(pkRangeId, feedRangePartitionKeyRange.PartitionKeyRangeId);
        }

        [TestMethod]
        public async Task FeedRangeEPK_GetEffectiveRangesAsync()
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("AA", "BB", true, false);
            FeedRangeEpk FeedRangeEpk = new FeedRangeEpk(range);
            List<Documents.Routing.Range<string>> ranges = await FeedRangeEpk.GetEffectiveRangesAsync(Mock.Of<IRoutingMapProvider>(), null, null, NoOpTrace.Singleton);
            Assert.AreEqual(1, ranges.Count);
            Assert.AreEqual(range, ranges[0]);
        }

        [TestMethod]
        public async Task FeedRangePK_GetEffectiveRangesAsync()
        {
            Documents.PartitionKeyDefinition partitionKeyDefinition = new Documents.PartitionKeyDefinition();
            partitionKeyDefinition.Paths.Add("/id");
            PartitionKey partitionKey = new PartitionKey("test");
            FeedRangePartitionKey feedRangePartitionKey = new FeedRangePartitionKey(partitionKey);
            Documents.Routing.Range<string> range = Documents.Routing.Range<string>.GetPointRange(partitionKey.InternalKey.GetEffectivePartitionKeyString(partitionKeyDefinition));
            List<Documents.Routing.Range<string>> ranges = await feedRangePartitionKey.GetEffectiveRangesAsync(Mock.Of<IRoutingMapProvider>(), null, partitionKeyDefinition, NoOpTrace.Singleton);
            Assert.AreEqual(1, ranges.Count);
            Assert.AreEqual(range, ranges[0]);
        }

        [TestMethod]
        public async Task FeedRangePKRangeId_GetEffectiveRangesAsync()
        {
            Documents.PartitionKeyRange partitionKeyRange = new Documents.PartitionKeyRange() { Id = Guid.NewGuid().ToString(), MinInclusive = "AA", MaxExclusive = "BB" };
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(partitionKeyRange.Id);
            IRoutingMapProvider routingProvider = Mock.Of<IRoutingMapProvider>();
            Mock.Get(routingProvider)
                .Setup(f => f.TryGetPartitionKeyRangeByIdAsync(It.IsAny<string>(), It.Is<string>(s => s == partitionKeyRange.Id), It.IsAny<ITrace>(), It.IsAny<bool>()))
                .ReturnsAsync(partitionKeyRange);
            List<Documents.Routing.Range<string>> ranges = await feedRangePartitionKeyRange.GetEffectiveRangesAsync(routingProvider, null, null, NoOpTrace.Singleton);
            Assert.AreEqual(1, ranges.Count);
            Assert.AreEqual(partitionKeyRange.ToRange().Min, ranges[0].Min);
            Assert.AreEqual(partitionKeyRange.ToRange().Max, ranges[0].Max);
            Mock.Get(routingProvider)
                .Verify(f => f.TryGetPartitionKeyRangeByIdAsync(It.IsAny<string>(), It.Is<string>(s => s == partitionKeyRange.Id), It.IsAny<ITrace>(), It.IsAny<bool>()), Times.Once);
        }

        [TestMethod]
        public async Task FeedRangePKRangeId_GetEffectiveRangesAsync_Refresh()
        {
            Documents.PartitionKeyRange partitionKeyRange = new Documents.PartitionKeyRange() { Id = Guid.NewGuid().ToString(), MinInclusive = "AA", MaxExclusive = "BB" };
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(partitionKeyRange.Id);
            IRoutingMapProvider routingProvider = Mock.Of<IRoutingMapProvider>();
            Mock.Get(routingProvider)
                .SetupSequence(f => f.TryGetPartitionKeyRangeByIdAsync(It.IsAny<string>(), It.Is<string>(s => s == partitionKeyRange.Id), It.IsAny<ITrace>(), It.IsAny<bool>()))
                .ReturnsAsync(null)
                .ReturnsAsync(partitionKeyRange);
            List<Documents.Routing.Range<string>> ranges = await feedRangePartitionKeyRange.GetEffectiveRangesAsync(routingProvider, null, null, NoOpTrace.Singleton);
            Assert.AreEqual(1, ranges.Count);
            Assert.AreEqual(partitionKeyRange.ToRange().Min, ranges[0].Min);
            Assert.AreEqual(partitionKeyRange.ToRange().Max, ranges[0].Max);
            Mock.Get(routingProvider)
                .Verify(f => f.TryGetPartitionKeyRangeByIdAsync(It.IsAny<string>(), It.Is<string>(s => s == partitionKeyRange.Id), It.IsAny<ITrace>(), It.IsAny<bool>()), Times.Exactly(2));
        }

        [TestMethod]
        public async Task FeedRangePKRangeId_GetEffectiveRangesAsync_Null()
        {
            Documents.PartitionKeyRange partitionKeyRange = new Documents.PartitionKeyRange() { Id = Guid.NewGuid().ToString(), MinInclusive = "AA", MaxExclusive = "BB" };
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(partitionKeyRange.Id);
            IRoutingMapProvider routingProvider = Mock.Of<IRoutingMapProvider>();
            Mock.Get(routingProvider)
                .SetupSequence(f => f.TryGetPartitionKeyRangeByIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ITrace>(), It.Is<bool>(b => true)))
                .ReturnsAsync((Documents.PartitionKeyRange)null)
                .ReturnsAsync((Documents.PartitionKeyRange)null);
            CosmosException exception = await Assert.ThrowsExceptionAsync<CosmosException>(() => feedRangePartitionKeyRange.GetEffectiveRangesAsync(routingProvider, null, null, NoOpTrace.Singleton));
            Assert.AreEqual(HttpStatusCode.Gone, exception.StatusCode);
            Assert.AreEqual((int)Documents.SubStatusCodes.PartitionKeyRangeGone, exception.SubStatusCode);
        }

        [TestMethod]
        public async Task FeedRangeEPK_GetPartitionKeyRangesAsync()
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("AA", "BB", true, false);
            Documents.PartitionKeyRange partitionKeyRange = new Documents.PartitionKeyRange() { Id = Guid.NewGuid().ToString(), MinInclusive = range.Min, MaxExclusive = range.Max };
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(partitionKeyRange.Id);
            IRoutingMapProvider routingProvider = Mock.Of<IRoutingMapProvider>();
            Mock.Get(routingProvider)
                .Setup(f => f.TryGetOverlappingRangesAsync(It.IsAny<string>(), It.Is<Documents.Routing.Range<string>>(s => s == range), It.IsAny<ITrace>(), It.IsAny<bool>()))
                .ReturnsAsync(new List<Documents.PartitionKeyRange>() { partitionKeyRange });

            FeedRangeEpk FeedRangeEpk = new FeedRangeEpk(range);
            IEnumerable<string> pkRanges = await FeedRangeEpk.GetPartitionKeyRangesAsync(routingProvider, null, null, default, NoOpTrace.Singleton);
            Assert.AreEqual(1, pkRanges.Count());
            Assert.AreEqual(partitionKeyRange.Id, pkRanges.First());
        }

        [TestMethod]
        public async Task FeedRangePK_GetPartitionKeyRangesAsync()
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("AA", "BB", true, false);
            Documents.PartitionKeyRange partitionKeyRange = new Documents.PartitionKeyRange() { Id = Guid.NewGuid().ToString(), MinInclusive = range.Min, MaxExclusive = range.Max };
            Documents.PartitionKeyDefinition partitionKeyDefinition = new Documents.PartitionKeyDefinition();
            partitionKeyDefinition.Paths.Add("/id");
            PartitionKey partitionKey = new PartitionKey("test");
            IRoutingMapProvider routingProvider = Mock.Of<IRoutingMapProvider>();
            Mock.Get(routingProvider)
                .Setup(f => f.TryGetOverlappingRangesAsync(It.IsAny<string>(), It.IsAny<Documents.Routing.Range<string>>(), It.IsAny<ITrace>(), It.IsAny<bool>()))
                .ReturnsAsync(new List<Documents.PartitionKeyRange>() { partitionKeyRange });

            FeedRangePartitionKey feedRangePartitionKey = new FeedRangePartitionKey(partitionKey);
            IEnumerable<string> pkRanges = await feedRangePartitionKey.GetPartitionKeyRangesAsync(routingProvider, null, partitionKeyDefinition, default, NoOpTrace.Singleton);
            Assert.AreEqual(1, pkRanges.Count());
            Assert.AreEqual(partitionKeyRange.Id, pkRanges.First());
        }

        [TestMethod]
        public async Task FeedRangePKRangeId_GetPartitionKeyRangesAsync()
        {
            Documents.PartitionKeyRange partitionKeyRange = new Documents.PartitionKeyRange() { Id = Guid.NewGuid().ToString(), MinInclusive = "AA", MaxExclusive = "BB" };
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(partitionKeyRange.Id);
            IEnumerable<string> pkRanges = await feedRangePartitionKeyRange.GetPartitionKeyRangesAsync(Mock.Of<IRoutingMapProvider>(), null, null, default, NoOpTrace.Singleton);
            Assert.AreEqual(1, pkRanges.Count());
            Assert.AreEqual(partitionKeyRange.Id, pkRanges.First());
        }

        [TestMethod]
        public void FeedRangeEPK_ToJsonFromJson()
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("AA", "BB", true, false);
            FeedRangeEpk feedRangeEpk = new FeedRangeEpk(range);
            string representation = feedRangeEpk.ToJsonString();
            FeedRangeEpk feedRangeEPKDeserialized = Cosmos.FeedRange.FromJsonString(representation) as FeedRangeEpk;
            Assert.IsNotNull(feedRangeEPKDeserialized);
            Assert.AreEqual(feedRangeEpk.Range.Min, feedRangeEPKDeserialized.Range.Min);
            Assert.AreEqual(feedRangeEpk.Range.Max, feedRangeEPKDeserialized.Range.Max);
        }

        [TestMethod]
        public void FeedRangePK_ToJsonFromJson()
        {
            PartitionKey partitionKey = new PartitionKey("test");
            FeedRangePartitionKey feedRangePartitionKey = new FeedRangePartitionKey(partitionKey);
            string representation = feedRangePartitionKey.ToJsonString();
            FeedRangePartitionKey feedRangePartitionKeyDeserialized = Cosmos.FeedRange.FromJsonString(representation) as FeedRangePartitionKey;
            Assert.IsNotNull(feedRangePartitionKeyDeserialized);
            Assert.AreEqual(feedRangePartitionKey.PartitionKey.ToJsonString(), feedRangePartitionKeyDeserialized.PartitionKey.ToJsonString());
        }

        [TestMethod]
        public void FeedRangePK_None_ToJsonFromJson()
        {
            FeedRangePartitionKey feedRange = new FeedRangePartitionKey(PartitionKey.None);
            string range = feedRange.ToJsonString();
            FeedRangePartitionKey other = Cosmos.FeedRange.FromJsonString(range) as FeedRangePartitionKey;
            Assert.AreEqual(feedRange.PartitionKey, other.PartitionKey);

            PartitionKey partitionKeyStringNone = new PartitionKey("None");
            FeedRangePartitionKey withNoneAsValue = new FeedRangePartitionKey(partitionKeyStringNone);
            string withNoneAsValueAsString = withNoneAsValue.ToJsonString();
            Assert.AreNotEqual(range, withNoneAsValueAsString);
            FeedRangePartitionKey withNoneAsValueAsStringDeserialized = Cosmos.FeedRange.FromJsonString(withNoneAsValueAsString) as FeedRangePartitionKey;
            Assert.AreNotEqual(feedRange.PartitionKey, withNoneAsValueAsStringDeserialized.PartitionKey);
            Assert.AreEqual(partitionKeyStringNone, withNoneAsValueAsStringDeserialized.PartitionKey);
        }

        [TestMethod]
        public void FeedRangePK_Null_ToJsonFromJson()
        {
            FeedRangePartitionKey feedRange = new FeedRangePartitionKey(PartitionKey.Null);
            string range = feedRange.ToJsonString();
            FeedRangePartitionKey other = Cosmos.FeedRange.FromJsonString(range) as FeedRangePartitionKey;
            Assert.AreEqual(feedRange.PartitionKey, other.PartitionKey);
        }

        [TestMethod]
        public void FeedRangePKRangeId_ToJsonFromJson()
        {
            string pkRangeId = Guid.NewGuid().ToString();
            FeedRangePartitionKeyRange feedRangePartitionKeyRange = new FeedRangePartitionKeyRange(pkRangeId);
            string representation = feedRangePartitionKeyRange.ToJsonString();
            FeedRangePartitionKeyRange feedRangePartitionKeyRangeDeserialized = Cosmos.FeedRange.FromJsonString(representation) as FeedRangePartitionKeyRange;
            Assert.IsNotNull(feedRangePartitionKeyRangeDeserialized);
            Assert.AreEqual(feedRangePartitionKeyRange.PartitionKeyRangeId, feedRangePartitionKeyRangeDeserialized.PartitionKeyRangeId);
        }

        /// <summary>
        /// Upon failures in PartitionKeyRanges calls, the failure should be a CosmosException
        /// </summary>
        [TestMethod]
        public async Task GetFeedRangesThrowsCosmosException()
        {
            Mock<IHttpHandler> mockHttpHandler = new Mock<IHttpHandler>();
            Uri endpoint = MockSetupsHelper.SetupSingleRegionAccount(
                "mockAccountInfo",
                consistencyLevel: ConsistencyLevel.Session,
                mockHttpHandler,
                out string primaryRegionEndpoint);

            string databaseName = "mockDbName";
            string containerName = "mockContainerName";
            string containerRid = "ccZ1ANCszwk=";
            Documents.ResourceId cRid = Documents.ResourceId.Parse(containerRid);
            MockSetupsHelper.SetupContainerProperties(
                mockHttpHandler: mockHttpHandler,
                regionEndpoint: primaryRegionEndpoint,
                databaseName: databaseName,
                containerName: containerName,
                containerRid: containerRid);

            // Return a 503 on PKRange call
            bool invokedPkRanges = false;
            Uri partitionKeyUri = new Uri($"{primaryRegionEndpoint}/dbs/{cRid.DatabaseId}/colls/{cRid.DocumentCollectionId}/pkranges");
            mockHttpHandler.Setup(x => x.SendAsync(It.Is<HttpRequestMessage>(x => x.RequestUri == partitionKeyUri), It.IsAny<CancellationToken>()))
              .Returns(() => Task.FromResult(new HttpResponseMessage()
              {
                  StatusCode = HttpStatusCode.ServiceUnavailable,
                  Content = new StringContent("ServiceUnavailable")
              }))
              .Callback(() => invokedPkRanges = true);

            CosmosClientOptions cosmosClientOptions = new CosmosClientOptions()
            {
                ConsistencyLevel = Cosmos.ConsistencyLevel.Session,
                HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
            };

            using (CosmosClient customClient = new CosmosClient(
                   endpoint.ToString(),
                   Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                   cosmosClientOptions))
            {
                Container container = customClient.GetContainer(databaseName, containerName);
                CosmosException ex = await Assert.ThrowsExceptionAsync<CosmosException>(() => container.GetFeedRangesAsync(CancellationToken.None));
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
                Assert.IsTrue(invokedPkRanges);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task GetFeedRangesAsync_UsesCachedRangesOrRefreshesIncrementally(bool forceRefreshOnColdCache)
        {
            const string databaseName = "mockDbName";
            const string containerName = "mockContainerName";
            const string containerRid = "ccZ1ANCszwk=";
            const string initialETag = "\"initial\"";
            const string firstSplitETag = "\"split-1\"";
            const string secondSplitETag = "\"split-2\"";
            Mock<IHttpHandler> mockHttpHandler = new Mock<IHttpHandler>();
            Uri endpoint = MockSetupsHelper.SetupSingleRegionAccount(
                "mockAccountInfo",
                consistencyLevel: ConsistencyLevel.Session,
                mockHttpHandler,
                out string primaryRegionEndpoint);
            MockSetupsHelper.SetupContainerProperties(
                mockHttpHandler, primaryRegionEndpoint, databaseName, containerName, containerRid);

            Documents.ResourceId rid = Documents.ResourceId.Parse(containerRid);
            Uri partitionKeyUri = new Uri($"{primaryRegionEndpoint}/dbs/{rid.DatabaseId}/colls/{rid.DocumentCollectionId}/pkranges");
            List<string> requestETags = new List<string>();
            mockHttpHandler
                .Setup(handler => handler.SendAsync(
                    It.Is<HttpRequestMessage>(request => request.RequestUri == partitionKeyUri),
                    It.IsAny<CancellationToken>()))
                .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
                {
                    requestETags.Add(request.Headers.TryGetValues(Documents.HttpConstants.HttpHeaders.IfNoneMatch, out IEnumerable<string> values)
                        ? values.Single()
                        : null);

                    HttpResponseMessage response = requestETags.Count switch
                    {
                        1 => CreatePage(initialETag, "{\"id\":\"0\",\"minInclusive\":\"\",\"maxExclusive\":\"FF\",\"parents\":[]}"),
                        2 => new HttpResponseMessage(HttpStatusCode.NotModified),
                        3 => new HttpResponseMessage(HttpStatusCode.NotModified),
                        4 => CreatePage(firstSplitETag, "{\"id\":\"1\",\"minInclusive\":\"\",\"maxExclusive\":\"80\",\"parents\":[\"0\"]}"),
                        5 => CreatePage(secondSplitETag, "{\"id\":\"2\",\"minInclusive\":\"80\",\"maxExclusive\":\"FF\",\"parents\":[\"0\"]}"),
                        6 => new HttpResponseMessage(HttpStatusCode.NotModified),
                        _ => throw new AssertFailedException("Unexpected partition key range request."),
                    };
                    return Task.FromResult(response);
                });

            using CosmosClient client = new CosmosClient(
                endpoint.ToString(),
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
                new CosmosClientOptions
                {
                    HttpClientFactory = () => new HttpClient(new HttpHandlerHelper(mockHttpHandler.Object)),
                });
            Container container = client.GetContainer(databaseName, containerName);
            IReadOnlyList<Cosmos.FeedRange> initialRanges = await container.GetFeedRangesAsync(forceRefreshOnColdCache, default);
            Assert.AreEqual(2, requestETags.Count, "The cold lookup must stop at the first 304.");
            Assert.AreEqual(FeedRangeEpk.FullRange.Range, ((FeedRangeEpk)initialRanges.Single()).Range);

            IReadOnlyList<Cosmos.FeedRange> cachedRanges = await container.GetFeedRangesAsync(forceRefresh: false, default);
            Assert.AreEqual(2, requestETags.Count, "A warm cache-first lookup must not call Gateway for partition key ranges.");
            Assert.AreEqual(initialRanges.Single().ToJsonString(), cachedRanges.Single().ToJsonString());

            IReadOnlyList<Cosmos.FeedRange> unchangedRanges = await container.GetFeedRangesAsync(default);
            Assert.AreEqual(3, requestETags.Count, "The existing overload must still refresh a warm cache.");
            Assert.AreEqual(initialRanges.Single().ToJsonString(), unchangedRanges.Single().ToJsonString());

            IReadOnlyList<Cosmos.FeedRange> splitRanges = await container.GetFeedRangesAsync(forceRefresh: true, default);
            CollectionAssert.AreEqual(
                new[] { null, initialETag, initialETag, initialETag, firstSplitETag, secondSplitETag },
                requestETags);
            CollectionAssert.AreEqual(
                new[]
                {
                    new Documents.Routing.Range<string>("", "80", true, false),
                    new Documents.Routing.Range<string>("80", "FF", true, false),
                },
                splitRanges.Cast<FeedRangeEpk>().Select(range => range.Range).ToArray());

            IReadOnlyList<Cosmos.FeedRange> cachedSplitRanges = await container.GetFeedRangesAsync(forceRefresh: false, default);
            Assert.AreEqual(6, requestETags.Count);
            CollectionAssert.AreEqual(
                splitRanges.Select(range => range.ToJsonString()).ToArray(),
                cachedSplitRanges.Select(range => range.ToJsonString()).ToArray());

            static HttpResponseMessage CreatePage(string eTag, string rangeJson)
            {
                HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"_rid\":\"{containerRid}\",\"PartitionKeyRanges\":[{rangeJson}],\"_count\":1}}"),
                };
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(eTag);
                return response;
            }
        }

        /// <summary>
        /// RangeJsonConverter accepts only (minInclusive=True, maxInclusive=False) combination
        ///     In its serialization its not including minInclusive, maxInclusive combination 
        ///     but on deserialization setting them to (true, false
        ///     
        /// All other combinations should throw an exception
        /// </summary>
        [TestMethod]
        [DataRow(false, true)]
        [DataRow(false, false)]
        [DataRow(true, true)]
        [DataRow(true, false)]
        [Owner("kirankk")]
        public void FeedRangeEpk_SerializationValidation(bool minInclusive, bool maxInclusive)
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("", "FF", minInclusive, maxInclusive);
            RangeJsonConverter rangeConverter = new RangeJsonConverter();

            using StringWriter sw = new StringWriter();
            using JsonWriter writer = new JsonTextWriter(sw);
            {
                JsonSerializer jsonSerializer = new JsonSerializer();
                rangeConverter.WriteJson(writer, range, jsonSerializer);
                writer.Flush();
                sw.Flush();

                JObject parsedJson = JObject.Parse(sw.ToString());
                Assert.AreEqual(true, parsedJson.ContainsKey("min"));
                Assert.AreEqual(string.Empty, parsedJson["min"]);
                Assert.AreEqual(true, parsedJson.ContainsKey("max"));
                Assert.AreEqual("FF", parsedJson["max"]);
                Assert.AreEqual(!minInclusive, parsedJson.ContainsKey("isMinInclusive"));
                Assert.AreEqual(maxInclusive, parsedJson.ContainsKey("isMaxInclusive"));
                if (!minInclusive)
                {
                    Assert.AreEqual(false, parsedJson["isMinInclusive"]);
                }

                if (maxInclusive)
                {
                    Assert.AreEqual(true, parsedJson["isMaxInclusive"]);
                }
            }
        }

        [TestMethod]
        [DataRow(false, true)]
        [DataRow(false, false)]
        [DataRow(true, true)]
        [DataRow(true, false)]
        [Owner("kirankk")]
        public void FeedRangeEpk_SerdeValdation(bool minInclusive, bool maxInclusive)
        {
            Documents.Routing.Range<string> range = new Documents.Routing.Range<string>("", "FF", minInclusive, maxInclusive);
            RangeJsonConverter rangeConverter = new RangeJsonConverter();

            using StringWriter sw = new StringWriter();
            using JsonWriter writer = new JsonTextWriter(sw);
            {
                JsonSerializer jsonSerializer = new JsonSerializer();

                rangeConverter.WriteJson(writer, range, jsonSerializer);

                string serializedJson = sw.ToString();
                System.Diagnostics.Trace.TraceInformation(serializedJson);

                using TextReader reader = new StringReader(serializedJson);
                using JsonReader jsonReader = new JsonTextReader(reader);
                Documents.Routing.Range<string> rangeDeserialized = (Documents.Routing.Range<string>)rangeConverter.ReadJson(jsonReader, typeof(Documents.Routing.Range<string>), null, jsonSerializer);
                Assert.IsTrue(range.Equals(rangeDeserialized), serializedJson);
            }
        }

        [TestMethod]
        [Owner("kirankk")]
        public void FeedRangeEpk_BackwardComptibility()
        {
            string testJson = @"{""min"":"""",""max"":""FF""}";
            System.Diagnostics.Trace.TraceInformation(testJson);
            RangeJsonConverter rangeConverter = new RangeJsonConverter();

            using TextReader reader = new StringReader(testJson);
            using JsonReader jsonReader = new JsonTextReader(reader);
            Documents.Routing.Range<string> rangeDeserialized = (Documents.Routing.Range<string>)rangeConverter.ReadJson(jsonReader, typeof(Documents.Routing.Range<string>), null, new JsonSerializer());

            Assert.IsTrue(rangeDeserialized.IsMinInclusive);
            Assert.IsFalse(rangeDeserialized.IsMaxInclusive);
        }
    }
}
