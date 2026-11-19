//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests.Utils;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class GatewayMigrationFixtureProvisioningTests
    {
        private const string ContainerId = "fixture-container";

        public TestContext TestContext { get; set; }

        [TestMethod]
        public async Task CapacityFailureAfterCreateRecoversSameEmulatorContainer()
        {
            using CosmosClient client = TestCommon.CreateCosmosClient(
                builder => builder.WithConnectionModeGateway().WithLimitToEndpoint(true));
            Assert.IsTrue(client.Endpoint.IsLoopback, "This test must only write to a loopback emulator.");
            string databaseId = "gateway-fixture-recovery-" + Guid.NewGuid().ToString("N");
            Database database = await client.CreateDatabaseAsync(databaseId);
            try
            {
                ContainerResponse created = null;
                ContainerResponse recovered = null;
                Mock<Database> provisioner = new (MockBehavior.Strict);
                provisioner.Setup(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default))
                    .Returns(async () =>
                    {
                        created = await database.CreateContainerAsync(ContainerId, "/id", 400);
                        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                        throw CreateFailure(HttpStatusCode.ServiceUnavailable, 1007);
                    });
                provisioner.Setup(db => db.CreateContainerIfNotExistsAsync(
                        ContainerId, "/id", 400, null, It.IsAny<CancellationToken>()))
                    .Returns(async (string id, string path, int? throughput, RequestOptions options, CancellationToken token) =>
                    {
                        recovered = await database.CreateContainerIfNotExistsAsync(id, path, throughput, options, token);
                        return recovered;
                    });

                Container result = await MdeCustomEncryptionTests.CreateGatewayMigrationContainerAsync(
                    provisioner.Object, ContainerId, "/id", (_, _) => Task.CompletedTask);

                provisioner.Verify(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default), Times.Once);
                provisioner.Verify(db => db.CreateContainerIfNotExistsAsync(
                    ContainerId, "/id", 400, null, It.IsAny<CancellationToken>()), Times.Once);
                Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode, "The SDK must read the existing container.");
                Assert.AreSame(recovered.Container, result);
                Assert.AreEqual(ContainerId, result.Id);
                Assert.IsFalse(string.IsNullOrEmpty(created.Resource.SelfLink));
                Assert.AreEqual(created.Resource.SelfLink, recovered.Resource.SelfLink);

                using FeedIterator<ContainerProperties> containers = database.GetContainerQueryIterator<ContainerProperties>();
                int count = 0;
                while (containers.HasMoreResults)
                {
                    foreach (ContainerProperties properties in await containers.ReadNextAsync())
                    {
                        Assert.AreEqual(created.Resource.SelfLink, properties.SelfLink);
                        count++;
                    }
                }

                Assert.AreEqual(1, count);
                this.TestContext.WriteLine("Initial create: {0}; recovery: {1}; same resource: true; container count: {2}.",
                    created.StatusCode, recovered.StatusCode, count);
            }
            finally
            {
                using ResponseMessage deleted = await database.DeleteStreamAsync();
                Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
                this.TestContext.WriteLine("Scratch database deletion: {0}.", deleted.StatusCode);
            }
        }

        [DataTestMethod]
        [DataRow("/id")]
        [DataRow("/PK")]
        public async Task CapacityFailureRecoversOnceWithSameContainer(string partitionKeyPath)
        {
            Mock<Database> database = new (MockBehavior.Strict);
            Mock<Container> container = new (MockBehavior.Strict);
            Mock<ContainerResponse> response = new (MockBehavior.Strict);
            response.SetupGet(result => result.Container).Returns(container.Object);
            database.Setup(db => db.CreateContainerAsync(ContainerId, partitionKeyPath, 400, null, default))
                .ThrowsAsync(CreateFailure(HttpStatusCode.ServiceUnavailable, 1007));
            CancellationToken delayToken = default;
            int delays = 0;
            database.Setup(db => db.CreateContainerIfNotExistsAsync(
                    ContainerId, partitionKeyPath, 400, null, It.IsAny<CancellationToken>()))
                .Callback<string, string, int?, RequestOptions, CancellationToken>((id, path, throughput, options, token) =>
                {
                    Assert.AreEqual(1, delays);
                    Assert.AreEqual(delayToken, token);
                })
                .ReturnsAsync(response.Object);

            Container result = await MdeCustomEncryptionTests.CreateGatewayMigrationContainerAsync(
                database.Object,
                ContainerId,
                partitionKeyPath,
                (delay, token) =>
                {
                    Assert.IsTrue(delay > TimeSpan.Zero);
                    Assert.IsTrue(token.CanBeCanceled);
                    delayToken = token;
                    delays++;
                    return Task.CompletedTask;
                });

            Assert.AreSame(container.Object, result);
            database.Verify(db => db.CreateContainerAsync(ContainerId, partitionKeyPath, 400, null, default), Times.Once);
            database.Verify(db => db.CreateContainerIfNotExistsAsync(
                ContainerId, partitionKeyPath, 400, null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [DataTestMethod]
        [DataRow((int)HttpStatusCode.ServiceUnavailable, 0)]
        [DataRow((int)HttpStatusCode.BadRequest, 1007)]
        public async Task NonmatchingFailureDoesNotRetry(int statusCode, int substatusCode)
        {
            Mock<Database> database = new (MockBehavior.Strict);
            CosmosException failure = CreateFailure((HttpStatusCode)statusCode, substatusCode);
            database.Setup(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default)).ThrowsAsync(failure);

            CosmosException thrown = await Assert.ThrowsExceptionAsync<CosmosException>(() =>
                MdeCustomEncryptionTests.CreateGatewayMigrationContainerAsync(
                    database.Object, ContainerId, "/id", (_, _) => throw new AssertFailedException("Unexpected retry delay.")));

            Assert.AreSame(failure, thrown);
            database.Verify(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default), Times.Once);
        }

        [TestMethod]
        public async Task SecondCapacityFailurePropagatesWithoutAnotherAttempt()
        {
            Mock<Database> database = new (MockBehavior.Strict);
            CosmosException failure = CreateFailure(HttpStatusCode.ServiceUnavailable, 1007);
            database.Setup(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default))
                .ThrowsAsync(CreateFailure(HttpStatusCode.ServiceUnavailable, 1007));
            database.Setup(db => db.CreateContainerIfNotExistsAsync(
                ContainerId, "/id", 400, null, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

            CosmosException thrown = await Assert.ThrowsExceptionAsync<CosmosException>(() =>
                MdeCustomEncryptionTests.CreateGatewayMigrationContainerAsync(
                    database.Object, ContainerId, "/id", (_, _) => Task.CompletedTask));

            Assert.AreSame(failure, thrown);
            database.Verify(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default), Times.Once);
            database.Verify(db => db.CreateContainerIfNotExistsAsync(
                ContainerId, "/id", 400, null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task CanceledRecoveryDelayDoesNotCreateAgain()
        {
            Mock<Database> database = new (MockBehavior.Strict);
            database.Setup(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default))
                .ThrowsAsync(CreateFailure(HttpStatusCode.ServiceUnavailable, 1007));

            await Assert.ThrowsExceptionAsync<TaskCanceledException>(() =>
                MdeCustomEncryptionTests.CreateGatewayMigrationContainerAsync(
                    database.Object, ContainerId, "/id", (_, _) => Task.FromCanceled(new CancellationToken(true))));

            database.Verify(db => db.CreateContainerAsync(ContainerId, "/id", 400, null, default), Times.Once);
        }

        private static CosmosException CreateFailure(HttpStatusCode status, int substatus)
        {
            return new CosmosException("Test fixture provisioning failure.", status, substatus, "test-activity", 0);
        }
    }
}
