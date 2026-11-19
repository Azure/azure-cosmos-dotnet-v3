//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Net;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    [TestClass]
    public class GatewayMigrationFixtureProvisioningTests
    {
        private const string ContainerId = "fixture-container";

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
