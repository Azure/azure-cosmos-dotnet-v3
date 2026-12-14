//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Runtime.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using global::Azure.Core.Cryptography;
    using Microsoft.Azure.Cosmos.Encryption.Tests.TestHelpers;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json.Linq;

    [TestClass]
    public class EncryptionContainerPatchTests
    {
        private static T CreateUninitialized<T>() where T : class
        {
            return (T)FormatterServices.GetUninitializedObject(typeof(T));
        }

        private static CosmosClient CreateEncryptionClient()
        {
            Mock<CosmosSerializer> serializer = new Mock<CosmosSerializer>();
            serializer.Setup(value => value.ToStream(It.IsAny<string>()))
                .Returns((string value) => TestCommon.ToStream(value));
            return new CosmosClient(
                "https://localhost:8081",
                Convert.ToBase64String(new byte[64]),
                new CosmosClientOptions { Serializer = serializer.Object })
                .WithEncryption(Mock.Of<IKeyEncryptionKeyResolver>(), "test");
        }

        private static EncryptionSettings CreateEncryptionSettingsWithEncryptedProperty(string propertyName, EncryptionContainer container)
        {
            if (container == null) throw new ArgumentNullException(nameof(container));

            EncryptionSettings settings = new EncryptionSettings("rid", new List<string> { "/id" });
            EncryptionSettingForProperty forProperty = new EncryptionSettingForProperty(
                clientEncryptionKeyId: "cek1",
                encryptionType: Microsoft.Data.Encryption.Cryptography.EncryptionType.Randomized,
                encryptionContainer: container,
                databaseRid: "dbRid");

            settings.SetEncryptionSettingForProperty(propertyName, forProperty);
            return settings;
        }

        [DataTestMethod]
        [DataRow(false, true)]
        [DataRow(true, true)]
        [DataRow(true, false)]
        public async Task EncryptPatchOperationsAsync_Increment_On_Encrypted_Path_Throws(bool includePlain, bool encryptedFirst)
        {
            EncryptionContainer container = CreateUninitialized<EncryptionContainer>();
            EncryptionSettings settings = CreateEncryptionSettingsWithEncryptedProperty("Sensitive", container);
            PatchOperation encryptedOperation = PatchOperation.Increment("/Sensitive", 1);
            PatchOperation plainOperation = PatchOperation.Increment("/Plain", 2);
            List<PatchOperation> ops = new List<PatchOperation> { encryptedOperation };
            if (includePlain)
            {
                ops.Insert(encryptedFirst ? 1 : 0, plainOperation);
            }
            EncryptionDiagnosticsContext diag = new EncryptionDiagnosticsContext();

            InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                async () => await container.EncryptPatchOperationsAsync(ops, settings, diag, CancellationToken.None));

            StringAssert.Contains(ex.Message, "Increment patch operation is not allowed for encrypted path");
            StringAssert.Contains(ex.Message, "/Sensitive");
            Assert.AreEqual(includePlain ? 2 : 1, ops.Count);
            Assert.AreSame(encryptedOperation, ops[includePlain && !encryptedFirst ? 1 : 0]);
            if (includePlain)
            {
                Assert.AreSame(plainOperation, ops[encryptedFirst ? 1 : 0]);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task EncryptPatchOperationsAsync_Increment_On_NonEncrypted_Path_Passes_Through(bool includeSecondOperation)
        {
            // Arrange: No encrypted settings for this path
            EncryptionContainer container = CreateUninitialized<EncryptionContainer>();
            EncryptionSettings settings = CreateEncryptionSettingsWithEncryptedProperty("Sensitive", container); // different property than used below

            PatchOperation firstOperation = PatchOperation.Increment("/Plain", 2);
            PatchOperation secondOperation = PatchOperation.Increment("/OtherPlain", 3);
            List<PatchOperation> ops = new List<PatchOperation> { firstOperation };
            if (includeSecondOperation)
            {
                ops.Add(secondOperation);
            }
            EncryptionDiagnosticsContext diag = new EncryptionDiagnosticsContext();

            // Act
            List<PatchOperation> result = await container.EncryptPatchOperationsAsync(ops, settings, diag, CancellationToken.None);

            // Assert: operation should be passed through unchanged
            Assert.AreEqual(includeSecondOperation ? 2 : 1, result.Count);
            Assert.AreSame(firstOperation, result[0]);
            Assert.AreEqual(PatchOperationType.Increment, result[0].OperationType);
            if (includeSecondOperation)
            {
                Assert.AreSame(secondOperation, result[1]);
                Assert.AreEqual(PatchOperationType.Increment, result[1].OperationType);
            }
        }

        [DataTestMethod]
        [DataRow("/Sensitive", "Sensitive")]
        [DataRow("/Sensitive~0Field", "Sensitive~Field")]
        [DataRow("/Sensitive~01Field", "Sensitive~1Field")]
        [DataRow("/Sensitive~00Field", "Sensitive~0Field")]
        [DataRow("/Sensitive~0Field/child~1name", "Sensitive~Field")]
        [DataRow("/Sensitive~0Field/0", "Sensitive~Field")]
        [DataRow("/id", "id")]
        public async Task EncryptPatchOperationsAsync_UsesDecodedPropertyName(string path, string propertyName)
        {
            using CosmosClient client = CreateEncryptionClient();
            EncryptionContainer container = (EncryptionContainer)client.GetContainer("database", "container");
            EncryptionSettings settings = TestCryptoHelpers.CreateSettingsWithInjected(
                propertyName,
                Microsoft.Data.Encryption.Cryptography.EncryptionType.Deterministic);

            const string value = "updated protected value";
            List<PatchOperation> operations = new List<PatchOperation>
            {
                PatchOperation.Add(path, value),
                PatchOperation.Replace(path, value),
                PatchOperation.Set(path, value),
                PatchOperation.Set("/Plain~0Field", "public value"),
                PatchOperation.Remove(path),
            };

            using Stream documentStream = EncryptionProcessor.BaseSerializer.ToStream(
                new JObject { [propertyName] = value });
            using Stream encryptedDocumentStream = await EncryptionProcessor.EncryptAsync(
                documentStream,
                settings,
                operationDiagnostics: null,
                cancellationToken: CancellationToken.None);
            JObject encryptedDocument = EncryptionProcessor.BaseSerializer.FromStream<JObject>(encryptedDocumentStream);

            List<PatchOperation> result = await container.EncryptPatchOperationsAsync(
                operations,
                settings,
                new EncryptionDiagnosticsContext(),
                CancellationToken.None);

            Assert.AreEqual(operations.Count, result.Count);
            for (int i = 0; i < 3; i++)
            {
                Assert.AreEqual(path, result[i].Path);
                Assert.AreEqual(operations[i].OperationType, result[i].OperationType);
                Assert.AreNotSame(operations[i], result[i]);
                Assert.AreEqual(value, ((PatchOperation<string>)operations[i]).Value);
                Assert.IsTrue(result[i].TrySerializeValueParameter(container.CosmosSerializer, out Stream encryptedValueStream));
                using (encryptedValueStream)
                {
                    JToken encryptedValue = EncryptionProcessor.BaseSerializer.FromStream<JToken>(encryptedValueStream);
                    Assert.AreNotEqual(value, encryptedValue.Value<string>());
                    Assert.IsTrue(JToken.DeepEquals(encryptedDocument[propertyName], encryptedValue),
                        "PATCH must use the same encryption policy and encoding as a whole-document write.");
                }
            }

            Assert.AreSame(operations[3], result[3]);
            Assert.AreSame(operations[4], result[4]);
        }

        [DataTestMethod]
        [DataRow("/Sensitive~0Field", "Sensitive~Field")]
        [DataRow("/Sensitive~01Field", "Sensitive~1Field")]
        [DataRow("/Sensitive~0Field/child~1name", "Sensitive~Field")]
        public async Task EncryptPatchOperationsAsync_Increment_On_EscapedEncrypted_Path_Throws(string path, string propertyName)
        {
            EncryptionContainer container = CreateUninitialized<EncryptionContainer>();
            EncryptionSettings settings = CreateEncryptionSettingsWithEncryptedProperty(propertyName, container);
            List<PatchOperation> operations = new List<PatchOperation> { PatchOperation.Increment(path, 1) };

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => container.EncryptPatchOperationsAsync(
                    operations,
                    settings,
                    new EncryptionDiagnosticsContext(),
                    CancellationToken.None));

            StringAssert.Contains(exception.Message, "Increment patch operation is not allowed for encrypted path");
            StringAssert.Contains(exception.Message, path);
        }

        [DataTestMethod]
        [DataRow("/Sensitive~1Field", "Sensitive~1Field")]
        [DataRow("/Sensitive%7EField", "Sensitive~Field")]
        [DataRow("/Plain~0Field", "Sensitive~Field")]
        public async Task EncryptPatchOperationsAsync_NonMatchingDecodedProperty_Passes_Through(string path, string protectedProperty)
        {
            using CosmosClient client = CreateEncryptionClient();
            EncryptionContainer container = (EncryptionContainer)client.GetContainer("database", "container");
            EncryptionSettings settings = TestCryptoHelpers.CreateSettingsWithInjected(
                protectedProperty,
                Microsoft.Data.Encryption.Cryptography.EncryptionType.Deterministic);
            PatchOperation operation = PatchOperation.Set(path, "public value");

            List<PatchOperation> result = await container.EncryptPatchOperationsAsync(
                new List<PatchOperation> { operation },
                settings,
                new EncryptionDiagnosticsContext(),
                CancellationToken.None);

            Assert.AreSame(operation, result[0]);
        }
    }
}