//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------
namespace Microsoft.Azure.Cosmos.Client.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Core.Trace;
    using Microsoft.Azure.Cosmos.Linq;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Collections;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    /// <summary>
    /// Tests for <see cref="LocationCache"/>
    /// </summary>
    [TestClass]
    public sealed class LocationCacheTests
    {
        private static readonly Uri DefaultEndpoint = new Uri("https://default.documents.azure.com");
        private static readonly Uri DefaultRegionalEndpoint = new Uri("https://location1.documents.azure.com");
        private static readonly Uri Location1Endpoint = new Uri("https://location1.documents.azure.com");
        private static readonly Uri Location2Endpoint = new Uri("https://location2.documents.azure.com");
        private static readonly Uri Location3Endpoint = new Uri("https://location3.documents.azure.com");
        private static readonly Uri Location4Endpoint = new Uri("https://location4.documents.azure.com");
        private static readonly Uri[] WriteEndpoints = new Uri[] { LocationCacheTests.Location1Endpoint, LocationCacheTests.Location2Endpoint, LocationCacheTests.Location3Endpoint };
        private static readonly Uri[] ReadEndpoints = new Uri[] { LocationCacheTests.Location1Endpoint, LocationCacheTests.Location2Endpoint, LocationCacheTests.Location4Endpoint };
        private static readonly Dictionary<string, Uri> EndpointByLocation = new Dictionary<string, Uri>()
        {
            { "location1", LocationCacheTests.Location1Endpoint },
            { "location2", LocationCacheTests.Location2Endpoint },
            { "location3", LocationCacheTests.Location3Endpoint },
            { "location4", LocationCacheTests.Location4Endpoint },
        };

        private ReadOnlyCollection<string> preferredLocations;
        private AccountProperties databaseAccount;
        private LocationCache cache;
        private GlobalPartitionEndpointManager partitionKeyRangeLocationCache;
        private Mock<IDocumentClientInternal> mockedClient;

        [DataTestMethod]
        [DataRow(500, 0, true, false, false, true)]
        [DataRow(500, 0, true, true, false, true)]
        [DataRow(500, 0, false, false, false, false)]
        [DataRow(500, 0, false, true, false, false)]
        [DataRow(410, 1022, true, false, false, true)]
        [DataRow(410, 1022, true, true, false, true)]
        [DataRow(410, 1022, false, true, false, true)]
        [DataRow(410, 1022, false, false, false, false)]
        [DataRow(410, 1022, false, false, true, true)]
        public async Task UnavailableStatus_RetriesOnceOnSecondPreferredRegion(
            int statusCode,
            int subStatusCode,
            bool isReadRequest,
            bool isMultiMasterAccount,
            bool enablePartitionLevelFailover,
            bool shouldRetry)
        {
            ReadOnlyCollection<string> preferred = new List<string> { "location2", "location1" }.AsReadOnly();
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: isMultiMasterAccount,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: false,
                enforceSingleMasterSingleWriteLocation: true,
                preferedRegionListOverride: preferred,
                enablePartitionLevelFailover: enablePartitionLevelFailover);
            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy policy = this.CreateClientRetryPolicy(true, endpointManager);
            using DocumentServiceRequest request = this.CreateRequest(isReadRequest, isMasterResourceType: false);
            policy.OnBeforeSendRequest(request);
            DocumentClientException failure = new(
                message: "Unavailable region",
                innerException: null,
                statusCode: (System.Net.HttpStatusCode)statusCode,
                substatusCode: (SubStatusCodes)subStatusCode,
                requestUri: request.RequestContext.LocationEndpointToRoute,
                responseHeaders: new DictionaryNameValueCollection());

            ShouldRetryResult first = await policy.ShouldRetryAsync(failure, CancellationToken.None);
            Assert.AreEqual(shouldRetry, first.ShouldRetry);
            if (shouldRetry)
            {
                Assert.AreEqual(TimeSpan.Zero, first.BackoffTime);
                policy.OnBeforeSendRequest(request);
                Assert.AreEqual(EndpointByLocation[preferred[1]], request.RequestContext.LocationEndpointToRoute);
                Assert.IsFalse((await policy.ShouldRetryAsync(failure, CancellationToken.None)).ShouldRetry,
                    "A second unavailable response must be surfaced, not retried again.");
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        [DoNotParallelize]
        [Timeout(10000)]
        public async Task UnavailableEndpoint_MovedLast_ThenRestoredAfterExpiry(bool forRead)
        {
            const string setting = "UnavailableLocationsExpirationTimeInSeconds";
            string previous = System.Configuration.ConfigurationManager.AppSettings[setting];
            System.Configuration.ConfigurationManager.AppSettings[setting] = "1";
            try
            {
                AccountProperties account = CreateDatabaseAccount(useMultipleWriteLocations: true, enforceSingleMasterSingleWriteLocation: false);
                LocationCache locationCache = new(
                    new List<string> { "location1", "location2", "location3" }.AsReadOnly(),
                    DefaultEndpoint,
                    enableEndpointDiscovery: true,
                    connectionLimit: 10,
                    useMultipleWriteLocations: true);
                locationCache.OnDatabaseAccountRead(account);
                Uri[] preferredOrder = { Location1Endpoint, Location2Endpoint, Location3Endpoint };
                CollectionAssert.AreEqual(preferredOrder, locationCache.ReadEndpoints.ToArray());
                CollectionAssert.AreEqual(preferredOrder, locationCache.WriteEndpoints.ToArray());

                if (forRead)
                {
                    locationCache.MarkEndpointUnavailableForRead(Location1Endpoint);
                }
                else
                {
                    locationCache.MarkEndpointUnavailableForWrite(Location1Endpoint);
                }

                CollectionAssert.AreEqual(
                    new[] { Location2Endpoint, Location3Endpoint, Location1Endpoint },
                    (forRead ? locationCache.ReadEndpoints : locationCache.WriteEndpoints).ToArray());
                CollectionAssert.AreEqual(
                    preferredOrder,
                    (forRead ? locationCache.WriteEndpoints : locationCache.ReadEndpoints).ToArray(),
                    "An operation-specific mark must not reorder the other operation's endpoints.");

                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
                while ((forRead ? locationCache.ReadEndpoints : locationCache.WriteEndpoints)[0] != Location1Endpoint)
                {
                    await Task.Delay(25, timeout.Token);
                    locationCache.OnDatabaseAccountRead(account);
                }

                CollectionAssert.AreEqual(preferredOrder, locationCache.ReadEndpoints.ToArray());
                CollectionAssert.AreEqual(preferredOrder, locationCache.WriteEndpoints.ToArray());
            }
            finally
            {
                System.Configuration.ConfigurationManager.AppSettings[setting] = previous;
            }
        }

        [TestMethod]
        [DataRow(true, false, DisplayName = "Validate write endpoint order with preferred locations as empty and multi-write usage disabled and default endpoint is global endpoint.")]
        [DataRow(false, false, DisplayName = "Validate write endpoint order with preferred locations as non-empty and multi-write usage disabled and default endpoint is global endpoint.")]
        [DataRow(true, true, DisplayName = "Validate write endpoint order with preferred locations as empty and multi-write usage disabled and default endpoint is regional endpoint.")]
        [DataRow(false, true, DisplayName = "Validate write endpoint order with preferred locations as non-empty and multi-write usage disabled and default endpoint is regional endpoint.")]
        [Owner("atulk")]
        public void ValidateWriteEndpointOrderWithClientSideDisableMultipleWriteLocation(bool isPreferredLocationListEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: isPreferredLocationListEmpty,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            Assert.AreEqual(this.cache.WriteEndpoints[0], LocationCacheTests.Location1Endpoint);
            Assert.AreEqual(this.cache.WriteEndpoints[1], LocationCacheTests.Location2Endpoint);
            Assert.AreEqual(this.cache.WriteEndpoints[2], LocationCacheTests.Location3Endpoint);
        }

        [TestMethod]
        [DataRow(true, DisplayName = "Validate get location with preferred locations as non-empty.")]
        [DataRow(false, DisplayName = "Validate get location with preferred locations as empty.")]
        [Owner("atulk")]
        public void ValidateGetLocation(bool isPreferredLocationListEmpty)
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: isPreferredLocationListEmpty);

            Assert.AreEqual(this.databaseAccount.WriteLocationsInternal.First().Name, this.cache.GetLocation(LocationCacheTests.DefaultEndpoint));

            foreach (AccountRegion databaseAccountLocation in this.databaseAccount.WriteLocationsInternal)
            {
                Assert.AreEqual(databaseAccountLocation.Name, this.cache.GetLocation(new Uri(databaseAccountLocation.Endpoint)));
            }

            foreach (AccountRegion databaseAccountLocation in this.databaseAccount.ReadLocationsInternal)
            {
                Assert.AreEqual(databaseAccountLocation.Name, this.cache.GetLocation(new Uri(databaseAccountLocation.Endpoint)));
            }
        }

        [TestMethod]
        [Owner("atulk")]
        public void ValidateGetExactLocationDoesNotInferDefaultEndpoint()
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: false);

            Assert.IsNull(this.cache.GetExactLocation(LocationCacheTests.DefaultEndpoint));

            foreach (AccountRegion databaseAccountLocation in this.databaseAccount.WriteLocationsInternal)
            {
                Assert.AreEqual(
                    databaseAccountLocation.Name,
                    this.cache.GetExactLocation(new Uri(databaseAccountLocation.Endpoint)));
            }

            foreach (AccountRegion databaseAccountLocation in this.databaseAccount.ReadLocationsInternal)
            {
                Assert.AreEqual(
                    databaseAccountLocation.Name,
                    this.cache.GetExactLocation(new Uri(databaseAccountLocation.Endpoint)));
            }
        }


        [DataTestMethod]
        [DataRow("LOCATION1", false)]
        [DataRow(" location1 ", true)]
        [DataRow("location-1", true)]
        public void GetExactLocation_MetadataNameChanges_PreserveAccountKeyIdentity(string regionName, bool expectedRedirect)
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: false);
            DistributedTransactionDispatchTracker tracker = new DistributedTransactionDispatchTracker(Guid.NewGuid());
            Assert.AreEqual(
                (false, false),
                tracker.RecordDispatch(this.cache.GetExactLocation(LocationCacheTests.Location1Endpoint)));

            this.databaseAccount.WriteLocationsInternal.First().Name = regionName;
            this.cache.OnDatabaseAccountRead(this.databaseAccount);

            string resolvedRegion = this.cache.GetExactLocation(LocationCacheTests.Location1Endpoint);
            Assert.AreEqual(regionName, resolvedRegion, "Metadata names are not trimmed or alias-normalized.");
            Assert.AreEqual(
                (true, expectedRedirect),
                tracker.RecordDispatch(resolvedRegion),
                "The same endpoint can have a different account key; only casing is ignored.");
        }

        [TestMethod]
        [Owner("sourabhjain")]
        public void ValidateTryGetLocationForGatewayDiagnostics()
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: true);

            Assert.AreEqual(false, this.cache.TryGetLocationForGatewayDiagnostics(LocationCacheTests.DefaultEndpoint, out string regionName));
            Assert.IsNull(regionName);

            // Default Endpoint with path
            Assert.AreEqual(false, this.cache.TryGetLocationForGatewayDiagnostics(new Uri(LocationCacheTests.DefaultEndpoint, "random/path"), out regionName));
            Assert.IsNull(regionName);

            foreach (AccountRegion databaseAccountLocation in this.databaseAccount.WriteLocationsInternal)
            {
                Assert.AreEqual(true, this.cache.TryGetLocationForGatewayDiagnostics(new Uri(databaseAccountLocation.Endpoint), out regionName));
                Assert.AreEqual(databaseAccountLocation.Name, regionName);
            }

            foreach (AccountRegion databaseAccountLocation in this.databaseAccount.ReadLocationsInternal)
            {
                Assert.AreEqual(true, this.cache.TryGetLocationForGatewayDiagnostics(new Uri(databaseAccountLocation.Endpoint), out regionName));
                Assert.AreEqual(databaseAccountLocation.Name, regionName);
            }
        }

        [TestMethod]
        [Owner("ntripician")]
        public void ValidateTryGetLocationForGatewayDiagnosticsOnDefaultEndpointForMultiMaster()
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: true,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: false);

            string expectedRegionName = this.databaseAccount.WriteLocationsInternal.First().Name;

            Assert.AreEqual(expectedRegionName, this.cache.GetLocation(LocationCacheTests.DefaultEndpoint));

            Assert.AreEqual(true, this.cache.TryGetLocationForGatewayDiagnostics(LocationCacheTests.DefaultEndpoint, out string regionName));
            Assert.AreEqual(expectedRegionName, regionName);

            Assert.AreEqual(true, this.cache.TryGetLocationForGatewayDiagnostics(new Uri(LocationCacheTests.DefaultEndpoint, "random/path"), out regionName));
            Assert.AreEqual(expectedRegionName, regionName);
        }

        [TestMethod]
        [Owner("ntripician")]
        public void ValidateTryGetLocationForGatewayDiagnosticsOnDefaultEndpointForMultiMasterWithClientOptOut()
        {
            // Account is multi-master but client has UseMultipleWriteLocations = false.
            // Diagnostics should still resolve the default endpoint to the first write region.
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: false);

            // Override account setting to multi-master (server-side) while client did not opt in
            this.databaseAccount = LocationCacheTests.CreateDatabaseAccount(
                useMultipleWriteLocations: true,
                enforceSingleMasterSingleWriteLocation: false);
            this.cache.OnDatabaseAccountRead(this.databaseAccount);

            string expectedRegionName = this.databaseAccount.WriteLocationsInternal.First().Name;

            Assert.AreEqual(expectedRegionName, this.cache.GetLocation(LocationCacheTests.DefaultEndpoint));

            Assert.AreEqual(true, this.cache.TryGetLocationForGatewayDiagnostics(LocationCacheTests.DefaultEndpoint, out string regionName));
            Assert.AreEqual(expectedRegionName, regionName);

            Assert.AreEqual(true, this.cache.TryGetLocationForGatewayDiagnostics(new Uri(LocationCacheTests.DefaultEndpoint, "random/path"), out regionName));
            Assert.AreEqual(expectedRegionName, regionName);
        }

        [TestMethod]
        [Owner("ntripician")]
        public void ValidateTryGetLocationForGatewayDiagnosticsReturnsFalseForUnknownEndpoint()
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: true,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: false);

            // An endpoint that is neither the default endpoint nor any known regional endpoint
            Uri unknownEndpoint = new Uri("https://unknown-region.documents.azure.com");

            Assert.IsNull(this.cache.GetLocation(unknownEndpoint));

            Assert.AreEqual(false, this.cache.TryGetLocationForGatewayDiagnostics(unknownEndpoint, out string regionName));
            Assert.IsNull(regionName);
        }

        [TestMethod]
        [Owner("ntripician")]
        public void ValidateTryGetLocationForGatewayDiagnosticsOnDefaultEndpointBeforeAccountRead()
        {
            // Simulate multimaster cache before any account info is populated.
            // AvailableWriteLocations will be empty, so GetLocation should return null.
            LocationCache uninitializedCache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string> { "location1" }),
                defaultEndpoint: LocationCacheTests.DefaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: true);

            // No OnDatabaseAccountRead called, so AvailableWriteLocations is empty
            Assert.IsNull(uninitializedCache.GetLocation(LocationCacheTests.DefaultEndpoint));

            // enableMultipleWriteLocations defaults to false until OnDatabaseAccountRead is called
            // with a multi-master account, so TryGetLocationForGatewayDiagnostics falls through to
            // the single-master path and returns false
            Assert.AreEqual(false, uninitializedCache.TryGetLocationForGatewayDiagnostics(LocationCacheTests.DefaultEndpoint, out string regionName));
            Assert.IsNull(regionName);
        }

        [TestMethod]
        [Owner("atulk")]
        public async Task ValidateRetryOnSessionNotAvailableWithDisableMultipleWriteLocationsAndEndpointDiscoveryDisabled()
        {
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(false, false, false);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(false, false, true);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(false, true, false);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(false, true, true);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(true, false, false);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(true, false, true);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(true, true, false);
            await this.ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(true, true, true);
        }

        private async Task ValidateRetryOnSessionNotAvailableWithEndpointDiscoveryDisabled(bool isPreferredLocationsListEmpty, bool useMultipleWriteLocations, bool isReadRequest)
        {
            const bool enableEndpointDiscovery = false;

            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: useMultipleWriteLocations,
                enableEndpointDiscovery: enableEndpointDiscovery,
                isPreferredLocationsListEmpty: isPreferredLocationsListEmpty);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery, endpointManager);

            using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: isReadRequest, isMasterResourceType: false))
            {
                int retryCount = 0;

                try
                {
                    await BackoffRetryUtility<bool>.ExecuteAsync(
                        () =>
                        {
                            retryPolicy.OnBeforeSendRequest(request);

                            if (retryCount == 0)
                            {
                                Assert.AreEqual(request.RequestContext.LocationEndpointToRoute, endpointManager.ReadEndpoints[0]);
                            }
                            else
                            {
                                Assert.Fail();
                            }

                            retryCount++;

                            StoreResponseNameValueCollection headers = new()
                            {
                                [WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                            };
                            DocumentClientException notFoundException = new NotFoundException(RMResources.NotFound, headers);

                            throw notFoundException;
                        },
                        retryPolicy);

                    Assert.Fail();
                }
                catch (NotFoundException)
                {
                    DefaultTrace.TraceInformation("Received expected notFoundException");
                    Assert.AreEqual(1, retryCount);
                }
            }
        }

        private ClientRetryPolicy CreateClientRetryPolicy(
            bool enableEndpointDiscovery,
            GlobalEndpointManager endpointManager)
        {
            return new ClientRetryPolicy(
                endpointManager,
                this.partitionKeyRangeLocationCache,
                new RetryOptions(),
                enableEndpointDiscovery,
                false);
        }

        [TestMethod]
        [Owner("atulk")]
        public async Task ValidateRetryOnSessionNotAvailableWithDisableMultipleWriteLocationsAndEndpointDiscoveryEnabled()
        {
            await this.ValidateRetryOnSessionNotAvailableWithDisableMultipleWriteLocationsAndEndpointDiscoveryEnabledAsync(true);
            await this.ValidateRetryOnSessionNotAvailableWithDisableMultipleWriteLocationsAndEndpointDiscoveryEnabledAsync(false);
        }

        private async Task ValidateRetryOnSessionNotAvailableWithDisableMultipleWriteLocationsAndEndpointDiscoveryEnabledAsync(bool isPreferredLocationsListEmpty)
        {
            const bool useMultipleWriteLocations = false;
            bool enableEndpointDiscovery = true;

            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: useMultipleWriteLocations,
                enableEndpointDiscovery: enableEndpointDiscovery,
                isPreferredLocationsListEmpty: isPreferredLocationsListEmpty);

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery, endpointManager);

            using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: true, isMasterResourceType: false))
            {
                int retryCount = 0;

                try
                {
                    await BackoffRetryUtility<bool>.ExecuteAsync(
                        () =>
                        {
                            retryPolicy.OnBeforeSendRequest(request);

                            if (retryCount == 0)
                            {
                                Uri expectedEndpoint = isPreferredLocationsListEmpty ?
                                    new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint) : // All requests go to write endpoint
                                    LocationCacheTests.EndpointByLocation[this.preferredLocations[0]];

                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                            }
                            else if (retryCount == 1)
                            {
                                // Second request must go to write endpoint
                                Uri expectedEndpoint = new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint);
                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                            }
                            else if (retryCount == 2)
                            {
                                // Third request is the retry with the hub region header set.
                                // It still routes to the write endpoint (index=0, preferred=false).
                                Uri expectedEndpoint = new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint);
                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                            }
                            else
                            {
                                Assert.Fail();
                            }

                            retryCount++;

                            StoreResponseNameValueCollection headers = new()
                            {
                                [WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                            };
                            DocumentClientException notFoundException = new NotFoundException(RMResources.NotFound, headers);


                            throw notFoundException;
                        },
                        retryPolicy);

                    Assert.Fail();
                }
                catch (NotFoundException)
                {
                    DefaultTrace.TraceInformation("Received expected notFoundException");
                    Assert.AreEqual(3, retryCount);
                }
            }
        }

        [TestMethod]
        [DataRow(false, false, DisplayName = "Validate (Read/Write)SessionNotAvailable cross-region retry w/o preferredLocations with global default endpoint.")]
        [DataRow(true, false, DisplayName = "Validate (Read/Write)SessionNotAvailable cross-region retry with preferredLocations with global default endpoint.")]
        [DataRow(false, true, DisplayName = "Validate (Read/Write)SessionNotAvailable cross-region retry w/o preferredLocations with regional default endpoint.")]
        [DataRow(true, true, DisplayName = "Validate (Read/Write)SessionNotAvailable cross-region retry with preferredLocations with regional default endpoint.")]
        [Owner("atulk")]
        public async Task ValidateRetryOnReadSessionNotAvailableWithEnableMultipleWriteLocationsAndEndpointDiscoveryEnabled(bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            await this.ValidateRetryOnReadSessionNotAvailableWithEnableMultipleWriteLocationsAsync(isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnWriteSessionNotAvailableWithEnableMultipleWriteLocationsAsync(isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
        }

        private async Task ValidateRetryOnReadSessionNotAvailableWithEnableMultipleWriteLocationsAsync(bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            const bool useMultipleWriteLocations = true;
            bool enableEndpointDiscovery = true;

            ReadOnlyCollection<string> preferredList = isPreferredLocationsEmpty
                ? new List<string>().AsReadOnly()
                : new List<string>() { "location2", "location1" }.AsReadOnly();

            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: useMultipleWriteLocations,
                enableEndpointDiscovery: enableEndpointDiscovery,
                isPreferredLocationsListEmpty: false,
                preferedRegionListOverride: preferredList,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery, endpointManager);

            if (!isPreferredLocationsEmpty)
            {
                using (DocumentServiceRequest request =
                       this.CreateRequest(isReadRequest: true, isMasterResourceType: false))
                {
                    int retryCount = 0;

                    try
                    {
                        await BackoffRetryUtility<bool>.ExecuteAsync(
                            () =>
                            {
                                retryPolicy.OnBeforeSendRequest(request);

                                if (retryCount == 0)
                                {
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[0]];

                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 1)
                                {
                                    // Second request must go to the next preferred location
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[1]];

                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 2)
                                {
                                    // Third request must go to first preferred location
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else
                                {
                                    Assert.Fail();
                                }

                                retryCount++;

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] =
                                    ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                                };
                                DocumentClientException notFoundException =
                                    new NotFoundException(RMResources.NotFound, headers);


                                throw notFoundException;
                            },
                            retryPolicy);

                        Assert.Fail();
                    }
                    catch (NotFoundException)
                    {
                        DefaultTrace.TraceInformation("Received expected notFoundException");
                        Assert.AreEqual(3, retryCount);
                    }
                }
            }
            else
            {
                if (!isDefaultEndpointARegionalEndpoint)
                {
                    ReadOnlyCollection<string> effectivePreferredLocations = this.cache.EffectivePreferredLocations;

                    // effective preferred locations are the account-level read locations
                    Assert.AreEqual(4, effectivePreferredLocations.Count);

                    using (DocumentServiceRequest request =
                           this.CreateRequest(isReadRequest: true, isMasterResourceType: false))
                    {
                        int retryCount = 0;

                        try
                        {
                            await BackoffRetryUtility<bool>.ExecuteAsync(() =>
                            {
                                retryPolicy.OnBeforeSendRequest(request);

                                if (retryCount == 0)
                                {
                                    // First request must go to the first effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];

                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 1)
                                {
                                    // Second request must go to the second effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[1]];

                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 2)
                                {
                                    // Third request must go to third effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[2]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 3)
                                {
                                    // Third request must go to fourth effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[3]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 4)
                                {
                                    // Fourth request must go to first effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else
                                {
                                    Assert.Fail();
                                }

                                retryCount++;

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] =
                                    ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                                };
                                DocumentClientException notFoundException =
                                    new NotFoundException(RMResources.NotFound, headers);

                                throw notFoundException;
                            }, retryPolicy);

                            Assert.Fail();
                        }
                        catch (NotFoundException)
                        {
                            DefaultTrace.TraceInformation("Received expected notFoundException");
                            Assert.AreEqual(5, retryCount);
                        }
                    }
                }
                else
                {
                    ReadOnlyCollection<string> effectivePreferredLocations = this.cache.EffectivePreferredLocations;

                    // effective preferred locations is just the default regional endpoint
                    Assert.AreEqual(1, effectivePreferredLocations.Count);

                    using (DocumentServiceRequest request =
                           this.CreateRequest(isReadRequest: true, isMasterResourceType: false))
                    {
                        int retryCount = 0;

                        try
                        {
                            await BackoffRetryUtility<bool>.ExecuteAsync(() =>
                            {
                                retryPolicy.OnBeforeSendRequest(request);

                                if (retryCount == 0)
                                {
                                    // First request must go to the first effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];

                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 1)
                                {
                                    // Second request must go to the second effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];

                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else
                                {
                                    Assert.Fail();
                                }

                                retryCount++;

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] =
                                    ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                                };
                                DocumentClientException notFoundException =
                                    new NotFoundException(RMResources.NotFound, headers);

                                throw notFoundException;
                            }, retryPolicy);

                            Assert.Fail();
                        }
                        catch (NotFoundException)
                        {
                            DefaultTrace.TraceInformation("Received expected notFoundException");
                            Assert.AreEqual(2, retryCount);
                        }
                    }
                }
            }
        }

        private async Task ValidateRetryOnWriteSessionNotAvailableWithEnableMultipleWriteLocationsAsync(bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            const bool useMultipleWriteLocations = true;
            bool enableEndpointDiscovery = true;

            ReadOnlyCollection<string> preferredList = isPreferredLocationsEmpty
                ? new List<string>().AsReadOnly()
                : new List<string>() { "location3", "location2", "location1" }.AsReadOnly();

            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: useMultipleWriteLocations,
                enableEndpointDiscovery: enableEndpointDiscovery,
                isPreferredLocationsListEmpty: false,
                preferedRegionListOverride: preferredList,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery, endpointManager);

            if (!isPreferredLocationsEmpty)
            {
                using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: false, isMasterResourceType: false))
                {
                    int retryCount = 0;

                    try
                    {
                        await BackoffRetryUtility<bool>.ExecuteAsync(
                            () =>
                            {
                                retryPolicy.OnBeforeSendRequest(request);

                                if (retryCount == 0)
                                {
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 1)
                                {
                                    // Second request must go to the next preferred location
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[1]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 2)
                                {
                                    // Third request must go to the next preferred location
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[2]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 3)
                                {
                                    // Fourth request must go to first preferred location
                                    Uri expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else
                                {
                                    Assert.Fail();
                                }

                                retryCount++;

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                                };
                                DocumentClientException notFoundException = new NotFoundException(RMResources.NotFound, headers);


                                throw notFoundException;
                            },
                            retryPolicy);

                        Assert.Fail();
                    }
                    catch (NotFoundException)
                    {
                        DefaultTrace.TraceInformation("Received expected notFoundException");
                        Assert.AreEqual(4, retryCount);
                    }
                }
            }
            else
            {
                if (!isDefaultEndpointARegionalEndpoint)
                {
                    using (DocumentServiceRequest request =
                           this.CreateRequest(isReadRequest: false, isMasterResourceType: false))
                    {
                        int retryCount = 0;
                        ReadOnlyCollection<string> effectivePreferredLocations = this.cache.EffectivePreferredLocations;

                        // effective preferred locations are the account-level read locations
                        Assert.AreEqual(4, effectivePreferredLocations.Count);

                        // for regions touched for writes - it will be the first 3 effectivePreferredLocations (location1, location2, location3)
                        // which are the write regions for the account
                        try
                        {
                            await BackoffRetryUtility<bool>.ExecuteAsync(() =>
                            {
                                retryPolicy.OnBeforeSendRequest(request);

                                if (retryCount == 0)
                                {
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 1)
                                {
                                    // Second request must go to the next effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[1]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 2)
                                {
                                    // Third request must go to the next effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[2]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 3)
                                {
                                    // Fourth request must go to first effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else
                                {
                                    Assert.Fail();
                                }

                                retryCount++;

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] =
                                    ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                                };
                                DocumentClientException notFoundException =
                                    new NotFoundException(RMResources.NotFound, headers);

                                throw notFoundException;
                            }, retryPolicy);

                            Assert.Fail();
                        }
                        catch (NotFoundException)
                        {
                            DefaultTrace.TraceInformation("Received expected notFoundException");
                            Assert.AreEqual(4, retryCount);
                        }
                    }
                }
                else
                {
                    using (DocumentServiceRequest request =
                           this.CreateRequest(isReadRequest: false, isMasterResourceType: false))
                    {
                        int retryCount = 0;
                        ReadOnlyCollection<string> effectivePreferredLocations = this.cache.EffectivePreferredLocations;

                        // effective preferred locations is just the default regional endpoint
                        Assert.AreEqual(1, effectivePreferredLocations.Count);

                        // for regions touched for writes - it will be the first 3 effectivePreferredLocations (location1, location2, location3)
                        // which are the write regions for the account
                        try
                        {
                            await BackoffRetryUtility<bool>.ExecuteAsync(() =>
                            {
                                retryPolicy.OnBeforeSendRequest(request);

                                if (retryCount == 0)
                                {
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else if (retryCount == 1)
                                {
                                    // Second request must go to the first effective preferred location
                                    Uri expectedEndpoint =
                                        LocationCacheTests.EndpointByLocation[effectivePreferredLocations[0]];
                                    Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                                }
                                else
                                {
                                    Assert.Fail();
                                }

                                retryCount++;

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] =
                                    ((int)SubStatusCodes.ReadSessionNotAvailable).ToString()
                                };
                                DocumentClientException notFoundException =
                                    new NotFoundException(RMResources.NotFound, headers);

                                throw notFoundException;
                            }, retryPolicy);

                            Assert.Fail();
                        }
                        catch (NotFoundException)
                        {
                            DefaultTrace.TraceInformation("Received expected notFoundException");
                            Assert.AreEqual(2, retryCount);
                        }
                    }
                }
            }
        }

        [TestMethod]
        [DataRow(false, false, DisplayName = "Validate WriteForbidden retries with preferredLocations with global default endpoint.")]
        [DataRow(true, false, DisplayName = "Validate WriteForbidden retries w/o preferredLocations with global default endpoint.")]
        [DataRow(false, true, DisplayName = "Validate WriteForbidden retries with preferredLocations with regional default endpoint.")]
        [DataRow(true, true, DisplayName = "Validate WriteForbidden retries w/o preferredLocations with regional default endpoint.")]
        [Owner("atulk")]
        public async Task ValidateRetryOnWriteForbiddenExceptionAsync(bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: false,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: isPreferredLocationsEmpty,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery: true, endpointManager: endpointManager);

            if (isPreferredLocationsEmpty)
            {
                if (!isDefaultEndpointARegionalEndpoint)
                {
                    Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                    Assert.AreEqual(4, this.cache.EffectivePreferredLocations.Count);
                }
                else
                {
                    Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                    Assert.AreEqual(1, this.cache.EffectivePreferredLocations.Count);
                    Assert.AreEqual("location1", this.cache.EffectivePreferredLocations[0]);
                }
            }

            using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: false, isMasterResourceType: false))
            {
                request.RequestContext.ResolvedPartitionKeyRange = new PartitionKeyRange()
                {
                    Id = "0",
                    MinInclusive = "",
                    MaxExclusive = "FF"
                };

                int retryCount = 0;

                await BackoffRetryUtility<bool>.ExecuteAsync(
                    () =>
                    {
                        retryCount++;
                        retryPolicy.OnBeforeSendRequest(request);

                        if (retryCount == 1)
                        {
                            this.mockedClient.ResetCalls();

                            Uri expectedEndpoint = isPreferredLocationsEmpty ?
                                LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[0]] :
                                LocationCacheTests.EndpointByLocation[this.preferredLocations[0]];

                            Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);

                            StoreResponseNameValueCollection headers = new()
                            {
                                [WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.WriteForbidden).ToString()
                            };
                            DocumentClientException forbiddenException = new ForbiddenException(RMResources.Forbidden, headers);

                            throw forbiddenException;
                        }
                        else if (retryCount == 2)
                        {
                            this.mockedClient.Verify(client => client.GetDatabaseAccountInternalAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.Once);

                            // Next request must go to next available write endpoint
                            Uri expectedEndpoint;

                            if (isPreferredLocationsEmpty)
                            {
                                if (isDefaultEndpointARegionalEndpoint)
                                {
                                    ReadOnlyCollection<string> availableWriteLocations =
                                        this.cache.GetAvailableAccountLevelWriteLocations();

                                    Assert.IsNotNull(availableWriteLocations);
                                    Assert.AreEqual(3, availableWriteLocations.Count);

                                    Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                                    Assert.AreEqual(this.cache.EffectivePreferredLocations.Count, 1);

                                    expectedEndpoint = LocationCacheTests.EndpointByLocation[availableWriteLocations[1]];
                                }
                                else
                                {
                                    expectedEndpoint = LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[1]];
                                }
                            }
                            else
                            {
                                expectedEndpoint = LocationCacheTests.EndpointByLocation[this.preferredLocations[1]];
                            }

                            Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);

                            return Task.FromResult(true);
                        }
                        else
                        {
                            Assert.Fail();
                        }

                        return Task.FromResult(true);
                    },
                    retryPolicy);
            }
        }

        [TestMethod]
        [DataRow(false, false, DisplayName = "Validate DatabaseAccountNotFound retries with preferredLocations with global default endpoint.")]
        [DataRow(true, false, DisplayName = "Validate DatabaseAccountNotFound retries w/o preferredLocations with global default endpoint.")]
        [DataRow(false, true, DisplayName = "Validate DatabaseAccountNotFound retries with preferredLocations with global default endpoint.")]
        [DataRow(true, true, DisplayName = "Validate DatabaseAccountNotFound retries w/o preferredLocations with global default endpoint.")]
        [Owner("atulk")]
        public async Task ValidateRetryOnDatabaseAccountNotFoundAsync(bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            await this.ValidateRetryOnDatabaseAccountNotFoundAsync(enableMultipleWriteLocations: false, isReadRequest: false, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnDatabaseAccountNotFoundAsync(enableMultipleWriteLocations: false, isReadRequest: true, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnDatabaseAccountNotFoundAsync(enableMultipleWriteLocations: true, isReadRequest: false, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnDatabaseAccountNotFoundAsync(enableMultipleWriteLocations: true, isReadRequest: true, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
        }

        private async Task ValidateRetryOnDatabaseAccountNotFoundAsync(bool enableMultipleWriteLocations, bool isReadRequest, bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: enableMultipleWriteLocations,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: isPreferredLocationsEmpty,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            if (isPreferredLocationsEmpty)
            {
                if (enableMultipleWriteLocations)
                {
                    if (isDefaultEndpointARegionalEndpoint)
                    {
                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                        Assert.IsTrue(this.cache.EffectivePreferredLocations.Count == 1);
                        Assert.IsTrue(this.cache.EffectivePreferredLocations[0] == "location1");
                    }
                }
                else
                {
                    if (isDefaultEndpointARegionalEndpoint)
                    {
                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                        Assert.IsTrue(this.cache.EffectivePreferredLocations.Count == 1);
                        Assert.IsTrue(this.cache.EffectivePreferredLocations[0] == "location1");
                    }
                }
            }

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery: true, endpointManager: endpointManager);

            int expectedRetryCount = isReadRequest || enableMultipleWriteLocations ? 2 : 1;

            using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: isReadRequest, isMasterResourceType: false))
            {
                int retryCount = 0;

                try
                {
                    await BackoffRetryUtility<bool>.ExecuteAsync(
                        () =>
                        {
                            retryCount++;
                            retryPolicy.OnBeforeSendRequest(request);

                            // both retries check for flip-flop behavior b/w first two available write regions
                            // in case of multi-write enabled end to end (client + account)
                            if (retryCount == 1)
                            {
                                Uri expectedEndpoint = isPreferredLocationsEmpty ?
                                    LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[0]] :
                                    LocationCacheTests.EndpointByLocation[this.preferredLocations[0]];

                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);

                                StoreResponseNameValueCollection headers = new()
                                {
                                    [WFConstants.BackendHeaders.SubStatus] = ((int)SubStatusCodes.DatabaseAccountNotFound).ToString()
                                };
                                DocumentClientException forbiddenException = new ForbiddenException(RMResources.NotFound, headers);

                                throw forbiddenException;
                            }
                            else if (retryCount == 2)
                            {
                                // Next request must go to next available write endpoint
                                Uri expectedEndpoint;

                                if (isPreferredLocationsEmpty)
                                {
                                    if (isDefaultEndpointARegionalEndpoint)
                                    {
                                        ReadOnlyCollection<string> availableWriteLocations =
                                            this.cache.GetAvailableAccountLevelWriteLocations();

                                        Assert.IsNotNull(availableWriteLocations);
                                        Assert.AreEqual(3, availableWriteLocations.Count);

                                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                                        Assert.AreEqual(this.cache.EffectivePreferredLocations.Count, 1);

                                        //If the defaut endpoint is a regional endpoint, it will be the only vaild read region for read only requests
                                        expectedEndpoint = LocationCacheTests.EndpointByLocation[availableWriteLocations[0]];
                                    }
                                    else
                                    {
                                        expectedEndpoint = LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[1]];
                                    }
                                }
                                else
                                {
                                    expectedEndpoint = LocationCacheTests.EndpointByLocation[this.preferredLocations[1]];
                                }

                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);

                                return Task.FromResult(true);
                            }
                            else
                            {
                                Assert.Fail();
                            }

                            return Task.FromResult(true);
                        },
                        retryPolicy);
                }
                catch (ForbiddenException)
                {
                    if (expectedRetryCount == 1)
                    {
                        DefaultTrace.TraceInformation("Received expected ForbiddenException");
                    }
                    else
                    {
                        Assert.Fail();
                    }
                }

                Assert.AreEqual(expectedRetryCount, retryCount);
            }
        }

        [TestMethod]
        [DataRow(true, true, true, false, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryEnabled | PreferredLocationListEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(true, false, false, false, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryNotEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(true, false, true, false, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryNotEnabled | PreferredLocationListEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(true, true, false, false, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(false, false, false, false, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryNotEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(false, true, true, false, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryEnabled | PreferredLocationListEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(false, true, false, false, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(false, true, true, false, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryEnabled | PreferredLocationListEmpty | DefaultEndpointIsGlobalEndpoint")]
        [DataRow(true, true, true, true, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryEnabled | PreferredLocationListEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(true, false, false, true, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryNotEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(true, false, true, true, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryNotEnabled | PreferredLocationListEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(true, true, false, true, DisplayName = "MultipleWriteEndpointsEnabled | EndpointDiscoveryEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(false, false, false, true, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryNotEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(false, true, true, true, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryEnabled | PreferredLocationListEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(false, true, false, true, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryEnabled | PreferredLocationListNotEmpty | DefaultEndpointIsRegionalEndpoint")]
        [DataRow(false, true, true, true, DisplayName = "MultipleWriteEndpointsNotEnabled | EndpointDiscoveryEnabled | PreferredLocationListEmpty | DefaultEndpointIsRegionalEndpoint")]
        public async Task ValidateAsync(
            bool useMultipleWriteEndpoints,
            bool endpointDiscoveryEnabled,
            bool isPreferredListEmpty,
            bool isDefaultEndpointARegionalEndpoint)
        {
            await this.ValidateLocationCacheAsync(
                useMultipleWriteEndpoints,
                endpointDiscoveryEnabled,
                isPreferredListEmpty,
                isDefaultEndpointARegionalEndpoint);
        }

        [TestMethod]
        [DataRow(false, false, DisplayName = "Validate retry on HTTP exception retries with preferredLocations with global default endpoint.")]
        [DataRow(true, false, DisplayName = "Validate retry on HTTP exception retries w/o preferredLocations with global default endpoint.")]
        [DataRow(false, true, DisplayName = "Validate retry on HTTP exception retries with preferredLocations with regional default endpoint.")]
        [DataRow(true, true, DisplayName = "Validate retry on HTTP exception retries w/o preferredLocations with regional default endpoint.")]
        public async Task ValidateRetryOnHttpExceptionAsync(bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            await this.ValidateRetryOnHttpExceptionAsync(enableMultipleWriteLocations: false, isReadRequest: false, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnHttpExceptionAsync(enableMultipleWriteLocations: false, isReadRequest: true, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnHttpExceptionAsync(enableMultipleWriteLocations: true, isReadRequest: false, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
            await this.ValidateRetryOnHttpExceptionAsync(enableMultipleWriteLocations: true, isReadRequest: true, isPreferredLocationsEmpty, isDefaultEndpointARegionalEndpoint);
        }

        private async Task ValidateRetryOnHttpExceptionAsync(bool enableMultipleWriteLocations, bool isReadRequest, bool isPreferredLocationsEmpty, bool isDefaultEndpointARegionalEndpoint)
        {
            ReadOnlyCollection<string> preferredList = new List<string>() {
                "location2",
                "location1"
            }.AsReadOnly();

            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: enableMultipleWriteLocations,
                enableEndpointDiscovery: true,
                isPreferredLocationsListEmpty: isPreferredLocationsEmpty,
                preferedRegionListOverride: preferredList,
                enforceSingleMasterSingleWriteLocation: true,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery: true, endpointManager: endpointManager);

            if (isPreferredLocationsEmpty)
            {
                if (enableMultipleWriteLocations)
                {
                    if (isDefaultEndpointARegionalEndpoint)
                    {
                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                        Assert.AreEqual(1, this.cache.EffectivePreferredLocations.Count);
                        Assert.AreEqual("location1", this.cache.EffectivePreferredLocations[0]);
                    }
                    else
                    {
                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                        Assert.AreEqual(4, this.cache.EffectivePreferredLocations.Count);
                    }
                }
                else
                {
                    if (isDefaultEndpointARegionalEndpoint)
                    {
                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                        Assert.AreEqual(1, this.cache.EffectivePreferredLocations.Count);
                        Assert.AreEqual("location1", this.cache.EffectivePreferredLocations[0]);
                    }
                    else
                    {
                        Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                        Assert.AreEqual(4, this.cache.EffectivePreferredLocations.Count);
                    }
                }
            }

            using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: isReadRequest, isMasterResourceType: false))
            {
                int retryCount = 0;

                try
                {
                    await BackoffRetryUtility<bool>.ExecuteAsync(
                        () =>
                        {
                            retryCount++;
                            retryPolicy.OnBeforeSendRequest(request);

                            if (retryCount == 1)
                            {
                                Uri expectedEndpoint = null;
                                if (enableMultipleWriteLocations
                                    || isReadRequest)
                                {
                                    // MultiMaster or Single Master Read can use preferred locations for first request
                                    expectedEndpoint = isPreferredLocationsEmpty ?
                                        LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[0]]
                                        : LocationCacheTests.EndpointByLocation[preferredList[0]];
                                }
                                else
                                {
                                    // Single Master Write always goes to the only write region
                                    expectedEndpoint = new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint);
                                }

                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);

                                HttpRequestException httpException = new HttpRequestException();
                                throw httpException;
                            }
                            else if (retryCount == 2)
                            {
                                Uri expectedEndpoint = null;
                                if (enableMultipleWriteLocations
                                    || isReadRequest)
                                {
                                    // Next request must go to next preferred endpoint
                                    // [or] back to first effective preferred region in case empty preferred regions and regional default endpoint
                                    if (isPreferredLocationsEmpty)
                                    {
                                        expectedEndpoint = isDefaultEndpointARegionalEndpoint
                                            ? LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[0]]
                                            : LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[1]];
                                    }
                                    else
                                    {
                                        expectedEndpoint = LocationCacheTests.EndpointByLocation[preferredList[1]];
                                    }
                                }
                                else
                                {
                                    // Single Master Write does not have anywhere else to go
                                    expectedEndpoint = new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint);
                                }

                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);

                                return Task.FromResult(true);
                            }
                            else
                            {
                                Assert.Fail();
                            }

                            return Task.FromResult(true);
                        },
                        retryPolicy);
                }
                catch (ForbiddenException)
                {
                    Assert.Fail();
                }
            }
        }

        [DataTestMethod]
        [DataRow(true, false, false, true, false, false, DisplayName = "Read request - Single master - no preferred locations - without partition level failover - should retry - global default endpoint")]
        [DataRow(false, false, false, false, false, false, DisplayName = "Write request - Single master - no preferred locations - without partition level failover - should NOT retry - global default endpoint")]
        [DataRow(true, true, false, true, false, false, DisplayName = "Read request - Multi master - no preferred locations - without partition level failover - should retry - global default endpoint")]
        [DataRow(false, true, false, true, false, false, DisplayName = "Write request - Multi master - no preferred locations - without partition level failover - should NOT retry - global default endpoint")]
        [DataRow(true, false, true, true, false, false, DisplayName = "Read request - Single master - with preferred locations - without partition level failover - should retry - global default endpoint")]
        [DataRow(false, false, true, false, false, false, DisplayName = "Write request - Single master - with preferred locations - without partition level failover - should NOT retry - global default endpoint")]
        [DataRow(true, true, true, true, false, false, DisplayName = "Read request - Multi master - with preferred locations - without partition level failover - should retry - global default endpoint")]
        [DataRow(false, true, true, true, false, false, DisplayName = "Write request - Multi master - with preferred locations - without partition level failover - should retry - global default endpoint")]
        [DataRow(true, false, false, true, true, false, DisplayName = "Read request - Single master - no preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(false, false, false, true, true, false, DisplayName = "Write request - Single master - no preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(true, true, false, true, true, false, DisplayName = "Read request - Multi master - no preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(false, true, false, true, true, false, DisplayName = "Write request - Multi master - no preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(true, false, true, true, true, false, DisplayName = "Read request - Single master - with preferred locations - with partition level failover - should NOT retry - global default endpoint")]
        [DataRow(false, false, true, true, true, false, DisplayName = "Write request - Single master - with preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(true, true, true, true, true, false, DisplayName = "Read request - Multi master - with preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(false, true, true, true, true, false, DisplayName = "Write request - Multi master - with preferred locations - with partition level failover - should retry - global default endpoint")]
        [DataRow(true, false, false, false, false, true, DisplayName = "Read request - Single master - no preferred locations - without partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(false, false, false, false, false, true, DisplayName = "Write request - Single master - no preferred locations - without partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(true, true, false, false, false, true, DisplayName = "Read request - Multi master - no preferred locations - without partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(false, true, false, false, false, true, DisplayName = "Write request - Multi master - no preferred locations - without partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(true, false, true, true, false, true, DisplayName = "Read request - Single master - with preferred locations - without partition level failover - should retry - regional default endpoint")]
        [DataRow(false, false, true, false, false, true, DisplayName = "Write request - Single master - with preferred locations - without partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(true, true, true, true, false, true, DisplayName = "Read request - Multi master - with preferred locations - without partition level failover - should retry - regional default endpoint")]
        [DataRow(false, true, true, true, false, true, DisplayName = "Write request - Multi master - with preferred locations - without partition level failover - should retry - regional default endpoint")]
        [DataRow(true, false, false, false, true, true, DisplayName = "Read request - Single master - no preferred locations - with partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(false, false, false, false, true, true, DisplayName = "Write request - Single master - no preferred locations - with partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(true, true, false, false, true, true, DisplayName = "Read request - Multi master - no preferred locations - with partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(false, true, false, false, true, true, DisplayName = "Write request - Multi master - no preferred locations - with partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(true, false, true, true, true, true, DisplayName = "Read request - Single master - with preferred locations - with partition level failover - should NOT retry - regional default endpoint")]
        [DataRow(false, false, true, true, true, true, DisplayName = "Write request - Single master - with preferred locations - with partition level failover - should retry - regional default endpoint")]
        [DataRow(true, true, true, true, true, true, DisplayName = "Read request - Multi master - with preferred locations - with partition level failover - should retry - regional default endpoint")]
        [DataRow(false, true, true, true, true, true, DisplayName = "Write request - Multi master - with preferred locations - with partition level failover - should retry - regional default endpoint")]
        public async Task ClientRetryPolicy_ValidateRetryOnServiceUnavailable(
            bool isReadRequest,
            bool useMultipleWriteLocations,
            bool usesPreferredLocations,
            bool shouldHaveRetried,
            bool enablePartitionLevelFailover,
            bool isDefaultEndpointARegionalEndpoint)
        {
            const bool enableEndpointDiscovery = true;

            ReadOnlyCollection<string> preferredList = new List<string>() {
                "location2",
                "location1"
            }.AsReadOnly();

            using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: useMultipleWriteLocations,
                enableEndpointDiscovery: enableEndpointDiscovery,
                isPreferredLocationsListEmpty: !usesPreferredLocations,
                enablePartitionLevelFailover: enablePartitionLevelFailover,
                preferedRegionListOverride: preferredList,
                enforceSingleMasterSingleWriteLocation: true,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

            endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);

            ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery, endpointManager);

            if (!usesPreferredLocations)
            {
                if (isDefaultEndpointARegionalEndpoint)
                {
                    Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                    Assert.AreEqual(1, this.cache.EffectivePreferredLocations.Count);
                    Assert.AreEqual("location1", this.cache.EffectivePreferredLocations[0]);
                }
                else
                {
                    Assert.IsNotNull(this.cache.EffectivePreferredLocations);
                    Assert.AreEqual(4, this.cache.EffectivePreferredLocations.Count);
                }
            }


            using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: isReadRequest, isMasterResourceType: false))
            {
                int retryCount = 0;

                try
                {
                    await BackoffRetryUtility<bool>.ExecuteAsync(
                        () =>
                        {
                            retryPolicy.OnBeforeSendRequest(request);

                            if (retryCount == 1)
                            {
                                Uri expectedEndpoint;

                                if (usesPreferredLocations)
                                {
                                    if (useMultipleWriteLocations)
                                    {
                                        expectedEndpoint = isReadRequest
                                            ? LocationCacheTests.EndpointByLocation[preferredList[1]]
                                            : LocationCacheTests.EndpointByLocation[preferredList[1]];
                                    }
                                    else
                                    {
                                        expectedEndpoint = isReadRequest
                                            ? LocationCacheTests.EndpointByLocation[preferredList[1]]
                                            : LocationCacheTests.EndpointByLocation[preferredList[1]];
                                    }
                                }
                                else
                                {
                                    if (useMultipleWriteLocations)
                                    {
                                        expectedEndpoint = isReadRequest
                                            ? LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[1]]
                                            : LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[1]];
                                    }
                                    else
                                    {
                                        expectedEndpoint = isReadRequest
                                            ? LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[1]]
                                            : LocationCacheTests.EndpointByLocation[this.cache.EffectivePreferredLocations[0]];
                                    }
                                }

                                Assert.AreEqual(expectedEndpoint, request.RequestContext.LocationEndpointToRoute);
                            }
                            else if (retryCount > 1)
                            {
                                Assert.Fail("Should retry once");
                            }

                            retryCount++;

                            throw new ServiceUnavailableException();
                        },
                        retryPolicy);

                    Assert.Fail();
                }
                catch (ServiceUnavailableException)
                {
                    DefaultTrace.TraceInformation("Received expected ServiceUnavailableException");
                    if (shouldHaveRetried)
                    {
                        Assert.AreEqual(2, retryCount, $"Retry count {retryCount}, shouldHaveRetried {shouldHaveRetried} isReadRequest {isReadRequest} useMultipleWriteLocations {useMultipleWriteLocations} usesPreferredLocations {usesPreferredLocations}");
                    }
                    else
                    {
                        Assert.AreEqual(1, retryCount, $"Retry count {retryCount}, shouldHaveRetried {shouldHaveRetried} isReadRequest {isReadRequest} useMultipleWriteLocations {useMultipleWriteLocations} usesPreferredLocations {usesPreferredLocations}");
                    }
                }
            }
        }

        [TestMethod]
        [DataRow(true, true, true, false, DisplayName = "Read request - Multi master - with preferred locations - default endpoint is not regional endpoint")]
        [DataRow(true, true, false, false, DisplayName = "Read request - Multi master - no preferred locations - default endpoint is not regional endpoint")]
        [DataRow(true, false, true, false, DisplayName = "Read request - Single master - with preferred locations - default endpoint is not regional endpoint")]
        [DataRow(true, false, false, false, DisplayName = "Read request - Single master - no preferred locations - default endpoint is not regional endpoint")]
        [DataRow(false, true, true, false, DisplayName = "Write request - Multi master - with preferred locations - default endpoint is not regional endpoint")]
        [DataRow(false, true, false, false, DisplayName = "Write request - Multi master - no preferred locations - default endpoint is not regional endpoint")]
        [DataRow(false, false, true, false, DisplayName = "Write request - Single master - with preferred locations - default endpoint is not regional endpoint")]
        [DataRow(false, false, false, false, DisplayName = "Write request - Single master - no preferred locations - default endpoint is not regional endpoint")]
        [DataRow(true, true, true, true, DisplayName = "Read request - Multi master - with preferred locations - default endpoint is regional endpoint")]
        [DataRow(true, true, false, true, DisplayName = "Read request - Multi master - no preferred locations - default endpoint is regional endpoint")]
        [DataRow(true, false, true, true, DisplayName = "Read request - Single master - with preferred locations - default endpoint is regional endpoint")]
        [DataRow(true, false, false, true, DisplayName = "Read request - Single master - no preferred locations - default endpoint is regional endpoint")]
        [DataRow(false, true, true, true, DisplayName = "Write request - Multi master - with preferred locations - default endpoint is regional endpoint")]
        [DataRow(false, true, false, true, DisplayName = "Write request - Multi master - no preferred locations - default endpoint is regional endpoint")]
        [DataRow(false, false, true, true, DisplayName = "Write request - Single master - with preferred locations - default endpoint is regional endpoint")]
        [DataRow(false, false, false, true, DisplayName = "Write request - Single master - no preferred locations - default endpoint is regional endpoint")]
        public void VerifyRegionExcludedTest(
            bool isReadRequest,
            bool useMultipleWriteLocations,
            bool usesPreferredLocations,
            bool isDefaultEndpointAlsoRegionEndpoint)
        {
            bool enableEndpointDiscovery = true;

            ReadOnlyCollection<string> preferredList = usesPreferredLocations ?
                isReadRequest ?
                    new List<string> {
                        "location4",
                        "location2",
                        "location1"
                    }.AsReadOnly() :
                    new List<string> {
                        "location3",
                        "location2",
                        "location1"
                    }.AsReadOnly() :
                isReadRequest ?
                    new List<string>() {
                        "default",
                        "location1",
                        "location2",
                        "location4"
                    }.AsReadOnly() :
                    new List<string>() {
                        "default",
                        "location1",
                        "location2",
                        "location3"
                    }.AsReadOnly();

            List<List<string>> excludeRegionCases = isReadRequest ?
            new List<List<string>>()
            {
                new List<string> { "location1" },
                new List<string> { "location2" },
                new List<string> { "location4" },
                new List<string> { "location1", "location2" },
                new List<string> { "location1", "location4" },
                new List<string> { "location2", "location4" },
                new List<string> { "location1", "location2", "location4" },
                new List<string> { "location1", "location2", "location3", "location4" },
            } : new List<List<string>>()
            {
                new List<string> { "location1" },
                new List<string> { "location2" },
                new List<string> { "location3" },
                new List<string> { "location1", "location2" },
                new List<string> { "location1", "location3" },
                new List<string> { "location2", "location3" },
                new List<string> { "location1", "location2", "location3" }
            };

            foreach (List<string> excludeRegions in excludeRegionCases)
            {
                using GlobalEndpointManager endpointManager = this.Initialize(
                useMultipleWriteLocations: useMultipleWriteLocations,
                enableEndpointDiscovery: enableEndpointDiscovery,
                isPreferredLocationsListEmpty: !usesPreferredLocations,
                preferedRegionListOverride: preferredList,
                enforceSingleMasterSingleWriteLocation: true,
                isExcludeRegionsTest: true,
                isDefaultEndpointARegionalEndpoint: isDefaultEndpointAlsoRegionEndpoint);

                endpointManager.InitializeAccountPropertiesAndStartBackgroundRefresh(this.databaseAccount);
                ClientRetryPolicy retryPolicy = this.CreateClientRetryPolicy(enableEndpointDiscovery: true, endpointManager: endpointManager);

                using (DocumentServiceRequest request = this.CreateRequest(isReadRequest: isReadRequest, isMasterResourceType: false))
                {
                    request.RequestContext.ExcludeRegions = excludeRegions;
                    ReadOnlyCollection<Uri> applicableEndpoints;

                    if (!isReadRequest && !useMultipleWriteLocations)
                    {
                        List<Uri> applicableEndpointsInner = new List<Uri>(1);

                        Assert.IsNotNull(this.cache.WriteEndpoints);
                        Assert.IsTrue(this.cache.WriteEndpoints.Count > 0);

                        applicableEndpointsInner.Add(this.cache.WriteEndpoints[0]);
                        applicableEndpoints = applicableEndpointsInner.AsReadOnly();
                    }
                    else
                    {
                        applicableEndpoints = this.cache.GetApplicableEndpoints(request, isReadRequest);
                    }

                    Uri endpoint = endpointManager.ResolveServiceEndpoint(request);
                    ReadOnlyCollection<Uri> applicableRegions = this.GetApplicableRegions(isReadRequest, useMultipleWriteLocations, usesPreferredLocations, excludeRegions, isDefaultEndpointAlsoRegionEndpoint);

                    Assert.AreEqual(applicableRegions.Count, applicableEndpoints.Count);
                    for (int i = 0; i < applicableRegions.Count; i++)
                    {
                        Assert.AreEqual(applicableRegions[i], applicableEndpoints[i]);
                    }

                    Assert.AreEqual(applicableRegions[0], endpoint);
                }
            }

        }

        [TestMethod]
        [Description("Validates that read fallback uses WriteEndpoints[0] when PPAF is enabled, and defaultEndpoint when PPAF is disabled. Regression test for issue #5821.")]
        public void ValidateReadFallbackUsesWriteEndpointAfterHubSwitch()
        {
            // Arrange: Single-master account with two regions.
            // Hub region (write) starts at "location1", read available at both "location1" and "location2".
            Collection<AccountRegion> writeLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            Collection<AccountRegion> readLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
            };

            AccountProperties initialAccount = new AccountProperties
            {
                ReadLocationsInternal = readLocations,
                WriteLocationsInternal = writeLocations,
                EnableMultipleWriteLocations = false,
            };

            // defaultEndpoint is region-agnostic (static, never updated)
            Uri defaultEndpoint = new Uri("https://myaccount.documents.azure.com");

            // PPAF enabled — read fallback should use WriteEndpoints[0]
            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "location1" }.AsReadOnly(),
                defaultEndpoint: defaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 10,
                useMultipleWriteLocations: false,
                isPartitionLevelFailoverEnabled: () => true);

            cache.OnDatabaseAccountRead(initialAccount);

            // Act 1: Read with ExcludeRegions == preferred regions → all excluded → fallback to WriteEndpoints[0]
            using (DocumentServiceRequest readRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey))
            {
                readRequest.RequestContext.ExcludeRegions = new List<string> { "location1" };
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(readRequest, isReadRequest: true);

                Assert.AreEqual(1, endpoints.Count);
                Assert.AreEqual(
                    LocationCacheTests.Location1Endpoint,
                    endpoints[0],
                    "With PPAF enabled, read fallback should use WriteEndpoints[0], not defaultEndpoint.");
            }

            // Act 2: Simulate hub switch — write region moves from location1 to location2
            Collection<AccountRegion> newWriteLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
            };

            Collection<AccountRegion> newReadLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            AccountProperties updatedAccount = new AccountProperties
            {
                ReadLocationsInternal = newReadLocations,
                WriteLocationsInternal = newWriteLocations,
                EnableMultipleWriteLocations = false,
            };

            cache.OnDatabaseAccountRead(updatedAccount);

            // Act 3: Same read after hub switch — WriteEndpoints[0] should now be location2
            using (DocumentServiceRequest readRequest2 = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey))
            {
                readRequest2.RequestContext.ExcludeRegions = new List<string> { "location1" };
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(readRequest2, isReadRequest: true);

                Assert.AreEqual(1, endpoints.Count);
                Assert.AreEqual(
                    LocationCacheTests.Location2Endpoint,
                    endpoints[0],
                    "After hub switch, read fallback should track the new write region (location2).");
            }

            // Act 4: Verify write requests still use defaultEndpoint as fallback (unchanged)
            using (DocumentServiceRequest writeRequest = DocumentServiceRequest.Create(
                OperationType.Create,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey))
            {
                writeRequest.RequestContext.ExcludeRegions = new List<string> { "location1", "location2" };
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(writeRequest, isReadRequest: false);

                Assert.AreEqual(1, endpoints.Count);
                Assert.AreEqual(
                    defaultEndpoint,
                    endpoints[0],
                    "Write fallback should still use defaultEndpoint.");
            }
        }

        [TestMethod]
        [Description("Validates that when PPAF is disabled, read fallback uses defaultEndpoint (original behavior).")]
        public void ValidateReadFallbackUsesDefaultEndpointWhenPpafDisabled()
        {
            Collection<AccountRegion> writeLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            Collection<AccountRegion> readLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
            };

            AccountProperties account = new AccountProperties
            {
                ReadLocationsInternal = readLocations,
                WriteLocationsInternal = writeLocations,
                EnableMultipleWriteLocations = false,
            };

            Uri defaultEndpoint = new Uri("https://myaccount.documents.azure.com");

            // PPAF disabled — read fallback should use defaultEndpoint (original behavior)
            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "location1" }.AsReadOnly(),
                defaultEndpoint: defaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 10,
                useMultipleWriteLocations: false,
                isPartitionLevelFailoverEnabled: () => false);

            cache.OnDatabaseAccountRead(account);

            using (DocumentServiceRequest readRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey))
            {
                readRequest.RequestContext.ExcludeRegions = new List<string> { "location1" };
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(readRequest, isReadRequest: true);

                Assert.AreEqual(1, endpoints.Count);
                Assert.AreEqual(
                    defaultEndpoint,
                    endpoints[0],
                    "With PPAF disabled, read fallback should use defaultEndpoint.");
            }
        }

        [TestMethod]
        [Description("Validates dynamic PPAF toggle: behavior changes when PPAF is enabled/disabled at runtime.")]
        public void ValidateReadFallbackReactsToDynamicPpafToggle()
        {
            Collection<AccountRegion> writeLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            Collection<AccountRegion> readLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
            };

            AccountProperties account = new AccountProperties
            {
                ReadLocationsInternal = readLocations,
                WriteLocationsInternal = writeLocations,
                EnableMultipleWriteLocations = false,
            };

            Uri defaultEndpoint = new Uri("https://myaccount.documents.azure.com");

            // Start with PPAF disabled, toggle dynamically
            bool ppafEnabled = false;
            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "location1" }.AsReadOnly(),
                defaultEndpoint: defaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 10,
                useMultipleWriteLocations: false,
                isPartitionLevelFailoverEnabled: () => ppafEnabled);

            cache.OnDatabaseAccountRead(account);

            // PPAF off → defaultEndpoint
            using (DocumentServiceRequest req = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey))
            {
                req.RequestContext.ExcludeRegions = new List<string> { "location1" };
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(req, isReadRequest: true);
                Assert.AreEqual(defaultEndpoint, endpoints[0], "PPAF off: should use defaultEndpoint.");
            }

            // Toggle PPAF on → WriteEndpoints[0]
            ppafEnabled = true;
            using (DocumentServiceRequest req = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey))
            {
                req.RequestContext.ExcludeRegions = new List<string> { "location1" };
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(req, isReadRequest: true);
                Assert.AreEqual(LocationCacheTests.Location1Endpoint, endpoints[0], "PPAF on: should use WriteEndpoints[0].");
            }
        }

        [TestMethod]
        [Description("Validates that when a PPAF partition-level override (LocationEndpointToRoute) is set, " +
            "ResolveServiceEndpoint returns it directly, bypassing ExcludeRegions filtering entirely.")]
        public void ValidateResolveServiceEndpoint_PPAFOverride_WinsOverExcludeRegions()
        {
            // Arrange: PPAF enabled, single preferred region "location1"
            Collection<AccountRegion> writeLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            Collection<AccountRegion> readLocations = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
            };

            AccountProperties account = new AccountProperties
            {
                ReadLocationsInternal = readLocations,
                WriteLocationsInternal = writeLocations,
                EnableMultipleWriteLocations = false,
            };

            Uri defaultEndpoint = new Uri("https://myaccount.documents.azure.com");

            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "location1" }.AsReadOnly(),
                defaultEndpoint: defaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 10,
                useMultipleWriteLocations: false,
                isPartitionLevelFailoverEnabled: () => true);

            cache.OnDatabaseAccountRead(account);

            // Simulate PPAF partition-level override: partition failed over to location2
            Uri ppafOverrideEndpoint = LocationCacheTests.Location2Endpoint;

            using (DocumentServiceRequest readRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey))
            {
                // ExcludeRegions == PreferredRegions → would normally trigger fallback
                readRequest.RequestContext.ExcludeRegions = new List<string> { "location1" };

                // Set PPAF override (as GlobalPartitionEndpointManagerCore would do)
                readRequest.RequestContext.RouteToLocation(ppafOverrideEndpoint);

                // Act
                Uri resolved = cache.ResolveServiceEndpoint(readRequest);

                // Assert: PPAF override wins at L341 — ExcludeRegions is never evaluated
                Assert.AreEqual(
                    ppafOverrideEndpoint,
                    resolved,
                    "When a PPAF partition-level override (LocationEndpointToRoute) is present, " +
                    "ResolveServiceEndpoint should short-circuit and return it, ignoring ExcludeRegions.");
            }
        }

        [TestMethod]
        public void ValidateThinClientReadFallbackToWriteEndpointTest()
        {
            // Arrange:
            Collection<AccountRegion> normalReads = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ReadLocation", Endpoint = "https://readlocation.documents.azure.com" }
            };

            Collection<AccountRegion> normalWrites = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "WriteLocation", Endpoint = "https://writelocation.documents.azure.com" }
            };

            Collection<AccountRegion> thinClientReads = new Collection<AccountRegion>(); // 👈 simulate NO thin client read locations

            Collection<AccountRegion> thinClientWrites = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ThinClientWriteLocation", Endpoint = "https://thinclient-write.documents.azure.com:10250/" }
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = normalReads,
                WriteLocationsInternal = normalWrites,
                ThinClientReadableLocationsInternal = thinClientReads,
                ThinClientWritableLocationsInternal = thinClientWrites,
                EnableMultipleWriteLocations = false
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string>()),
                defaultEndpoint: new Uri("https://defaultendpoint.documents.azure.com"),
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: false);

            cache.OnDatabaseAccountRead(accountProps);

            // Act:
            using (DocumentServiceRequest readRequest = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey))
            {
                Uri resolvedReadEndpoint = cache.ResolveThinClientEndpoint(readRequest, isReadRequest: true);

                // Assert:
                Assert.AreEqual("https://thinclient-write.documents.azure.com:10250/", resolvedReadEndpoint.AbsoluteUri,
                    "Read request should fallback to thin client write endpoint when no thin client read endpoint is available.");
            }
        }

        [TestMethod]
        public void ValidateThinClientLocationCacheFlowTest()
        {
            // Arrange: 
            Collection<AccountRegion> normalReads = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ReadLocation", Endpoint = "https://readlocation.documents.azure.com" }
            };

            Collection<AccountRegion> normalWrites = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "WriteLocation", Endpoint = "https://writelocation.documents.azure.com" }
            };

            Collection<AccountRegion> thinClientReads = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ThinClientReadLocation", Endpoint = "https://thinclient-read.documents.azure.com:10250/" }
            };

            Collection<AccountRegion> thinClientWrites = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ThinClientWriteLocation", Endpoint = "https://thinclient-write.documents.azure.com:10250/" }
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = normalReads,
                WriteLocationsInternal = normalWrites,
                ThinClientReadableLocationsInternal = thinClientReads,
                ThinClientWritableLocationsInternal = thinClientWrites,
                EnableMultipleWriteLocations = false
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string>()),
                defaultEndpoint: new Uri("https://defaultendpoint.documents.azure.com"),
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: false);

            // Act: 
            cache.OnDatabaseAccountRead(accountProps);

            // Create a read request
            DocumentServiceRequest readRequest = DocumentServiceRequest.Create(
                OperationType.Read,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);

            Uri resolvedThinRead = cache.ResolveThinClientEndpoint(readRequest, isReadRequest: true);

            // Create a write request
            DocumentServiceRequest writeRequest = DocumentServiceRequest.Create(
                OperationType.Create,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);

            Uri resolvedThinWrite = cache.ResolveThinClientEndpoint(writeRequest, isReadRequest: false);

            // Assert:
            Assert.AreEqual("https://thinclient-read.documents.azure.com:10250/", resolvedThinRead.AbsoluteUri,
                "ThinClient read endpoint must match the one we provided in ThinClientReadableLocationsInternal");

            Assert.AreEqual("https://thinclient-write.documents.azure.com:10250/", resolvedThinWrite.AbsoluteUri,
                "ThinClient write endpoint must match the one we provided in ThinClientWritableLocationsInternal");

            Assert.AreEqual("https://readlocation.documents.azure.com/", cache.ReadEndpoints[0].AbsoluteUri);
            Assert.AreEqual("https://writelocation.documents.azure.com/", cache.WriteEndpoints[0].AbsoluteUri);
        }

        [TestMethod]
        public void PreferenceChangeImmediatelyReordersNormalAndThinClientEndpoints()
        {
            AccountProperties accountProperties = new AccountProperties
            {
                ReadLocationsInternal = new Collection<AccountRegion>
                {
                    new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                    new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() }
                },
                WriteLocationsInternal = new Collection<AccountRegion>
                {
                    new AccountRegion { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                    new AccountRegion { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() }
                },
                ThinClientReadableLocationsInternal = new Collection<AccountRegion>
                {
                    new AccountRegion { Name = "location1", Endpoint = "https://location1.documents.azure.com:10650/" },
                    new AccountRegion { Name = "location2", Endpoint = "https://location2.documents.azure.com:10650/" }
                },
                ThinClientWritableLocationsInternal = new Collection<AccountRegion>
                {
                    new AccountRegion { Name = "location1", Endpoint = "https://location1.documents.azure.com:10650/" },
                    new AccountRegion { Name = "location2", Endpoint = "https://location2.documents.azure.com:10650/" }
                },
                EnableMultipleWriteLocations = true
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "location1", "location2" }.AsReadOnly(),
                defaultEndpoint: LocationCacheTests.DefaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 10,
                useMultipleWriteLocations: true);
            cache.OnDatabaseAccountRead(accountProperties);

            cache.OnLocationPreferenceChanged(
                new List<string> { "location2", "location1" }.AsReadOnly());

            Assert.AreEqual(LocationCacheTests.Location2Endpoint, cache.ReadEndpoints[0]);
            Assert.AreEqual(LocationCacheTests.Location2Endpoint, cache.WriteEndpoints[0]);
            Assert.AreEqual("location2.documents.azure.com", cache.ThinClientReadEndpoints[0].Host);
            Assert.AreEqual("location2.documents.azure.com", cache.ThinClientWriteEndpoints[0].Host);
        }

        /// <summary>
        /// Regression test for the thin-client kill-switch: <see cref="LocationCache.HasThinClientReadLocations"/>
        /// and <see cref="LocationCache.HasThinClientWriteLocations"/> must each track the most
        /// recent <see cref="LocationCache.OnDatabaseAccountRead"/> snapshot — independently per
        /// direction — so the SDK falls back to plain gateway on the very next request when the
        /// service withdraws thin-client locations, with no client restart. Mirrors Java SDK
        /// <c>GlobalEndpointManager.hasThinClientReadLocations</c>, extended with an independent
        /// write flag because .NET dispatches reads vs writes through separate gates.
        /// </summary>
        [TestMethod]
        public void HasThinClientLocationsTracksRefreshesPerDirection()
        {
            LocationCache cache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string>()),
                defaultEndpoint: new Uri("https://default.documents.azure.com"),
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: false);

            // Initial state — before any account read: both flags must be false.
            Assert.IsFalse(cache.HasThinClientReadLocations);
            Assert.IsFalse(cache.HasThinClientWriteLocations);

            // Service advertises both directions → both flags true.
            cache.OnDatabaseAccountRead(BuildAccountProperties(
                thinClientReadEndpoint: "https://thin-read.documents.azure.com:10250/",
                thinClientWriteEndpoint: "https://thin-write.documents.azure.com:10250/"));
            Assert.IsTrue(cache.HasThinClientReadLocations);
            Assert.IsTrue(cache.HasThinClientWriteLocations);

            // Service withdraws reads only → reads flip false, writes stay true (proves
            // independence: a regression that aliased the two flags would fail here).
            cache.OnDatabaseAccountRead(BuildAccountProperties(
                thinClientReadEndpoint: null,
                thinClientWriteEndpoint: "https://thin-write.documents.azure.com:10250/"));
            Assert.IsFalse(cache.HasThinClientReadLocations);
            Assert.IsTrue(cache.HasThinClientWriteLocations);

            // Service withdraws everything (kill-switch fully engaged) → both flags false.
            cache.OnDatabaseAccountRead(BuildAccountProperties(
                thinClientReadEndpoint: null,
                thinClientWriteEndpoint: null));
            Assert.IsFalse(cache.HasThinClientReadLocations);
            Assert.IsFalse(cache.HasThinClientWriteLocations);

            // Service re-advertises both directions → both flags come back true (re-engagement).
            cache.OnDatabaseAccountRead(BuildAccountProperties(
                thinClientReadEndpoint: "https://thin-read.documents.azure.com:10250/",
                thinClientWriteEndpoint: "https://thin-write.documents.azure.com:10250/"));
            Assert.IsTrue(cache.HasThinClientReadLocations);
            Assert.IsTrue(cache.HasThinClientWriteLocations);
        }

        private static AccountProperties BuildAccountProperties(
            string thinClientReadEndpoint,
            string thinClientWriteEndpoint)
        {
            static Collection<AccountRegion> ToCollection(string endpoint)
            {
                return endpoint == null
                ? new Collection<AccountRegion>()
                : new Collection<AccountRegion> { new AccountRegion { Name = "region1", Endpoint = endpoint } };
            }

            return new AccountProperties
            {
                ReadLocationsInternal = new Collection<AccountRegion>
                {
                    new AccountRegion { Name = "region1", Endpoint = "https://read.documents.azure.com" }
                },
                WriteLocationsInternal = new Collection<AccountRegion>
                {
                    new AccountRegion { Name = "region1", Endpoint = "https://write.documents.azure.com" }
                },
                ThinClientReadableLocationsInternal = ToCollection(thinClientReadEndpoint),
                ThinClientWritableLocationsInternal = ToCollection(thinClientWriteEndpoint),
                EnableMultipleWriteLocations = false
            };
        }


        [DataTestMethod]
        [DataRow(true, "https://region2-read.documents.azure.com:10250/", DisplayName = "Read request honors ExcludeRegions on multi-write account")]
        [DataRow(false, "https://region2-write.documents.azure.com:10250/", DisplayName = "Write request honors ExcludeRegions on multi-write account")]
        public void ValidateResolveThinClientEndpoint_MultiWriteAccount_HonorsExcludeRegionsForBothReadAndWriteTest(
            bool isReadRequest,
            string expectedThinClientEndpointUri)
        {
            LocationCache cache = BuildMultiWriteThinClientCacheForExcludeRegionsTest();

            DocumentServiceRequest request = DocumentServiceRequest.Create(
                isReadRequest ? OperationType.Read : OperationType.Create,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);
            request.RequestContext.ExcludeRegions = new List<string> { "Region1", "Region3" };

            Uri resolved = cache.ResolveThinClientEndpoint(request, isReadRequest);

            Assert.AreEqual(
                expectedThinClientEndpointUri,
                resolved.AbsoluteUri,
                $"isReadRequest={isReadRequest} must pin to Region2's thin client {(isReadRequest ? "read" : "write")} endpoint (the only non-excluded preferred region).");
        }

        [DataTestMethod]
        [DataRow(true, DisplayName = "Read request falls back to ThinClientWriteEndpoints[0] when all preferred regions excluded")]
        [DataRow(false, DisplayName = "Write request falls back to ThinClientWriteEndpoints[0] when all preferred regions excluded")]
        public void ValidateResolveThinClientEndpoint_AllPreferredRegionsExcluded_FallsBackToPrimaryThinClientWriteEndpointTest(bool isReadRequest)
        {
            LocationCache cache = BuildMultiWriteThinClientCacheForExcludeRegionsTest();

            Uri expectedFallback = cache.ThinClientWriteEndpoints[0];

            DocumentServiceRequest request = DocumentServiceRequest.Create(
                isReadRequest ? OperationType.Read : OperationType.Create,
                ResourceType.Document,
                AuthorizationTokenType.PrimaryMasterKey);
            request.RequestContext.ExcludeRegions = new List<string> { "Region1", "Region2", "Region3" };

            Uri resolved = cache.ResolveThinClientEndpoint(request, isReadRequest);

            Assert.AreEqual(
                expectedFallback,
                resolved,
                "When every preferred region is excluded, resolution must fall back to ThinClientWriteEndpoints[0] regardless of read/write.");
        }

        [TestMethod]
        public void ValidateResolveThinClientEndpoint_SingleWriteAccount_ReadHonorsExcludeRegions_WriteFallsBackToPrimaryTest()
        {
            // Single-master account: 1 write region (Region1) + 3 read regions (Region1, Region2, Region3).
            // Reads honor ExcludeRegions; writes always pin to the single write region (regardless of ExcludeRegions).
            // Distinct read vs write thin client hostnames so wrong-dictionary regressions fail the assertion.
            Collection<AccountRegion> writeRegions = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1.documents.azure.com" },
            };

            Collection<AccountRegion> readRegions = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1.documents.azure.com" },
                new AccountRegion { Name = "Region2", Endpoint = "https://region2.documents.azure.com" },
                new AccountRegion { Name = "Region3", Endpoint = "https://region3.documents.azure.com" },
            };

            Collection<AccountRegion> thinClientWrites = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1-write.documents.azure.com:10250/" },
            };

            Collection<AccountRegion> thinClientReads = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1-read.documents.azure.com:10250/" },
                new AccountRegion { Name = "Region2", Endpoint = "https://region2-read.documents.azure.com:10250/" },
                new AccountRegion { Name = "Region3", Endpoint = "https://region3-read.documents.azure.com:10250/" },
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = readRegions,
                WriteLocationsInternal = writeRegions,
                ThinClientReadableLocationsInternal = thinClientReads,
                ThinClientWritableLocationsInternal = thinClientWrites,
                EnableMultipleWriteLocations = false,
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "Region1", "Region2", "Region3" }.AsReadOnly(),
                defaultEndpoint: new Uri("https://defaultendpoint.documents.azure.com"),
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: false);

            cache.OnDatabaseAccountRead(accountProps);

            List<string> excludeRegions = new List<string> { "Region1", "Region2" };

            DocumentServiceRequest readRequest = DocumentServiceRequest.Create(
                OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            readRequest.RequestContext.ExcludeRegions = excludeRegions;
            Assert.AreEqual(
                "https://region3-read.documents.azure.com:10250/",
                cache.ResolveThinClientEndpoint(readRequest, isReadRequest: true).AbsoluteUri,
                "Single-master read with two preferred regions excluded must pin to the remaining preferred read region.");

            DocumentServiceRequest writeRequest = DocumentServiceRequest.Create(
                OperationType.Create, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            writeRequest.RequestContext.ExcludeRegions = excludeRegions;
            Assert.AreEqual(
                "https://region1-write.documents.azure.com:10250/",
                cache.ResolveThinClientEndpoint(writeRequest, isReadRequest: false).AbsoluteUri,
                "Single-master write must route to the only thin client write endpoint regardless of ExcludeRegions.");
        }

        private static LocationCache BuildMultiWriteThinClientCacheForExcludeRegionsTest()
        {
            // Gateway regions are shared (gateway port 443) but thin client read and write endpoints
            // use distinct hostnames so a wrong-dictionary regression (e.g., reads accidentally
            // resolving from the write dictionary or vice versa) fails the assertion.
            Collection<AccountRegion> regions = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1.documents.azure.com" },
                new AccountRegion { Name = "Region2", Endpoint = "https://region2.documents.azure.com" },
                new AccountRegion { Name = "Region3", Endpoint = "https://region3.documents.azure.com" },
            };

            Collection<AccountRegion> thinClientWriteRegions = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1-write.documents.azure.com:10250/" },
                new AccountRegion { Name = "Region2", Endpoint = "https://region2-write.documents.azure.com:10250/" },
                new AccountRegion { Name = "Region3", Endpoint = "https://region3-write.documents.azure.com:10250/" },
            };

            Collection<AccountRegion> thinClientReadRegions = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = "https://region1-read.documents.azure.com:10250/" },
                new AccountRegion { Name = "Region2", Endpoint = "https://region2-read.documents.azure.com:10250/" },
                new AccountRegion { Name = "Region3", Endpoint = "https://region3-read.documents.azure.com:10250/" },
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = regions,
                WriteLocationsInternal = regions,
                ThinClientReadableLocationsInternal = thinClientReadRegions,
                ThinClientWritableLocationsInternal = thinClientWriteRegions,
                EnableMultipleWriteLocations = true,
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new List<string> { "Region1", "Region2", "Region3" }.AsReadOnly(),
                defaultEndpoint: new Uri("https://defaultendpoint.documents.azure.com"),
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: true);

            cache.OnDatabaseAccountRead(accountProps);
            return cache;
        }


        private ReadOnlyCollection<Uri> GetApplicableRegions(bool isReadRequest, bool useMultipleWriteLocations, bool usesPreferredLocations, List<string> excludeRegions, bool isDefaultEndpointARegionalEndpoint)
        {
            // exclusion of write region for single-write maps to first available write region
            if (!isReadRequest && !useMultipleWriteLocations)
            {
                return new List<Uri>() { LocationCacheTests.Location1Endpoint }.AsReadOnly();
            }

            Dictionary<string, Uri> readWriteLocations = usesPreferredLocations ?
                isReadRequest ?
                    new Dictionary<string, Uri>()
                    {
                        {"location4", LocationCacheTests.Location4Endpoint },
                        {"location2", LocationCacheTests.Location2Endpoint },
                        {"location1", LocationCacheTests.Location1Endpoint },
                    } :
                    useMultipleWriteLocations ?
                        new Dictionary<string, Uri>()
                        {
                            {"location3", LocationCacheTests.Location3Endpoint },
                            {"location2", LocationCacheTests.Location2Endpoint },
                            {"location1", LocationCacheTests.Location1Endpoint },
                        } :
                        new Dictionary<string, Uri>()
                        {
                        } :
                isReadRequest ?
                    new Dictionary<string, Uri>()
                    {
                        {"location1", LocationCacheTests.Location1Endpoint },
                        {"location2", LocationCacheTests.Location2Endpoint },
                        {"location3", LocationCacheTests.Location3Endpoint },
                        {"location4", LocationCacheTests.Location4Endpoint },
                    } :
                    useMultipleWriteLocations ?
                        new Dictionary<string, Uri>()
                        {
                            {"location1", LocationCacheTests.Location1Endpoint },
                            {"location2", LocationCacheTests.Location2Endpoint },
                            {"location3", LocationCacheTests.Location3Endpoint },
                        } :
                        new Dictionary<string, Uri>()
                        {
                        };

            List<Uri> applicableRegions = new List<Uri>();

            // exclude regions applies when
            //  1. preferred regions are set
            //  2. preferred regions aren't set and default endpoint isn't a regional endpoint
            if (usesPreferredLocations || (!usesPreferredLocations && !isDefaultEndpointARegionalEndpoint))
            {
                foreach (string region in readWriteLocations.Keys)
                {
                    if (!excludeRegions.Contains(region))
                    {
                        applicableRegions.Add(readWriteLocations[region]);
                    }
                }
            }

            if (applicableRegions.Count == 0)
            {
                if (isDefaultEndpointARegionalEndpoint)
                {
                    applicableRegions.Add(LocationCacheTests.DefaultRegionalEndpoint);
                }
                else
                {
                    applicableRegions.Add(LocationCacheTests.DefaultEndpoint);
                }
            }

            return applicableRegions.AsReadOnly();
        }

        private static AccountProperties CreateDatabaseAccount(
            bool useMultipleWriteLocations,
            bool enforceSingleMasterSingleWriteLocation)
        {
            Collection<AccountRegion> writeLocations = new Collection<AccountRegion>()
                {
                    { new AccountRegion() { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() } },
                    { new AccountRegion() { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() } },
                    { new AccountRegion() { Name = "location3", Endpoint = LocationCacheTests.Location3Endpoint.ToString() } },
                };

            if (!useMultipleWriteLocations
                && enforceSingleMasterSingleWriteLocation)
            {
                // Some pre-existing tests depend on the account having multiple write locations even on single master setup
                // Newer tests can correctly define a single master account (single write region) without breaking existing tests
                writeLocations =
                    new Collection<AccountRegion>()
                    {
                        { new AccountRegion() { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() } }
                    };
            }

            AccountProperties databaseAccount = new AccountProperties()
            {
                EnableMultipleWriteLocations = useMultipleWriteLocations,
                // ReadLocations should be a superset of WriteLocations
                ReadLocationsInternal = new Collection<AccountRegion>()
                    {
                        { new AccountRegion() { Name = "location1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() } },
                        { new AccountRegion() { Name = "location2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() } },
                        { new AccountRegion() { Name = "location3", Endpoint = LocationCacheTests.Location3Endpoint.ToString() } },
                        { new AccountRegion() { Name = "location4", Endpoint = LocationCacheTests.Location4Endpoint.ToString() } },
                    },
                WriteLocationsInternal = writeLocations
            };

            return databaseAccount;
        }

        private GlobalEndpointManager Initialize(
            bool useMultipleWriteLocations,
            bool enableEndpointDiscovery,
            bool isPreferredLocationsListEmpty,
            bool enforceSingleMasterSingleWriteLocation = false, // Some tests depend on the Initialize to create an account with multiple write locations, even when not multi master
            ReadOnlyCollection<string> preferedRegionListOverride = null,
            bool enablePartitionLevelFailover = false,
            bool isExcludeRegionsTest = false,
            bool isDefaultEndpointARegionalEndpoint = false)
        {
            this.databaseAccount = LocationCacheTests.CreateDatabaseAccount(
                useMultipleWriteLocations,
                enforceSingleMasterSingleWriteLocation);

            if (isPreferredLocationsListEmpty)
            {
                this.preferredLocations = new List<string>().AsReadOnly();
            }
            else
            {
                // Allow for override at the test method level if needed
                this.preferredLocations = preferedRegionListOverride ?? new List<string>()
                {
                    "location1",
                    "location2",
                    "location3"
                }.AsReadOnly();
            }

            this.cache = new LocationCache(
                this.preferredLocations,
                isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint,
                enableEndpointDiscovery,
                10,
                useMultipleWriteLocations);

            this.cache.OnDatabaseAccountRead(this.databaseAccount);

            this.mockedClient = new Mock<IDocumentClientInternal>();
            this.mockedClient.Setup(owner => owner.ServiceEndpoint).Returns(isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint);
            this.mockedClient.Setup(owner => owner.GetDatabaseAccountInternalAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>())).ReturnsAsync(this.databaseAccount);

            ConnectionPolicy connectionPolicy = new ConnectionPolicy()
            {
                EnableEndpointDiscovery = enableEndpointDiscovery,
                UseMultipleWriteLocations = useMultipleWriteLocations,
            };

            foreach (string preferredLocation in this.preferredLocations)
            {
                connectionPolicy.PreferredLocations.Add(preferredLocation);
            }

            GlobalEndpointManager endpointManager = new GlobalEndpointManager(this.mockedClient.Object, connectionPolicy);

            this.partitionKeyRangeLocationCache = enablePartitionLevelFailover
                ? new GlobalPartitionEndpointManagerCore(
                    endpointManager,
                    isPartitionLevelFailoverEnabled: true,
                    isPartitionLevelCircuitBreakerEnabled: true)
                : GlobalPartitionEndpointManagerNoOp.Instance;

            return endpointManager;
        }

        private async Task ValidateLocationCacheAsync(
            bool useMultipleWriteLocations,
            bool endpointDiscoveryEnabled,
            bool isPreferredListEmpty,
            bool isDefaultEndpointARegionalEndpoint)
        {
            // hardcoded to represent - (location1, location2, location3) as the write regions (with and without preferred regions set)
            int maxWriteLocationIndex = 3;

            // hardcoded to represent - (location1, location2, location3, location4) as the account regions and (location1, location2, location3)
            // as the read regions (with preferred regions set)
            int maxReadLocationIndex = isPreferredListEmpty ? 4 : 3;

            if (isPreferredListEmpty && isDefaultEndpointARegionalEndpoint)
            {
                maxWriteLocationIndex = 1;
                maxReadLocationIndex = 1;
            }

            for (int writeLocationIndex = 0; writeLocationIndex < maxWriteLocationIndex; writeLocationIndex++)
            {
                for (int readLocationIndex = 0; readLocationIndex < maxReadLocationIndex; readLocationIndex++)
                {
                    using GlobalEndpointManager endpointManager = this.Initialize(
                        useMultipleWriteLocations: useMultipleWriteLocations,
                        enableEndpointDiscovery: endpointDiscoveryEnabled,
                        isPreferredLocationsListEmpty: isPreferredListEmpty,
                        isDefaultEndpointARegionalEndpoint: isDefaultEndpointARegionalEndpoint);

                    ReadOnlyCollection<Uri> currentWriteEndpoints = this.cache.WriteEndpoints;
                    ReadOnlyCollection<Uri> currentReadEndpoints = this.cache.ReadEndpoints;

                    for (int i = 0; i < readLocationIndex; i++)
                    {
                        this.cache.MarkEndpointUnavailableForRead(new Uri(this.databaseAccount.ReadLocationsInternal[i].Endpoint));
                        endpointManager.MarkEndpointUnavailableForRead(new Uri(this.databaseAccount.ReadLocationsInternal[i].Endpoint));
                    }

                    for (int i = 0; i < writeLocationIndex; i++)
                    {
                        this.cache.MarkEndpointUnavailableForWrite(new Uri(this.databaseAccount.WriteLocationsInternal[i].Endpoint));
                        endpointManager.MarkEndpointUnavailableForWrite(
                             new Uri(this.databaseAccount.WriteLocationsInternal[i].Endpoint));
                    }

                    Dictionary<string, Uri> writeEndpointByLocation = this.databaseAccount.WriteLocationsInternal.ToDictionary(
                        location => location.Name,
                        location => new Uri(location.Endpoint));

                    Dictionary<string, Uri> readEndpointByLocation = this.databaseAccount.ReadLocationsInternal.ToDictionary(
                        location => location.Name,
                        location => new Uri(location.Endpoint));

                    List<Uri> accountLevelReadEndpoints = this.databaseAccount.ReadLocationsInternal
                        .Where(accountRegion => readEndpointByLocation.ContainsKey(accountRegion.Name))
                        .Select(accountRegion => readEndpointByLocation[accountRegion.Name])
                        .ToList();

                    List<Uri> accountLevelWriteEndpoints = this.databaseAccount.WriteLocationsInternal
                        .Where(accountRegion => writeEndpointByLocation.ContainsKey(accountRegion.Name))
                        .Select(accountRegion => writeEndpointByLocation[accountRegion.Name])
                        .ToList();

                    ReadOnlyCollection<string> preferredLocationsWhenClientLevelPreferredLocationsIsEmpty = this.cache.EffectivePreferredLocations;

                    Uri[] preferredAvailableWriteEndpoints, preferredAvailableReadEndpoints;

                    if (isPreferredListEmpty)
                    {
                        preferredAvailableWriteEndpoints = preferredLocationsWhenClientLevelPreferredLocationsIsEmpty.Skip(writeLocationIndex)
                            .Where(location => writeEndpointByLocation.ContainsKey(location))
                            .Select(location => writeEndpointByLocation[location]).ToArray();

                        preferredAvailableReadEndpoints = preferredLocationsWhenClientLevelPreferredLocationsIsEmpty.Skip(readLocationIndex)
                            .Where(location => readEndpointByLocation.ContainsKey(location))
                            .Select(location => readEndpointByLocation[location]).ToArray();
                    }
                    else
                    {
                        preferredAvailableWriteEndpoints = this.preferredLocations.Skip(writeLocationIndex)
                            .Where(location => writeEndpointByLocation.ContainsKey(location))
                            .Select(location => writeEndpointByLocation[location]).ToArray();

                        preferredAvailableReadEndpoints = this.preferredLocations.Skip(readLocationIndex)
                            .Where(location => readEndpointByLocation.ContainsKey(location))
                            .Select(location => readEndpointByLocation[location]).ToArray();
                    }

                    this.ValidateEndpointRefresh(
                        useMultipleWriteLocations,
                        endpointDiscoveryEnabled,
                        isPreferredListEmpty,
                        preferredAvailableWriteEndpoints,
                        preferredAvailableReadEndpoints,
                        preferredLocationsWhenClientLevelPreferredLocationsIsEmpty,
                        preferredLocationsWhenClientLevelPreferredLocationsIsEmpty,
                        accountLevelWriteEndpoints,
                        accountLevelReadEndpoints,
                        writeLocationIndex > 0,
                        readLocationIndex > 0 &&
                        currentReadEndpoints[0] != LocationCacheTests.DefaultEndpoint,
                        currentWriteEndpoints.Count > 1,
                        currentReadEndpoints.Count > 1);

                    await this.ValidateGlobalEndpointLocationCacheRefreshAsync(endpointManager);

                    this.ValidateRequestEndpointResolution(
                        useMultipleWriteLocations,
                        endpointDiscoveryEnabled,
                        preferredAvailableWriteEndpoints,
                        preferredAvailableReadEndpoints,
                        isPreferredListEmpty,
                        isDefaultEndpointARegionalEndpoint);

                    // wait for TTL on unavailability info
                    string expirationTime = System.Configuration.ConfigurationManager.AppSettings["UnavailableLocationsExpirationTimeInSeconds"];
                    int delayInMilliSeconds = int.Parse(
                                                  expirationTime,
                                                  NumberStyles.Integer,
                                                  CultureInfo.InvariantCulture) * 1000 * 2;
                    await Task.Delay(delayInMilliSeconds);

                    string config = $"Delay{expirationTime};" +
                                     $"useMultipleWriteLocations:{useMultipleWriteLocations};" +
                                     $"endpointDiscoveryEnabled:{endpointDiscoveryEnabled};" +
                                     $"isPreferredListEmpty:{isPreferredListEmpty}";

                    CollectionAssert.AreEqual(
                        currentWriteEndpoints,
                        this.cache.WriteEndpoints,
                        "Write Endpoints failed;" +
                            $"config:{config};" +
                            $"Current:{string.Join(",", currentWriteEndpoints)};" +
                            $"Cache:{string.Join(",", this.cache.WriteEndpoints)};");

                    CollectionAssert.AreEqual(
                        currentReadEndpoints,
                        this.cache.ReadEndpoints,
                        "Read Endpoints failed;" +
                            $"config:{config};" +
                            $"Current:{string.Join(",", currentReadEndpoints)};" +
                            $"Cache:{string.Join(",", this.cache.ReadEndpoints)};");
                }
            }
        }

        private void ValidateEndpointRefresh(
            bool useMultipleWriteLocations,
            bool endpointDiscoveryEnabled,
            bool isPreferredListEmpty,
            Uri[] preferredAvailableWriteEndpoints,
            Uri[] preferredAvailableReadEndpoints,
            ReadOnlyCollection<string> preferredAvailableWriteRegions,
            ReadOnlyCollection<string> preferredAvailableReadRegions,
            List<Uri> accountLevelWriteEndpoints,
            List<Uri> accountLevelReadEndpoints,
            bool isFirstWriteEndpointUnavailable,
            bool isFirstReadEndpointUnavailable,
            bool hasMoreThanOneWriteEndpoints,
            bool hasMoreThanOneReadEndpoints)
        {
            bool shouldRefreshEndpoints = this.cache.ShouldRefreshEndpoints(out bool canRefreshInBackground);

            bool isMostPreferredLocationUnavailableForRead = isFirstReadEndpointUnavailable;
            bool isMostPreferredLocationUnavailableForWrite = !useMultipleWriteLocations && isFirstWriteEndpointUnavailable;

            if (this.preferredLocations.Count > 0 || (isPreferredListEmpty && endpointDiscoveryEnabled))
            {
                string mostPreferredReadLocationName = (isPreferredListEmpty && endpointDiscoveryEnabled) ? preferredAvailableReadRegions[0] : this.preferredLocations.FirstOrDefault(location => this.databaseAccount.ReadableRegions.Any(readLocation => readLocation.Name == location), "");
                Uri mostPreferredReadEndpoint = LocationCacheTests.EndpointByLocation[mostPreferredReadLocationName];
                isMostPreferredLocationUnavailableForRead = preferredAvailableReadEndpoints.Length == 0 || (preferredAvailableReadEndpoints[0] != mostPreferredReadEndpoint);

                if (isPreferredListEmpty && endpointDiscoveryEnabled)
                {
                    isMostPreferredLocationUnavailableForRead = preferredAvailableReadEndpoints[0] != accountLevelReadEndpoints[0];
                }

                string mostPreferredWriteLocationName = (isPreferredListEmpty && endpointDiscoveryEnabled) ? preferredAvailableWriteRegions[0] : this.preferredLocations.FirstOrDefault(location => this.databaseAccount.WritableRegions.Any(writeLocation => writeLocation.Name == location), "");
                Uri mostPreferredWriteEndpoint = LocationCacheTests.EndpointByLocation[mostPreferredWriteLocationName];

                if (useMultipleWriteLocations)
                {
                    isMostPreferredLocationUnavailableForWrite = preferredAvailableWriteEndpoints.Length == 0 || (preferredAvailableWriteEndpoints[0] != mostPreferredWriteEndpoint);
                }

                if (isPreferredListEmpty && endpointDiscoveryEnabled)
                {
                    isMostPreferredLocationUnavailableForWrite = preferredAvailableWriteEndpoints[0] != accountLevelWriteEndpoints[0];
                }
            }

            if (!endpointDiscoveryEnabled)
            {
                Assert.AreEqual(false, shouldRefreshEndpoints);
            }
            else
            {
                Assert.AreEqual(isMostPreferredLocationUnavailableForRead || isMostPreferredLocationUnavailableForWrite, shouldRefreshEndpoints);
            }

            if (shouldRefreshEndpoints)
            {
                if (isMostPreferredLocationUnavailableForRead)
                {
                    Assert.AreEqual(hasMoreThanOneReadEndpoints, canRefreshInBackground);
                }
                else if (isMostPreferredLocationUnavailableForWrite)
                {
                    Assert.AreEqual(hasMoreThanOneWriteEndpoints, canRefreshInBackground);
                }
            }
        }

        private async Task ValidateGlobalEndpointLocationCacheRefreshAsync(GlobalEndpointManager endpointManager)
        {
            IEnumerable<Task> refreshLocations = Enumerable.Range(0, 10).Select(index => Task.Factory.StartNew(() => endpointManager.RefreshLocationAsync(false)));

            await Task.WhenAll(refreshLocations);

            this.mockedClient.Verify(client => client.GetDatabaseAccountInternalAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);

            this.mockedClient.ResetCalls();

            foreach (Task task in Enumerable.Range(0, 10).Select(index => Task.Factory.StartNew(() => endpointManager.RefreshLocationAsync(false))))
            {
                await task;
            }

            this.mockedClient.Verify(client => client.GetDatabaseAccountInternalAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        }

        private void ValidateRequestEndpointResolution(
            bool useMultipleWriteLocations,
            bool endpointDiscoveryEnabled,
            Uri[] availableWriteEndpoints,
            Uri[] availableReadEndpoints,
            bool isPreferredLocationsListEmpty,
            bool isDefaultEndpointARegionalEndpoint)
        {
            Uri firstAvailableWriteEndpoint;
            Uri secondAvailableWriteEndpoint;

            if (!endpointDiscoveryEnabled)
            {
                firstAvailableWriteEndpoint = isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint;
                secondAvailableWriteEndpoint = isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint;
            }
            else if (!useMultipleWriteLocations)
            {
                firstAvailableWriteEndpoint = new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint);
                secondAvailableWriteEndpoint = new Uri(this.databaseAccount.WriteLocationsInternal[1].Endpoint);
            }
            else if (availableWriteEndpoints.Length > 1)
            {

                if (isDefaultEndpointARegionalEndpoint && isPreferredLocationsListEmpty)
                {
                    firstAvailableWriteEndpoint = LocationCacheTests.DefaultRegionalEndpoint;
                    secondAvailableWriteEndpoint = LocationCacheTests.DefaultRegionalEndpoint;
                }
                else
                {
                    firstAvailableWriteEndpoint = availableWriteEndpoints[0];
                    secondAvailableWriteEndpoint = availableWriteEndpoints[1];
                }
            }
            else if (availableWriteEndpoints.Length > 0)
            {
                if (isDefaultEndpointARegionalEndpoint && isPreferredLocationsListEmpty)
                {
                    firstAvailableWriteEndpoint = LocationCacheTests.DefaultRegionalEndpoint;
                    secondAvailableWriteEndpoint = LocationCacheTests.DefaultRegionalEndpoint;
                }
                else
                {
                    firstAvailableWriteEndpoint = availableWriteEndpoints[0];
                    secondAvailableWriteEndpoint =
                        this.databaseAccount.WriteLocationsInternal[0].Endpoint != firstAvailableWriteEndpoint.ToString() ?
                        new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint) :
                        new Uri(this.databaseAccount.WriteLocationsInternal[1].Endpoint);
                }
            }
            else
            {
                firstAvailableWriteEndpoint = isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint;
                secondAvailableWriteEndpoint = isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint;
            }

            Uri firstAvailableReadEndpoint;

            if (!endpointDiscoveryEnabled)
            {
                firstAvailableReadEndpoint = isDefaultEndpointARegionalEndpoint ? LocationCacheTests.DefaultRegionalEndpoint : LocationCacheTests.DefaultEndpoint;
            }
            else
            {
                firstAvailableReadEndpoint = availableReadEndpoints.Length > 0
                    ? availableReadEndpoints[0]
                    : LocationCacheTests.EndpointByLocation[this.preferredLocations[0]];
            }

            Uri firstWriteEndpoint = !endpointDiscoveryEnabled ?
                LocationCacheTests.DefaultEndpoint :
                new Uri(this.databaseAccount.WriteLocationsInternal[0].Endpoint);

            Uri secondWriteEndpoint = !endpointDiscoveryEnabled ?
                LocationCacheTests.DefaultEndpoint :
                new Uri(this.databaseAccount.WriteLocationsInternal[1].Endpoint);

            if (isDefaultEndpointARegionalEndpoint && !endpointDiscoveryEnabled)
            {
                firstWriteEndpoint = LocationCacheTests.DefaultRegionalEndpoint;
                secondWriteEndpoint = LocationCacheTests.DefaultRegionalEndpoint;
            }

            // If current write endpoint is unavailable, write endpoints order doesn't change
            // All write requests flip-flop between current write and alternate write endpoint
            ReadOnlyCollection<Uri> writeEndpoints = this.cache.WriteEndpoints;
            Assert.AreEqual(firstAvailableWriteEndpoint, writeEndpoints[0]);
            Assert.AreEqual(secondAvailableWriteEndpoint, this.ResolveEndpointForWriteRequest(ResourceType.Document, true));
            Assert.AreEqual(firstAvailableWriteEndpoint, this.ResolveEndpointForWriteRequest(ResourceType.Document, false));

            // Writes to other resource types should be directed to first/second write endpoint
            Assert.AreEqual(firstWriteEndpoint, this.ResolveEndpointForWriteRequest(ResourceType.Database, false));
            Assert.AreEqual(secondWriteEndpoint, this.ResolveEndpointForWriteRequest(ResourceType.Database, true));

            // Reads should be directed to available read endpoints regardless of resource type
            Assert.AreEqual(firstAvailableReadEndpoint, this.ResolveEndpointForReadRequest(true));
            Assert.AreEqual(firstAvailableReadEndpoint, this.ResolveEndpointForReadRequest(false));
        }

        /// <summary>
        /// Regression guard: a distributed-transaction read is dispatched as <see cref="OperationType.Read"/>
        /// but MUST route to the write region (where the transaction coordinator lives), never to a read-only
        /// region. This test fails loudly if DTX reads ever start resolving to read endpoints again.
        /// </summary>
        [TestMethod]
        public void ResolveServiceEndpoint_DistributedTransactionRead_RoutesToWriteEndpoint_WhenUsePreferredLocationsIsFalse()
        {
            // Single-master account where the most-preferred read region differs from the write region,
            // so a read endpoint and a write endpoint are distinguishable.
            Collection<AccountRegion> reads = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ReadRegion", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
                new AccountRegion { Name = "WriteRegion", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };
            Collection<AccountRegion> writes = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "WriteRegion", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = reads,
                WriteLocationsInternal = writes,
                EnableMultipleWriteLocations = false,
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string>() { "ReadRegion", "WriteRegion" }),
                defaultEndpoint: LocationCacheTests.DefaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: false);

            cache.OnDatabaseAccountRead(accountProps);

            // Sanity: read and write endpoints must actually differ for this test to be meaningful.
            Assert.AreEqual(LocationCacheTests.Location2Endpoint, cache.ReadEndpoints[0], "The most-preferred read region should be the read endpoint.");
            Assert.AreEqual(LocationCacheTests.Location1Endpoint, cache.WriteEndpoints[0], "The single write region should be the write endpoint.");

            // A plain document read resolves to the read region (proves the setup distinguishes the two).
            using (DocumentServiceRequest plainRead = DocumentServiceRequest.Create(OperationType.Read, ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey))
            {
                Assert.AreEqual(LocationCacheTests.Location2Endpoint, cache.ResolveServiceEndpoint(plainRead), "A non-DTX read must resolve to the read region.");
            }

            // A distributed-transaction read with UsePreferredLocations=false (as set by ClientRetryPolicy)
            // must route to the WRITE region — never the read region.
            using (DocumentServiceRequest dtxRead = DocumentServiceRequest.Create(OperationType.Read, ResourceType.DistributedTransactionBatch, AuthorizationTokenType.PrimaryMasterKey))
            {
                dtxRead.RequestContext.RouteToLocation(0, usePreferredLocations: false);
                Uri resolved = cache.ResolveServiceEndpoint(dtxRead);
                Assert.AreEqual(LocationCacheTests.Location1Endpoint, resolved, "A DTX read with UsePreferredLocations=false must resolve to the write region.");
                Assert.AreNotEqual(LocationCacheTests.Location2Endpoint, resolved, "A DTX read with UsePreferredLocations=false must NOT resolve to the read region.");
            }

            // A distributed-transaction commit must also route to the write region (it's a write operation,
            // single-master, so it naturally enters the write branch).
            using (DocumentServiceRequest dtxCommit = DocumentServiceRequest.Create(OperationType.CommitDistributedTransaction, ResourceType.DistributedTransactionBatch, AuthorizationTokenType.PrimaryMasterKey))
            {
                Assert.AreEqual(LocationCacheTests.Location1Endpoint, cache.ResolveServiceEndpoint(dtxCommit), "A DTX commit must resolve to the write region.");
            }
        }

        /// <summary>
        /// Topology-agnostic guard: in a multi-master account (multiple write regions) a
        /// distributed-transaction read with UsePreferredLocations=false (set by ClientRetryPolicy)
        /// must resolve to the write region, exactly like a DTX commit.
        /// </summary>
        [TestMethod]
        public void ResolveServiceEndpoint_MultiMaster_DistributedTransactionRead_RoutesAsWrite()
        {
            Collection<AccountRegion> regions = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "Region1", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
                new AccountRegion { Name = "Region2", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = regions,
                WriteLocationsInternal = regions,
                EnableMultipleWriteLocations = true,
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string>() { "Region2", "Region1" }),
                defaultEndpoint: LocationCacheTests.DefaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: true);

            cache.OnDatabaseAccountRead(accountProps);

            using (DocumentServiceRequest dtxRead = DocumentServiceRequest.Create(OperationType.Read, ResourceType.DistributedTransactionBatch, AuthorizationTokenType.PrimaryMasterKey))
            {
                // Simulate ClientRetryPolicy setting UsePreferredLocations=false
                dtxRead.RequestContext.RouteToLocation(0, usePreferredLocations: false);
                Uri dtxReadEndpoint = cache.ResolveServiceEndpoint(dtxRead);

                Assert.IsTrue(cache.WriteEndpoints.Contains(dtxReadEndpoint), "A DTX read must resolve to a write-capable endpoint regardless of topology.");
                Assert.IsFalse(
                    LocationCacheTests.IsReadOnlyEndpoint(cache, dtxReadEndpoint),
                    "A DTX read must never resolve to a read-only region, even in multi-master.");
            }
        }

        // True only when the endpoint is a read endpoint that is NOT also a write endpoint (read-only region).
        private static bool IsReadOnlyEndpoint(LocationCache cache, Uri endpoint)
        {
            return cache.ReadEndpoints.Contains(endpoint) && !cache.WriteEndpoints.Contains(endpoint);
        }

        /// <summary>
        /// Validates that <see cref="LocationCache.GetApplicableEndpoints(DocumentServiceRequest, bool)"/>
        /// returns write endpoints when the caller passes <c>isReadRequest: false</c> for a DTX request.
        /// The caller (ClientRetryPolicy) is responsible for classifying DTX as non-read.
        /// </summary>
        [TestMethod]
        public void GetApplicableEndpoints_DistributedTransactionRead_ReturnsWriteEndpoints_WhenCallerPassesIsReadFalse()
        {
            Collection<AccountRegion> reads = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "ReadRegion", Endpoint = LocationCacheTests.Location2Endpoint.ToString() },
                new AccountRegion { Name = "WriteRegion", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };
            Collection<AccountRegion> writes = new Collection<AccountRegion>()
            {
                new AccountRegion { Name = "WriteRegion", Endpoint = LocationCacheTests.Location1Endpoint.ToString() },
            };

            AccountProperties accountProps = new AccountProperties
            {
                ReadLocationsInternal = reads,
                WriteLocationsInternal = writes,
                EnableMultipleWriteLocations = false,
            };

            LocationCache cache = new LocationCache(
                preferredLocations: new ReadOnlyCollection<string>(new List<string>() { "ReadRegion", "WriteRegion" }),
                defaultEndpoint: LocationCacheTests.DefaultEndpoint,
                enableEndpointDiscovery: true,
                connectionLimit: 50,
                useMultipleWriteLocations: false);

            cache.OnDatabaseAccountRead(accountProps);

            // A DTX read passed with isReadRequest: false (as ClientRetryPolicy does) must return write endpoints.
            using (DocumentServiceRequest dtxRead = DocumentServiceRequest.Create(OperationType.Read, ResourceType.DistributedTransactionBatch, AuthorizationTokenType.PrimaryMasterKey))
            {
                ReadOnlyCollection<Uri> endpoints = cache.GetApplicableEndpoints(dtxRead, isReadRequest: false);

                Assert.AreEqual(cache.WriteEndpoints[0], endpoints[0], "A DTX read with isReadRequest: false must return write endpoints.");
                Assert.IsFalse(
                    LocationCacheTests.IsReadOnlyEndpoint(cache, endpoints[0]),
                    "A DTX read must never resolve to a read-only region when caller passes isReadRequest: false.");
            }
        }

        private Uri ResolveEndpointForReadRequest(bool masterResourceType)
        {
            using (DocumentServiceRequest request = DocumentServiceRequest.Create(OperationType.Read, masterResourceType ? ResourceType.Database : ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey))
            {
                return this.cache.ResolveServiceEndpoint(request);
            }
        }

        private Uri ResolveEndpointForWriteRequest(ResourceType resourceType, bool useAlternateWriteEndpoint)
        {
            using (DocumentServiceRequest request = DocumentServiceRequest.Create(OperationType.Create, resourceType, AuthorizationTokenType.PrimaryMasterKey))
            {
                request.RequestContext.RouteToLocation(useAlternateWriteEndpoint ? 1 : 0, resourceType.IsCollectionChild());
                return this.cache.ResolveServiceEndpoint(request);
            }
        }

        private DocumentServiceRequest CreateRequest(bool isReadRequest, bool isMasterResourceType)
        {
            if (isReadRequest)
            {
                return DocumentServiceRequest.Create(OperationType.Read, isMasterResourceType ? ResourceType.Database : ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            }
            else
            {
                return DocumentServiceRequest.Create(OperationType.Create, isMasterResourceType ? ResourceType.Database : ResourceType.Document, AuthorizationTokenType.PrimaryMasterKey);
            }
        }
    }
}