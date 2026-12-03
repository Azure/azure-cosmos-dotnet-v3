//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Net;
    using System.Net.Http;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Fluent;
    using Microsoft.Azure.Documents;
    using Microsoft.Azure.Documents.Client;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    [DoNotParallelize]
    public class OptionsGapTests
    {
        [TestMethod]
        public void DefaultConnectionPolicyPinsDocumentedAbsoluteValues()
        {
            AssertDefaults(new CosmosClientOptions());
            using CosmosClient client = Builder().Build(new MockDocumentClient());
            AssertDefaults(client.ClientOptions);

            static void AssertDefaults(CosmosClientOptions options)
            {
                ConnectionPolicy policy = options.GetConnectionPolicy(0);
                Assert.AreEqual(ConnectionMode.Direct, options.ConnectionMode);
                Assert.AreEqual(Protocol.Tcp, policy.ConnectionProtocol);
                Assert.AreEqual(TimeSpan.FromSeconds(6), policy.RequestTimeout);
                Assert.AreEqual(50, policy.MaxConnectionLimit);
                Assert.AreEqual(9, policy.RetryOptions.MaxRetryAttemptsOnThrottledRequests);
                Assert.AreEqual(30, policy.RetryOptions.MaxRetryWaitTimeInSeconds);
            }
        }

        [DataTestMethod]
        [DataRow(1900, 1)]
        [DataRow(500, 0)]
        public void MaxRetryWaitTimeOnRateLimitedRequestsTruncatesSubSecond(int milliseconds, int seconds)
        {
            CosmosClientOptions options = new CosmosClientOptions
            {
                MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromMilliseconds(milliseconds),
            };
            Assert.AreEqual(seconds, options.GetConnectionPolicy(0).RetryOptions.MaxRetryWaitTimeInSeconds);
        }

        [TestMethod]
        public void DirectTcpSettingsRejectedAfterSwitchToGatewayAndForPortReuseMode()
        {
            CosmosClientOptions gateway = new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway };
            Assert.ThrowsException<ArgumentException>(() => gateway.PortReuseMode = Cosmos.PortReuseMode.PrivatePortPool);

            CosmosClientOptions switched = new CosmosClientOptions
            {
                IdleTcpConnectionTimeout = TimeSpan.FromMinutes(10),
            };
            // The mode setter validates the old mode; policy construction must still reject the combination.
            switched.ConnectionMode = ConnectionMode.Gateway;
            Assert.AreEqual(ConnectionMode.Gateway, switched.ConnectionMode);
            ArgumentException exception = Assert.ThrowsException<ArgumentException>(() => switched.GetConnectionPolicy(0));
            StringAssert.Contains(exception.Message, nameof(CosmosClientOptions.IdleTcpConnectionTimeout));
        }

        [DataTestMethod]
        [DataRow(0, "Cannot specify ApplicationRegion and enable LimitToEndpoint. Only one can be set.")]
        [DataRow(1, "Cannot specify ApplicationPreferredRegions and enable LimitToEndpoint. Only one can be set.")]
        [DataRow(2, "Cannot specify ApplicationPreferredRegions and ApplicationRegion. Only one can be set.")]
        public void RegionEndpointConflictsFailAtPolicyBuildWithSpecificMessage(int pair, string message)
        {
            CosmosClientOptions options = new CosmosClientOptions();
            if (pair == 0)
            {
                options.ApplicationRegion = Regions.EastUS;
                options.LimitToEndpoint = true;
            }
            else
            {
                options.ApplicationPreferredRegions = new[] { Regions.EastUS };
                if (pair == 1)
                {
                    options.LimitToEndpoint = true;
                }
                else
                {
                    options.ApplicationRegion = Regions.EastUS;
                }
            }

            ArgumentException exception = Assert.ThrowsException<ArgumentException>(() => options.GetConnectionPolicy(0));
            Assert.AreEqual(message, exception.Message);
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public void GatewayModeMaxConnectionLimitRejectsNonPositiveWithoutChangingValue(int value)
        {
            CosmosClientOptions options = new CosmosClientOptions();
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => options.GatewayModeMaxConnectionLimit = value);
            Assert.AreEqual(50, options.GatewayModeMaxConnectionLimit);
            options.GatewayModeMaxConnectionLimit = 20;
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => options.GatewayModeMaxConnectionLimit = value);
            Assert.AreEqual(20, options.GatewayModeMaxConnectionLimit);
        }

        [TestMethod]
        public void BuilderRejectsProxyWithHttpClientFactory()
        {
            CosmosClientBuilder builder = Builder().WithConnectionModeGateway(webProxy: new WebProxy("http://localhost:1234"));
            Assert.ThrowsException<ArgumentException>(() => builder.WithHttpClientFactory(() => new HttpClient()));
        }

        [TestMethod]
        public void BuilderSettingsReachDocumentClientConnectionPolicy()
        {
            using CosmosClient direct = Builder()
                .WithConnectionModeDirect(
                    idleTcpConnectionTimeout: TimeSpan.FromMinutes(11),
                    openTcpConnectionTimeout: TimeSpan.FromSeconds(7),
                    maxRequestsPerTcpConnection: 17,
                    maxTcpConnectionsPerEndpoint: 23,
                    portReuseMode: Cosmos.PortReuseMode.PrivatePortPool,
                    enableTcpConnectionEndpointRediscovery: false)
                .WithRequestTimeout(TimeSpan.FromSeconds(19))
                .WithThrottlingRetryOptions(TimeSpan.FromSeconds(13), 4)
                .WithApplicationPreferredRegions(new[] { Regions.WestUS, Regions.EastUS })
                .Build();
            ConnectionPolicy policy = direct.DocumentClient.ConnectionPolicy;
            Assert.AreEqual(ConnectionMode.Direct, policy.ConnectionMode);
            Assert.AreEqual(Protocol.Tcp, policy.ConnectionProtocol);
            Assert.AreEqual(TimeSpan.FromSeconds(19), policy.RequestTimeout);
            Assert.AreEqual(4, policy.RetryOptions.MaxRetryAttemptsOnThrottledRequests);
            Assert.AreEqual(13, policy.RetryOptions.MaxRetryWaitTimeInSeconds);
            CollectionAssert.AreEqual(new[] { Regions.WestUS, Regions.EastUS }, policy.PreferredLocations);
            Assert.IsTrue(policy.EnableEndpointDiscovery);
            Assert.AreEqual(TimeSpan.FromMinutes(11), policy.IdleTcpConnectionTimeout);
            Assert.AreEqual(TimeSpan.FromSeconds(7), policy.OpenTcpConnectionTimeout);
            Assert.AreEqual(17, policy.MaxRequestsPerTcpConnection);
            Assert.AreEqual(23, policy.MaxTcpConnectionsPerEndpoint);
            Assert.AreEqual(Cosmos.PortReuseMode.PrivatePortPool, policy.PortReuseMode);
            Assert.IsFalse(policy.EnableTcpConnectionEndpointRediscovery);

            using CosmosClient gateway = Builder()
                .WithConnectionModeGateway(maxConnectionLimit: 37)
                .WithLimitToEndpoint(true)
                .Build();
            Assert.AreEqual(ConnectionMode.Gateway, gateway.DocumentClient.ConnectionPolicy.ConnectionMode);
            Assert.AreEqual(Protocol.Https, gateway.DocumentClient.ConnectionPolicy.ConnectionProtocol);
            Assert.AreEqual(37, gateway.DocumentClient.ConnectionPolicy.MaxConnectionLimit);
            Assert.IsFalse(gateway.DocumentClient.ConnectionPolicy.EnableEndpointDiscovery);
        }

        [TestMethod]
        public async Task ClientPriorityAndThroughputBucketFlowThroughClientPipeline()
        {
            int calls = 0;
            TestHandler recorder = new TestHandler((request, cancellationToken) =>
            {
                calls++;
                Assert.AreEqual(Documents.OperationType.Read, request.OperationType);
                Assert.AreEqual(Documents.ResourceType.Document, request.ResourceType);
                Assert.AreEqual("Low", request.Headers[HttpConstants.HttpHeaders.PriorityLevel]);
                Assert.AreEqual("3", request.Headers[HttpConstants.HttpHeaders.ThroughputBucket]);
                return TestHandler.ReturnSuccess();
            });
            using CosmosClient client = MockCosmosUtil.CreateMockCosmosClient(builder => builder
                .WithPriorityLevel(Cosmos.PriorityLevel.Low)
                .WithThroughputBucket(3)
                .AddCustomHandlers(recorder));
            await client.GetContainer("database", "container").ReadItemAsync<object>("item", new Cosmos.PartitionKey("pk"));
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public void ReplicaValidationOptionOverridesEnvironmentAndCircuitBreakerEnvironmentSetsDefault()
        {
            string replicaVariable = ConfigurationManager.ReplicaConnectivityValidationEnabled;
            string circuitVariable = ConfigurationManager.PartitionLevelCircuitBreakerEnabled;
            string previousReplica = Environment.GetEnvironmentVariable(replicaVariable);
            string previousCircuit = Environment.GetEnvironmentVariable(circuitVariable);
            try
            {
                Environment.SetEnvironmentVariable(replicaVariable, "false");
                Assert.IsTrue(ConfigurationManager.IsReplicaAddressValidationEnabled(
                    new CosmosClientOptions { EnableAdvancedReplicaSelectionForTcp = true }.GetConnectionPolicy(0)));
                Environment.SetEnvironmentVariable(replicaVariable, "true");
                Assert.IsFalse(ConfigurationManager.IsReplicaAddressValidationEnabled(
                    new CosmosClientOptions { EnableAdvancedReplicaSelectionForTcp = false }.GetConnectionPolicy(0)));
                Environment.SetEnvironmentVariable(replicaVariable, null);
                Assert.IsTrue(ConfigurationManager.IsReplicaAddressValidationEnabled(new CosmosClientOptions().GetConnectionPolicy(0)));
                Environment.SetEnvironmentVariable(circuitVariable, "true");
                Assert.IsTrue(new CosmosClientOptions().EnablePartitionLevelCircuitBreaker);
                Environment.SetEnvironmentVariable(circuitVariable, null);
                Assert.IsFalse(new CosmosClientOptions().EnablePartitionLevelCircuitBreaker);
            }
            finally
            {
                Environment.SetEnvironmentVariable(replicaVariable, previousReplica);
                Environment.SetEnvironmentVariable(circuitVariable, previousCircuit);
            }
        }

        [DataTestMethod]
        [DataRow(null, true)]
        [DataRow("0", false)]
        [DataRow("-1", false)]
        [DataRow("101", false)]
        [DataRow("1", true)]
        [DataRow("51", true)]
        [DataRow("100", true)]
        public void DirectModeBatchOperationCountValidatesServiceQuota(string value, bool valid)
        {
            string variable = ConfigurationManager.MaxOperationsInDirectModeBatchRequest;
            string previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, value);
                ConfigurationManager.ResetMaxOperationsInDirectModeBatchRequestCacheForTesting();
                if (valid)
                {
                    int expected = value == null
                        ? Documents.Constants.MaxOperationsInDirectModeBatchRequest
                        : int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    Assert.AreEqual(expected, ConfigurationManager.GetMaxOperationsInDirectModeBatchRequest());
                }
                else
                {
                    ArgumentException exception = Assert.ThrowsException<ArgumentException>(
                        () => ConfigurationManager.GetMaxOperationsInDirectModeBatchRequest());
                    StringAssert.Contains(exception.Message, $"between 1 and {Documents.Constants.MaxOperationsInDirectModeBatchRequest}");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
                ConfigurationManager.ResetMaxOperationsInDirectModeBatchRequestCacheForTesting();
            }
        }

        private static CosmosClientBuilder Builder() => new CosmosClientBuilder(
            CosmosClientOptionsUnitTests.AccountEndpoint,
            MockCosmosUtil.RandomInvalidCorrectlyFormatedAuthKey);
    }
}