//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Azure.Cosmos.Encryption.Custom.Tests;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;
    using Newtonsoft.Json.Linq;
    using TestDoc = TestCommon.TestDoc;

    [TestClass]
    public class EncryptedValueValidationTests
    {
        private const string DekId = "dekId";
        private const byte NullMarker = 1;
        private const byte StringMarker = 2;
        private const byte DoubleMarker = 3;
        private const byte LongMarker = 4;
        private const byte BooleanMarker = 5;
        private const byte ArrayMarker = 6;
        private const byte ObjectMarker = 7;

        private static readonly EncryptionIntegrityPolicy Required = EncryptionIntegrityPolicy.AuthenticatedTypeMarkersRequired;

        private static TestEncryptorFactory.MdeConcreteEncryptor encryptor;

        [ClassInitialize]
        public static void ClassInitialize(TestContext testContext)
        {
            _ = testContext;
            encryptor = TestEncryptorFactory.CreateMde(DekId);
        }

        public static IEnumerable<object[]> Processors => EnumerateJsonProcessors().Select(p => new object[] { (int)p });

        public static IEnumerable<object[]> ProcessorCombinations =>
            from enc in EnumerateJsonProcessors()
            from dec in EnumerateJsonProcessors()
            select new object[] { (int)enc, (int)dec };

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task ModifiedTypeMarker_ScalarToContainer_IsRejected(int processor)
        {
            foreach (byte marker in new[] { ObjectMarker, ArrayMarker })
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                SetCipherText(encrypted, "SensitiveStr", bytes => bytes[0] = marker);

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveStr");
            }
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task UnsupportedTypeMarker_IsRejected(int processor)
        {
            foreach (byte marker in new byte[] { 0, NullMarker, 8, 0xFF })
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                SetCipherText(encrypted, "SensitiveStr", bytes => bytes[0] = marker);

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveStr");
            }
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task EmptyOrMarkerOnlyCipherText_IsRejected(int processor)
        {
            foreach (byte[] value in new[] { Array.Empty<byte>(), new byte[] { StringMarker } })
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                encrypted["SensitiveStr"] = Convert.ToBase64String(value);

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, null);
            }
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task ContainerValueNotMatchingMarker_IsRejected(int processor)
        {
            (byte marker, string json)[] cases =
            {
                (ObjectMarker, "{\"a\":1}{\"b\":2}"),
                (ObjectMarker, "{\"a\":1} 5"),
                (ObjectMarker, "[1,2]"),
                (ArrayMarker, "{\"a\":1}"),
                (ArrayMarker, "[1] [2]"),
                (ArrayMarker, "\"text\""),
            };

            foreach ((byte marker, string json) in cases)
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                encrypted["SensitiveDict"] = Convert.ToBase64String(new[] { marker }.Concat(TestCommon.EncryptData(Encoding.UTF8.GetBytes(json))).ToArray());

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveDict");
            }
        }

        [TestMethod]
        [DynamicData(nameof(ProcessorCombinations))]
        public async Task AuthenticatedTypeMarkers_RoundTrip(int encryptionProcessor, int decryptionProcessor)
        {
            TestDoc testDoc = TestDoc.Create();
            JObject encrypted = await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: true, (JsonProcessor)encryptionProcessor);

            Assert.AreEqual(EncryptionFormatVersion.MdeAuthenticatedTypeMarker, encrypted[Constants.EncryptedInfo].Value<int>("_ef"));

            JObject decrypted = await DecryptAsync(encrypted, encryptor.Object, (JsonProcessor)decryptionProcessor);
            AssertMatches(testDoc, decrypted);
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task AuthenticatedTypeMarkers_OuterMarkerChange_IsRejected(int processor)
        {
            foreach ((string property, byte marker) in new[] { ("SensitiveStr", LongMarker), ("SensitiveInt", StringMarker), ("SensitiveStr", ObjectMarker), ("SensitiveDict", ArrayMarker) })
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: true);
                SetCipherText(encrypted, property, bytes => bytes[0] = marker);

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, property);
            }
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task DefaultReader_AcceptsBothFormats(int processor)
        {
            foreach (bool authenticated in new[] { false, true })
            {
                TestDoc testDoc = TestDoc.Create();
                JObject encrypted = await EncryptAsync(testDoc, authenticated);

                Assert.AreEqual(
                    authenticated ? EncryptionFormatVersion.MdeAuthenticatedTypeMarker : EncryptionFormatVersion.Mde,
                    encrypted[Constants.EncryptedInfo].Value<int>("_ef"));

                AssertMatches(testDoc, await DecryptAsync(encrypted, encryptor.Object, (JsonProcessor)processor));
            }
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task RequiredAuthenticatedTypeMarkers_RejectsLegacyFormat(int processor)
        {
            TestDoc testDoc = TestDoc.Create();
            JObject authenticated = await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: true);
            AssertMatches(testDoc, await DecryptAsync(authenticated, encryptor.Object, (JsonProcessor)processor, Required));

            JObject legacy = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
            await AssertRequiredRejectsAsync(legacy, (JsonProcessor)processor, Required, "authenticated type markers are required");
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task RequiredAuthenticatedTypeMarkers_WritesAuthenticatedFormat(int processor)
        {
            TestDoc testDoc = TestDoc.Create();

            JObject encrypted = await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: false, (JsonProcessor)processor, integrityPolicy: Required);

            Assert.AreEqual(EncryptionFormatVersion.MdeAuthenticatedTypeMarker, encrypted[Constants.EncryptedInfo].Value<int>("_ef"));
            AssertMatches(testDoc, await DecryptAsync(encrypted, encryptor.Object, (JsonProcessor)processor, Required));
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task FormatRelabel_DefaultReaderAcceptsAlteredValue_RequiredRejects(int processor)
        {
            // Documented residual: without Require, a format 4 document relabelled as format 3 decodes to an altered value.
            TestDoc testDoc = TestDoc.Create();
            JObject encrypted = await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: true);
            encrypted[Constants.EncryptedInfo]["_ef"] = EncryptionFormatVersion.Mde;
            KeepOnlyEncryptedPath(encrypted, "SensitiveStr");

            JObject decrypted = await DecryptAsync(encrypted, encryptor.Object, (JsonProcessor)processor);
            Assert.AreEqual("\u0002" + testDoc.SensitiveStr, decrypted.Value<string>("SensitiveStr"));

            await AssertRequiredRejectsAsync(encrypted, (JsonProcessor)processor, Required, "authenticated type markers are required");
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task FormatRelabel_ScalarLengthMismatch_IsRejected(int processor)
        {
            JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: true);
            encrypted[Constants.EncryptedInfo]["_ef"] = EncryptionFormatVersion.Mde;

            // Inner "marker || 8-byte long" is 9 bytes, which no longer fits the Long marker.
            KeepOnlyEncryptedPath(encrypted, "SensitiveInt");
            await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveInt");
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task LegacyFormat_ScalarToScalarSwap_IsNotDetected(int processor)
        {
            // Documented residual of format 3: same-size scalar markers can be exchanged without detection.
            TestDoc testDoc = TestDoc.Create();
            JObject encrypted = await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: false);
            SetCipherText(encrypted, "SensitiveInt", bytes => bytes[0] = DoubleMarker);

            JObject decrypted = await DecryptAsync(encrypted, encryptor.Object, (JsonProcessor)processor);
            Assert.AreEqual(JTokenType.Float, decrypted["SensitiveInt"].Type);
            Assert.AreEqual(BitConverter.Int64BitsToDouble(testDoc.SensitiveInt), decrypted.Value<double>("SensitiveInt"));

            JObject authenticated = await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: true);
            SetCipherText(authenticated, "SensitiveInt", bytes => bytes[0] = DoubleMarker);
            await AssertDecryptFailsAsync(authenticated, (JsonProcessor)processor, "SensitiveInt");
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task LegacyFormat_ScalarLengthMismatch_IsRejected(int processor)
        {
            JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
            SetCipherText(encrypted, "SensitiveStr", bytes => bytes[0] = BooleanMarker);

            await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveStr");
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task EncryptedValueNotString_IsRejected(int processor)
        {
            foreach (JToken value in new JToken[] { 5, true, new JObject(), new JArray() })
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                encrypted["SensitiveStr"] = value;

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveStr");
            }
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task RequiredPaths_UnlistedOrMissingMetadata_IsRejected(int processor)
        {
            EncryptionIntegrityPolicy policy = EncryptionIntegrityPolicy.Create(new[] { "/SensitiveStr" });

            JObject stripped = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: true);
            ((JArray)stripped[Constants.EncryptedInfo]["_ep"]).Where(t => t.Value<string>() == "/SensitiveStr").ToList().ForEach(t => t.Remove());
            stripped["SensitiveStr"] = "replaced";

            // Path checks are opt-in; the plain Require policy only validates listed paths.
            Assert.AreEqual("replaced", (await DecryptAsync(stripped, encryptor.Object, (JsonProcessor)processor, Required)).Value<string>("SensitiveStr"));
            await AssertRequiredRejectsAsync(stripped, (JsonProcessor)processor, policy, "/SensitiveStr");

            JObject plain = JObject.FromObject(TestDoc.Create());
            await AssertRequiredRejectsAsync(plain, (JsonProcessor)processor, policy, "/SensitiveStr");

            plain["SensitiveStr"] = JValue.CreateNull();
            Assert.AreEqual(JTokenType.Null, (await DecryptAsync(plain, encryptor.Object, (JsonProcessor)processor, policy))["SensitiveStr"].Type);

            plain.Remove("SensitiveStr");
            Assert.IsNull((await DecryptAsync(plain, encryptor.Object, (JsonProcessor)processor, policy))["SensitiveStr"]);

            TestDoc testDoc = TestDoc.Create();
            AssertMatches(testDoc, await DecryptAsync(await EncryptAsync(testDoc, useAuthenticatedTypeMarkers: true), encryptor.Object, (JsonProcessor)processor, policy));
        }

        [TestMethod]
        public void RequiredPaths_InvalidPath_Throws()
        {
            foreach (string path in new[] { null, "", "SensitiveStr", "/a/b", "/id", "/" })
            {
                Assert.ThrowsException<ArgumentException>(() => EncryptionIntegrityPolicy.Create(new[] { path }), path ?? "null");
            }

            Assert.ThrowsException<ArgumentNullException>(() => EncryptionIntegrityPolicy.Create(null));
        }

        [TestMethod]
        public async Task RequiredAuthenticatedTypeMarkers_RejectsLegacyAlgorithm()
        {
            const JsonProcessor processor = JsonProcessor.Newtonsoft;
            Mock<Encryptor> legacyEncryptor = TestEncryptorFactory.CreateLegacy(DekId);
#pragma warning disable CS0618 // Type or member is obsolete
            EncryptionOptions options = new ()
            {
                DataEncryptionKeyId = DekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                PathsToEncrypt = TestDoc.PathsToEncrypt,
            };
#pragma warning restore CS0618 // Type or member is obsolete

            Stream legacyStream = await EncryptionProcessor.EncryptAsync(
                TestDoc.Create().ToStream(),
                legacyEncryptor.Object,
                RequestOptionsOverrideHelper.Create(options, JsonProcessor.Newtonsoft),
                new CosmosDiagnosticsContext(),
                CancellationToken.None);
            JObject legacy = EncryptionProcessor.BaseSerializer.FromStream<JObject>(legacyStream);

            Assert.IsNotNull(await DecryptAsync(legacy, legacyEncryptor.Object, processor));
            Exception ex = await CaptureAsync(() => DecryptAsync(legacy, legacyEncryptor.Object, processor, Required));
            Assert.IsNotNull(ex, "Legacy algorithm should be rejected when authenticated type markers are required.");
            StringAssert.Contains(ex.ToString(), "authenticated type markers are required");

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => EncryptionProcessor.EncryptAsync(
                TestDoc.Create().ToStream(),
                legacyEncryptor.Object,
                RequestOptionsOverrideHelper.Create(options, processor),
                new CosmosDiagnosticsContext(),
                CancellationToken.None,
                Required));
        }

        [TestMethod]
        [DynamicData(nameof(Processors))]
        public async Task ContainerValue_TrailingContentOrComment_IsRejected(int processor)
        {
            foreach (string json in new[] { "{\"a\":1}/*c*/", "{\"a\":1}//c", "{\"a\":1}}", "{\"a\":1}," })
            {
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                encrypted["SensitiveDict"] = Convert.ToBase64String(new[] { ObjectMarker }.Concat(TestCommon.EncryptData(Encoding.UTF8.GetBytes(json))).ToArray());

                await AssertDecryptFailsAsync(encrypted, (JsonProcessor)processor, "SensitiveDict");
            }
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public async Task StreamProcessor_ContainerValueDepth_MatchesServiceLimit()
        {
            foreach ((int depth, bool accepted) in new[] { (100, true), (200, false) })
            {
                string json = string.Concat(Enumerable.Repeat("{\"a\":", depth - 1)) + "{}" + new string('}', depth - 1);
                JObject encrypted = await EncryptAsync(TestDoc.Create(), useAuthenticatedTypeMarkers: false);
                encrypted["SensitiveDict"] = Convert.ToBase64String(new[] { ObjectMarker }.Concat(TestCommon.EncryptData(Encoding.UTF8.GetBytes(json))).ToArray());

                MemoryStream output = new ();
                Exception ex = await CaptureAsync(() => EncryptionProcessor.DecryptAsync(
                    EncryptionProcessor.BaseSerializer.ToStream(encrypted),
                    output,
                    encryptor.Object,
                    new CosmosDiagnosticsContext(),
                    RequestOptionsOverrideHelper.Create(JsonProcessor.Stream),
                    CancellationToken.None));

                Assert.AreEqual(accepted, ex == null, ex?.ToString());
                if (accepted)
                {
                    StringAssert.Contains(Encoding.UTF8.GetString(output.ToArray()), json);
                }
            }
        }
#endif

        [TestMethod]
        public async Task UseAuthenticatedTypeMarkers_WithLegacyAlgorithm_Throws()
        {
#pragma warning disable CS0618 // Type or member is obsolete
            EncryptionOptions options = new ()
            {
                DataEncryptionKeyId = DekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.AEAes256CbcHmacSha256Randomized,
                PathsToEncrypt = TestDoc.PathsToEncrypt,
                UseAuthenticatedTypeMarkers = true,
            };
#pragma warning restore CS0618 // Type or member is obsolete

            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => EncryptionProcessor.EncryptAsync(
                TestDoc.Create().ToStream(),
                encryptor.Object,
                RequestOptionsOverrideHelper.Create(options, JsonProcessor.Newtonsoft),
                new CosmosDiagnosticsContext(),
                CancellationToken.None));
        }

        [TestMethod]
        public void RequireAuthenticatedTypeMarkers_OnNonEncryptionContainer_Throws()
        {
            Assert.ThrowsException<ArgumentException>(() => new Mock<Container>().Object.RequireAuthenticatedTypeMarkers());
        }

        private static async Task<JObject> EncryptAsync(TestDoc testDoc, bool useAuthenticatedTypeMarkers, JsonProcessor processor = JsonProcessor.Newtonsoft, EncryptionIntegrityPolicy integrityPolicy = null)
        {
            EncryptionOptions options = new ()
            {
                DataEncryptionKeyId = DekId,
                EncryptionAlgorithm = CosmosEncryptionAlgorithm.MdeAeadAes256CbcHmac256Randomized,
                PathsToEncrypt = TestDoc.PathsToEncrypt,
                UseAuthenticatedTypeMarkers = useAuthenticatedTypeMarkers,
            };

            Stream encryptedStream = await EncryptionProcessor.EncryptAsync(
                testDoc.ToStream(),
                encryptor.Object,
                RequestOptionsOverrideHelper.Create(options, processor),
                new CosmosDiagnosticsContext(),
                CancellationToken.None,
                integrityPolicy);

            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(encryptedStream);
        }

        private static async Task<JObject> DecryptAsync(JObject encrypted, Encryptor decryptor, JsonProcessor processor, EncryptionIntegrityPolicy integrityPolicy = null)
        {
            (Stream decryptedStream, _) = await EncryptionProcessor.DecryptAsync(
                EncryptionProcessor.BaseSerializer.ToStream(encrypted),
                decryptor,
                new CosmosDiagnosticsContext(),
                RequestOptionsOverrideHelper.Create(processor),
                CancellationToken.None,
                integrityPolicy);

            return EncryptionProcessor.BaseSerializer.FromStream<JObject>(decryptedStream);
        }

        private static void KeepOnlyEncryptedPath(JObject encrypted, string property)
        {
            JArray paths = (JArray)encrypted[Constants.EncryptedInfo]["_ep"];
            foreach (JToken path in paths.ToList().Where(p => p.Value<string>() != "/" + property))
            {
                encrypted.Remove(path.Value<string>().Substring(1));
                path.Remove();
            }
        }

        private static void SetCipherText(JObject encrypted, string property, Action<byte[]> mutate)
        {
            byte[] bytes = Convert.FromBase64String(encrypted.Value<string>(property));
            mutate(bytes);
            encrypted[property] = Convert.ToBase64String(bytes);
        }

        private static async Task AssertDecryptFailsAsync(JObject encrypted, JsonProcessor processor, string expectedProperty)
        {
            Exception ex = await CaptureAsync(() => DecryptAsync(encrypted, encryptor.Object, processor));
            Assert.IsNotNull(ex, $"Decryption should fail ({processor}): {encrypted}");
            if (expectedProperty != null)
            {
                StringAssert.Contains(ex.ToString(), "/" + expectedProperty);
            }
        }

        private static async Task AssertRequiredRejectsAsync(JObject encrypted, JsonProcessor processor, EncryptionIntegrityPolicy policy, string expectedMessage)
        {
            Exception ex = await CaptureAsync(() => DecryptAsync(encrypted, encryptor.Object, processor, policy));
            Assert.IsNotNull(ex, $"Decryption should fail ({processor}): {encrypted}");
            Assert.IsFalse(Flatten(ex).Any(e => e is NotSupportedException), ex.ToString());
            StringAssert.Contains(ex.ToString(), expectedMessage);
        }

        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static IEnumerable<Exception> Flatten(Exception ex)
        {
            for (Exception current = ex; current != null; current = current.InnerException)
            {
                yield return current;
            }
        }

        private static void AssertMatches(TestDoc expected, JObject decrypted)
        {
            Assert.AreEqual(expected.SensitiveStr, decrypted.Value<string>("SensitiveStr"));
            Assert.AreEqual(expected.SensitiveInt, decrypted.Value<int>("SensitiveInt"));
            CollectionAssert.AreEqual(expected.SensitiveArr, decrypted["SensitiveArr"].ToObject<string[]>());
            CollectionAssert.AreEquivalent(expected.SensitiveDict.ToList(), decrypted["SensitiveDict"].ToObject<Dictionary<string, string>>().ToList());
            Assert.IsNull(decrypted[Constants.EncryptedInfo]);
        }

        private static IEnumerable<JsonProcessor> EnumerateJsonProcessors()
        {
            yield return JsonProcessor.Newtonsoft;
#if NET8_0_OR_GREATER
            yield return JsonProcessor.Stream;
#endif
        }
    }
}
