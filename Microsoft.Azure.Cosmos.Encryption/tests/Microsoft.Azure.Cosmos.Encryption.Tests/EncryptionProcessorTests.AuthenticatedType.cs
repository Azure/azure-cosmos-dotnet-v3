//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Runtime.Serialization;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Tests.TestHelpers;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;
    using Mde = Microsoft.Data.Encryption.Cryptography;

    public partial class EncryptionProcessorTests
    {
        private const byte DoubleMarker = 3;
        private const byte LongMarker = 4;
        private const byte StringMarker = 5;

        [TestMethod]
        public void Algorithm_TypeMarker_RoundTripsAndUsesAuthenticatedVersion()
        {
            foreach (Mde.EncryptionType type in new[] { Mde.EncryptionType.Deterministic, Mde.EncryptionType.Randomized })
            {
                Mde.AeadAes256CbcHmac256EncryptionAlgorithm algorithm = TestCryptoHelpers.CreateAlgorithm(type);
                byte[] plainText = Encoding.UTF8.GetBytes("sensitive");

                byte[] legacy = algorithm.Encrypt(plainText);
                byte[] authenticated = algorithm.Encrypt(plainText, StringMarker);

                Assert.AreEqual(0x1, legacy[0]);
                Assert.AreEqual(0x2, authenticated[0]);
                CollectionAssert.AreEqual(plainText, algorithm.Decrypt(legacy));
                CollectionAssert.AreEqual(plainText, algorithm.Decrypt(authenticated, StringMarker));

                AssertCryptoFailure(() => algorithm.Decrypt(authenticated, LongMarker));
                AssertCryptoFailure(() => algorithm.Decrypt(authenticated));
                AssertCryptoFailure(() => algorithm.Decrypt(legacy, StringMarker));
            }
        }

        [TestMethod]
        public void Algorithm_TypeMarker_TagMatchesCrossSdkLayout()
        {
            Mde.ProtectedDataEncryptionKey key = new ("pdek-layout", new TestCryptoHelpers.DummyKeyEncryptionKey());
            Mde.AeadAes256CbcHmac256EncryptionAlgorithm algorithm = new (key, Mde.EncryptionType.Randomized);

            byte[] cipherText = algorithm.Encrypt(Encoding.UTF8.GetBytes("value"), DoubleMarker);

            // HMAC input: 0x2 || marker || iv || ciphertext || versionSize(0x1)
            byte[] macInput = new byte[] { 0x2, DoubleMarker }.Concat(cipherText.Skip(33)).Concat(new byte[] { 0x1 }).ToArray();
            using HMACSHA256 hmac = new (key.MacKeyBytes);
            CollectionAssert.AreEqual(hmac.ComputeHash(macInput), cipherText.Skip(1).Take(32).ToArray());
        }

        [TestMethod]
        public void Algorithm_RejectsMisalignedCipherText()
        {
            Mde.AeadAes256CbcHmac256EncryptionAlgorithm algorithm = CreateDeterministicAlgorithm();
            byte[] cipherText = algorithm.Encrypt(Encoding.UTF8.GetBytes("value"));

            AssertCryptoFailure(() => algorithm.Decrypt(cipherText.Take(cipherText.Length - 1).ToArray()));
            AssertCryptoFailure(() => algorithm.Decrypt(cipherText.Concat(new byte[] { 0 }).ToArray()));
        }

        [TestMethod]
        public async Task AuthenticatedType_RoundTrip()
        {
            EncryptionSettings settings = CreateScalarSettings(authenticateType: true);
            JObject original = JObject.Parse(ScalarDocument);

            JObject encrypted = await EncryptScalarDocumentAsync(settings);
            foreach (string property in ScalarProperties)
            {
                Assert.AreEqual(0x2, Convert.FromBase64String(encrypted.Value<string>(property))[1]);
            }

            JObject decrypted = await DecryptToJObjectAsync(encrypted, settings);
            Assert.IsTrue(JToken.DeepEquals(original, decrypted), decrypted.ToString());
        }

        [TestMethod]
        public async Task AuthenticatedType_ChangedTypeMarker_IsRejected()
        {
            EncryptionSettings settings = CreateScalarSettings(authenticateType: true);

            foreach ((string property, byte marker) in new[] { ("Str", LongMarker), ("Long", StringMarker), ("Double", LongMarker), ("Bool", StringMarker) })
            {
                JObject encrypted = await EncryptScalarDocumentAsync(settings);
                SetTypeMarker(encrypted, property, marker);

                await AssertCryptoFailureAsync(() => DecryptToJObjectAsync(encrypted, settings));
            }
        }

        [TestMethod]
        public async Task LegacyFormat_RoundTripUnchanged_AndNotReadableAsAuthenticated()
        {
            EncryptionSettings legacySettings = CreateScalarSettings(authenticateType: false);
            JObject encrypted = await EncryptScalarDocumentAsync(legacySettings);
            Assert.AreEqual(0x1, Convert.FromBase64String(encrypted.Value<string>("Str"))[1]);

            JObject decrypted = await DecryptToJObjectAsync((JObject)encrypted.DeepClone(), legacySettings);
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse(ScalarDocument), decrypted), decrypted.ToString());

            await AssertCryptoFailureAsync(() => DecryptToJObjectAsync(encrypted, CreateScalarSettings(authenticateType: true)));
        }

        [TestMethod]
        public async Task LegacyFormat_ScalarToScalarSwap_IsNotDetected()
        {
            // Policy v1/v2 values do not authenticate the type: a Long relabelled as Double decodes without error.
            EncryptionSettings legacySettings = CreateScalarSettings(authenticateType: false);
            JObject encrypted = await EncryptScalarDocumentAsync(legacySettings);
            SetTypeMarker(encrypted, "Long", DoubleMarker);

            JObject decrypted = await DecryptToJObjectAsync((JObject)encrypted.DeepClone(), legacySettings);
            Assert.AreEqual(JTokenType.Float, decrypted["Long"].Type);

            EncryptionSettings authenticatedSettings = CreateScalarSettings(authenticateType: true);
            JObject authenticated = await EncryptScalarDocumentAsync(authenticatedSettings);
            SetTypeMarker(authenticated, "Long", DoubleMarker);
            await AssertCryptoFailureAsync(() => DecryptToJObjectAsync(authenticated, authenticatedSettings));
        }

        [TestMethod]
        public void PolicyFormatVersion_AboveClientMaximum_RequiresUpgrade()
        {
            // A client whose maximum is 2 must refuse a version 3 policy instead of writing unauthenticated values.
            InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(
                () => EncryptionSettings.ThrowIfUnsupportedPolicyFormatVersion(policyFormatVersion: 3, maxSupportedPolicyFormatVersion: 2));
            StringAssert.Contains(ex.Message, "upgrade");

            for (int version = 1; version <= 3; version++)
            {
                EncryptionSettings.ThrowIfUnsupportedPolicyFormatVersion(version, Constants.SupportedClientEncryptionPolicyFormatVersion);
            }

            Assert.ThrowsException<InvalidOperationException>(
                () => EncryptionSettings.ThrowIfUnsupportedPolicyFormatVersion(4, Constants.SupportedClientEncryptionPolicyFormatVersion));
        }

        [TestMethod]
        public async Task UnsupportedOrMissingTypeMarker_IsRejected()
        {
            foreach (bool authenticateType in new[] { false, true })
            {
                EncryptionSettings settings = CreateScalarSettings(authenticateType);

                foreach (byte marker in new byte[] { 0, 1, 6, 0xFF })
                {
                    JObject encrypted = await EncryptScalarDocumentAsync(settings);
                    SetTypeMarker(encrypted, "Str", marker);
                    await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => DecryptToJObjectAsync(encrypted, settings));
                }

                foreach (byte[] value in new[] { Array.Empty<byte>(), new byte[] { StringMarker } })
                {
                    JObject encrypted = await EncryptScalarDocumentAsync(settings);
                    encrypted["Str"] = Convert.ToBase64String(value);
                    await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => DecryptToJObjectAsync(encrypted, settings));
                }
            }
        }

        private const string ScalarDocument = @"{ ""id"": ""doc"", ""Str"": ""text"", ""Long"": 42, ""Double"": 3.5, ""Bool"": true }";

        private static readonly string[] ScalarProperties = { "Str", "Long", "Double", "Bool" };

        private static EncryptionSettings CreateScalarSettings(bool authenticateType)
        {
            Mde.AeadAes256CbcHmac256EncryptionAlgorithm algorithm = TestCryptoHelpers.CreateAlgorithm(Mde.EncryptionType.Randomized);
            EncryptionSettings settings = new ("rid", new List<string> { "/id" });
            EncryptionContainer container = (EncryptionContainer)FormatterServices.GetUninitializedObject(typeof(EncryptionContainer));
            foreach (string property in ScalarProperties)
            {
                settings.SetEncryptionSettingForProperty(
                    property,
                    new EncryptionSettingForProperty("cek1", Mde.EncryptionType.Randomized, container, "dbRid", algorithm, authenticateType));
            }

            return settings;
        }

        private static async Task<JObject> EncryptScalarDocumentAsync(EncryptionSettings settings)
        {
            using Stream input = ToStream(ScalarDocument);
            Stream encrypted = await EncryptionProcessor.EncryptAsync(input, settings, new EncryptionDiagnosticsContext(), CancellationToken.None);
            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(encrypted);
        }

        private static async Task<JObject> DecryptToJObjectAsync(JObject encrypted, EncryptionSettings settings)
        {
            Stream decrypted = await EncryptionProcessor.DecryptAsync(
                EncryptionProcessor.BaseSerializer.ToStream(encrypted),
                settings,
                new EncryptionDiagnosticsContext(),
                CancellationToken.None);
            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(decrypted);
        }

        // MdeSrc resource lookup currently fails while formatting the message, so accept either exception.
        private static void AssertCryptoFailure(Action action)
        {
            AssertCryptoFailureAsync(() =>
            {
                action();
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        }

        private static async Task AssertCryptoFailureAsync(Func<Task> action)
        {
            Exception ex = null;
            try
            {
                await action();
            }
            catch (Exception e)
            {
                ex = e;
            }

            Assert.IsTrue(
                ex is Microsoft.Data.Encryption.MicrosoftDataEncryptionException || ex is System.Resources.MissingManifestResourceException,
                ex?.ToString() ?? "No exception thrown.");
        }

        private static void SetTypeMarker(JObject encrypted, string property, byte marker)
        {
            byte[] bytes = Convert.FromBase64String(encrypted.Value<string>(property));
            bytes[0] = marker;
            encrypted[property] = Convert.ToBase64String(bytes);
        }
    }
}
