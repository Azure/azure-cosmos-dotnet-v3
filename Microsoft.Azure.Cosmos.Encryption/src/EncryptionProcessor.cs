//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Data.Encryption.Cryptography;
    using Microsoft.Data.Encryption.Cryptography.Serializers;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    internal static class EncryptionProcessor
    {
        private static readonly SqlSerializerFactory SqlSerializerFactory = SqlSerializerFactory.Default;

        // UTF-8 Encoding
        private static readonly SqlVarCharSerializer SqlVarcharSerializer = new SqlVarCharSerializer(size: -1, codePageCharacterEncoding: 65001);

        internal enum TypeMarker : byte
        {
            Null = 1, // not used
            Boolean = 2,
            Double = 3,
            Long = 4,
            String = 5,
        }

        public static CosmosJsonDotNetSerializer BaseSerializer { get; } = new CosmosJsonDotNetSerializer(
            new JsonSerializerSettings()
            {
                DateParseHandling = DateParseHandling.None,
                MaxDepth = 64, // https://github.com/advisories/GHSA-5crp-9r3c-p9vr
            });

        /// <remarks>
        /// If there isn't any PathsToEncrypt, input stream will be returned without any modification.
        /// Else input stream will be disposed, and a new stream is returned.
        /// In case of an exception, input stream won't be disposed, but position will be end of stream.
        /// </remarks>
        public static async Task<Stream> EncryptAsync(
            Stream input,
            EncryptionSettings encryptionSettings,
            EncryptionDiagnosticsContext operationDiagnostics,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            operationDiagnostics?.Begin(Constants.DiagnosticsEncryptOperation);
            int propertiesEncryptedCount = 0;

            JObject itemJObj = EncryptionProcessor.BaseSerializer.FromStream<JObject>(input);

            foreach (string propertyName in encryptionSettings.PropertiesToEncrypt)
            {
                // possibly a wrong path configured in the Client Encryption Policy, ignore.
                JProperty propertyToEncrypt = itemJObj.Property(propertyName);
                if (propertyToEncrypt == null)
                {
                    continue;
                }

                EncryptionSettingForProperty settingforProperty = encryptionSettings.GetEncryptionSettingForProperty(propertyName);

                if (settingforProperty == null)
                {
                    throw new ArgumentException($"Invalid Encryption Setting for the Property:{propertyName}. ");
                }

                await EncryptJTokenAsync(
                    propertyToEncrypt.Value,
                    settingforProperty,
                    propertyName == "id",
                    cancellationToken);

                propertiesEncryptedCount++;
            }

            Stream result = EncryptionProcessor.BaseSerializer.ToStream(itemJObj);
            input.Dispose();

            operationDiagnostics?.End(propertiesEncryptedCount);
            return result;
        }

        /// <remarks>
        /// If there isn't any data that needs to be decrypted, input stream will be returned without any modification.
        /// Else input stream will be disposed, and a new stream is returned.
        /// In case of an exception, input stream won't be disposed, but position will be end of stream.
        /// </remarks>
        public static async Task<Stream> DecryptAsync(
            Stream input,
            EncryptionSettings encryptionSettings,
            EncryptionDiagnosticsContext operationDiagnostics,
            CancellationToken cancellationToken)
        {
            if (input == null)
            {
                return input;
            }

            Debug.Assert(input.CanSeek, "DecryptAsync input.CanSeek false");

            operationDiagnostics?.Begin(Constants.DiagnosticsDecryptOperation);
            JObject itemJObj = RetrieveItem(input);

            int propertiesDecryptedCount = await DecryptObjectAsync(
                itemJObj,
                encryptionSettings,
                cancellationToken);

            Stream result = EncryptionProcessor.BaseSerializer.ToStream(itemJObj);
            input.Dispose();

            operationDiagnostics?.End(propertiesDecryptedCount);

            return result;
        }

        public static async Task<(JObject, int)> DecryptAsync(
            JObject document,
            EncryptionSettings encryptionSettings,
            CancellationToken cancellationToken)
        {
            Debug.Assert(document != null,  "DecryptAsync document null");

            int propertiesDecryptedCount = await DecryptObjectAsync(
                document,
                encryptionSettings,
                cancellationToken);

            return (document, propertiesDecryptedCount);
        }

        internal static async Task<Stream> DeserializeAndDecryptResponseAsync(
           Stream content,
           EncryptionSettings encryptionSettings,
           EncryptionDiagnosticsContext operationDiagnostics,
           CancellationToken cancellationToken)
        {
            if (!encryptionSettings.PropertiesToEncrypt.Any())
            {
                return content;
            }

            operationDiagnostics?.Begin(Constants.DiagnosticsDecryptOperation);
            JObject contentJObj = EncryptionProcessor.BaseSerializer.FromStream<JObject>(content);

            if (!(contentJObj.SelectToken(Constants.DocumentsResourcePropertyName) is JArray documents))
            {
                throw new InvalidOperationException("Feed Response body contract was violated. Feed response did not have an array of Documents. ");
            }

            int totalPropertiesDecryptedCount = 0;
            foreach (JToken value in documents)
            {
                if (value is not JObject document)
                {
                    continue;
                }

                (_, int propertiesDecrypted) = await EncryptionProcessor.DecryptAsync(
                    document,
                    encryptionSettings,
                    cancellationToken);

                totalPropertiesDecryptedCount += propertiesDecrypted;
            }

            operationDiagnostics?.End(totalPropertiesDecryptedCount);

            // the contents get decrypted in place by DecryptAsync.
            return EncryptionProcessor.BaseSerializer.ToStream(contentJObj);
        }

        internal static async Task<Stream> EncryptValueStreamAsync(
            Stream valueStreamToEncrypt,
            EncryptionSettingForProperty encryptionSettingForProperty,
            bool shouldEscape,
            CancellationToken cancellationToken)
        {
            if (valueStreamToEncrypt == null)
            {
                throw new ArgumentNullException(nameof(valueStreamToEncrypt));
            }

            if (encryptionSettingForProperty == null)
            {
                throw new ArgumentNullException(nameof(encryptionSettingForProperty));
            }

            JToken propertyValueToEncrypt = EncryptionProcessor.BaseSerializer.FromStream<JToken>(valueStreamToEncrypt);

            JToken encryptedPropertyValue = propertyValueToEncrypt;

            if (propertyValueToEncrypt.Type == JTokenType.Object || propertyValueToEncrypt.Type == JTokenType.Array)
            {
                await EncryptJTokenAsync(
                    jTokenToEncrypt: encryptedPropertyValue,
                    encryptionSettingForProperty: encryptionSettingForProperty,
                    shouldEscape: shouldEscape,
                    cancellationToken: cancellationToken);
            }
            else
            {
                encryptedPropertyValue = await SerializeAndEncryptValueAsync(
                    jTokenToEncrypt: propertyValueToEncrypt,
                    encryptionSettingForProperty: encryptionSettingForProperty,
                    shouldEscape: shouldEscape,
                    cancellationToken: cancellationToken);
            }

            return EncryptionProcessor.BaseSerializer.ToStream(encryptedPropertyValue);
        }

        internal static (TypeMarker, byte[]) Serialize(JToken propertyValue)
        {
            return propertyValue.Type switch
            {
                JTokenType.Boolean => (TypeMarker.Boolean, SqlSerializerFactory.GetDefaultSerializer<bool>().Serialize(propertyValue.ToObject<bool>())),
                JTokenType.Float => (TypeMarker.Double, SqlSerializerFactory.GetDefaultSerializer<double>().Serialize(propertyValue.ToObject<double>())),
                JTokenType.Integer => (TypeMarker.Long, SqlSerializerFactory.GetDefaultSerializer<long>().Serialize(propertyValue.ToObject<long>())),
                JTokenType.String => (TypeMarker.String, SqlVarcharSerializer.Serialize(propertyValue.ToObject<string>())),
                _ => throw new InvalidOperationException($"Invalid or Unsupported Data Type Passed : {propertyValue.Type}. "),
            };
        }

        internal static JToken DeserializeAndAddProperty(
            byte[] serializedBytes,
            TypeMarker typeMarker)
        {
            return typeMarker switch
            {
                TypeMarker.Boolean => SqlSerializerFactory.GetDefaultSerializer<bool>().Deserialize(serializedBytes),
                TypeMarker.Double => SqlSerializerFactory.GetDefaultSerializer<double>().Deserialize(serializedBytes),
                TypeMarker.Long => SqlSerializerFactory.GetDefaultSerializer<long>().Deserialize(serializedBytes),
                TypeMarker.String => SqlVarcharSerializer.Deserialize(serializedBytes),
                _ => throw new InvalidOperationException($"Invalid or Unsupported Data Type Passed : {typeMarker}. "),
            };
        }

        internal static async Task EncryptJTokenAsync(
            JToken jTokenToEncrypt,
            EncryptionSettingForProperty encryptionSettingForProperty,
            bool shouldEscape,
            CancellationToken cancellationToken)
        {
            // Top Level can be an Object
            if (jTokenToEncrypt.Type == JTokenType.Object)
            {
                foreach (JProperty jProperty in jTokenToEncrypt.Children<JProperty>())
                {
                    await EncryptJTokenAsync(
                        jProperty.Value,
                        encryptionSettingForProperty,
                        shouldEscape,
                        cancellationToken);
                }
            }
            else if (jTokenToEncrypt.Type == JTokenType.Array)
            {
                if (jTokenToEncrypt.Children().Any())
                {
                    for (int i = 0; i < jTokenToEncrypt.Count(); i++)
                    {
                        await EncryptJTokenAsync(
                            jTokenToEncrypt[i],
                            encryptionSettingForProperty,
                            shouldEscape,
                            cancellationToken);
                    }
                }
            }
            else
            {
                jTokenToEncrypt.Replace(await SerializeAndEncryptValueAsync(
                    jTokenToEncrypt,
                    encryptionSettingForProperty,
                    shouldEscape,
                    cancellationToken));
            }

            return;
        }

        internal static async Task DecryptJTokenAsync(
            JToken jTokenToDecrypt,
            EncryptionSettingForProperty encryptionSettingForProperty,
            bool isEscaped,
            CancellationToken cancellationToken)
        {
            if (jTokenToDecrypt.Type == JTokenType.Object)
            {
                foreach (JProperty jProperty in jTokenToDecrypt.Children<JProperty>())
                {
                    await DecryptJTokenAsync(
                        jProperty.Value,
                        encryptionSettingForProperty,
                        isEscaped,
                        cancellationToken);
                }
            }
            else if (jTokenToDecrypt.Type == JTokenType.Array)
            {
                if (jTokenToDecrypt.Children().Any())
                {
                    for (int i = 0; i < jTokenToDecrypt.Count(); i++)
                    {
                        await DecryptJTokenAsync(
                            jTokenToDecrypt[i],
                            encryptionSettingForProperty,
                            isEscaped,
                            cancellationToken);
                    }
                }
            }
            else
            {
                jTokenToDecrypt.Replace(await DecryptAndDeserializeValueAsync(
                    jTokenToDecrypt,
                    encryptionSettingForProperty,
                    isEscaped,
                    cancellationToken));
            }
        }

        internal static string ConvertToBase64UriSafeString(byte[] bytesToProcess)
        {
            string base64String = Convert.ToBase64String(bytesToProcess);

            // Base 64 Encoding with URL and Filename Safe Alphabet  https://datatracker.ietf.org/doc/html/rfc4648#section-5
            // https://docs.microsoft.com/en-us/azure/cosmos-db/concepts-limits#per-item-limits, due to base64 conversion and encryption
            // the permissible size of the property will further reduce.
            return new StringBuilder(base64String, base64String.Length).Replace("/", "_").Replace("+", "-").ToString();
        }

        internal static byte[] ConvertFromBase64UriSafeString(string uriSafeBase64String)
        {
            StringBuilder fromUriSafeBase64String = new StringBuilder(uriSafeBase64String, uriSafeBase64String.Length).Replace("_", "/").Replace("-", "+");
            return Convert.FromBase64String(fromUriSafeBase64String.ToString());
        }

        private static async Task<JToken> SerializeAndEncryptValueAsync(
           JToken jTokenToEncrypt,
           EncryptionSettingForProperty encryptionSettingForProperty,
           bool shouldEscape,
           CancellationToken cancellationToken)
        {
            JToken propertyValueToEncrypt = jTokenToEncrypt;

            if (propertyValueToEncrypt.Type == JTokenType.Null)
            {
                return propertyValueToEncrypt;
            }

            if (shouldEscape)
            {
                if (jTokenToEncrypt.Type != JTokenType.String)
                {
                    throw new ArgumentException("Unsupported argument type. The value to escape has to be string type. Please refer to https://aka.ms/CosmosClientEncryption for more details.");
                }
            }

            (TypeMarker typeMarker, byte[] plainText) = Serialize(propertyValueToEncrypt);

            AeadAes256CbcHmac256EncryptionAlgorithm aeadAes256CbcHmac256EncryptionAlgorithm = await encryptionSettingForProperty.BuildEncryptionAlgorithmForSettingAsync(cancellationToken: cancellationToken);
            byte[] cipherText = encryptionSettingForProperty.AuthenticateType
                ? aeadAes256CbcHmac256EncryptionAlgorithm.Encrypt(plainText, (byte)typeMarker)
                : aeadAes256CbcHmac256EncryptionAlgorithm.Encrypt(plainText);

            if (cipherText == null)
            {
                throw new InvalidOperationException($"{nameof(SerializeAndEncryptValueAsync)} returned null cipherText from {nameof(aeadAes256CbcHmac256EncryptionAlgorithm.Encrypt)}. ");
            }

            byte[] cipherTextWithTypeMarker = new byte[cipherText.Length + 1];
            cipherTextWithTypeMarker[0] = (byte)typeMarker;
            Buffer.BlockCopy(cipherText, 0, cipherTextWithTypeMarker, 1, cipherText.Length);

            if (shouldEscape)
            {
                // case: id does not support '/','\','?','#'. Convert Base64 string to Uri safe string
                return ConvertToBase64UriSafeString(cipherTextWithTypeMarker);
            }

            return cipherTextWithTypeMarker;
        }

        private static async Task<JToken> DecryptAndDeserializeValueAsync(
            JToken jToken,
            EncryptionSettingForProperty encryptionSettingForProperty,
            bool isEscaped,
            CancellationToken cancellationToken)
        {
            byte[] cipherTextWithTypeMarker = null;

            if (isEscaped)
            {
                if (jToken.Type == JTokenType.Null)
                {
                    return null;
                }

                cipherTextWithTypeMarker = ConvertFromBase64UriSafeString(jToken.ToObject<string>());
            }
            else
            {
                cipherTextWithTypeMarker = jToken.ToObject<byte[]>();
            }

            if (cipherTextWithTypeMarker == null)
            {
                return null;
            }

            if (cipherTextWithTypeMarker.Length < 2)
            {
                throw new InvalidOperationException($"{nameof(DecryptAndDeserializeValueAsync)} received an encrypted value with invalid length {cipherTextWithTypeMarker.Length}.");
            }

            TypeMarker typeMarker = (TypeMarker)cipherTextWithTypeMarker[0];
            if (typeMarker == TypeMarker.Null || !Enum.IsDefined(typeof(TypeMarker), typeMarker))
            {
                throw new InvalidOperationException($"{nameof(DecryptAndDeserializeValueAsync)} received an encrypted value with an unsupported type marker.");
            }

            byte[] cipherText = new byte[cipherTextWithTypeMarker.Length - 1];
            Buffer.BlockCopy(cipherTextWithTypeMarker, 1, cipherText, 0, cipherTextWithTypeMarker.Length - 1);

            AeadAes256CbcHmac256EncryptionAlgorithm aeadAes256CbcHmac256EncryptionAlgorithm = await encryptionSettingForProperty.BuildEncryptionAlgorithmForSettingAsync(cancellationToken: cancellationToken);
            byte[] plainText = encryptionSettingForProperty.AuthenticateType
                ? aeadAes256CbcHmac256EncryptionAlgorithm.Decrypt(cipherText, (byte)typeMarker)
                : aeadAes256CbcHmac256EncryptionAlgorithm.Decrypt(cipherText);

            if (plainText == null)
            {
                throw new InvalidOperationException($"{nameof(DecryptAndDeserializeValueAsync)} returned null plainText from {nameof(aeadAes256CbcHmac256EncryptionAlgorithm.Decrypt)}. ");
            }

            return DeserializeAndAddProperty(
                plainText,
                typeMarker);
        }

        private static async Task<int> DecryptObjectAsync(
            JObject document,
            EncryptionSettings encryptionSettings,
            CancellationToken cancellationToken)
        {
            int propertiesDecryptedCount = 0;
            foreach (string propertyName in encryptionSettings.PropertiesToEncrypt)
            {
                JProperty propertyToDecrypt = document.Property(propertyName);
                if (propertyToDecrypt != null)
                {
                    EncryptionSettingForProperty settingsForProperty = encryptionSettings.GetEncryptionSettingForProperty(propertyName);

                    if (settingsForProperty == null)
                    {
                        throw new ArgumentException($"Invalid Encryption Setting for Property:{propertyName}. ");
                    }

                    await DecryptJTokenAsync(
                        propertyToDecrypt.Value,
                        settingsForProperty,
                        propertyName == "id",
                        cancellationToken);

                    propertiesDecryptedCount++;
                }
            }

            return propertiesDecryptedCount;
        }

        private static JObject RetrieveItem(
            Stream input)
        {
            Debug.Assert(input != null, "RetrieveItem input stream null");

            JObject itemJObj;
            using (StreamReader sr = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true))
            using (JsonTextReader jsonTextReader = new JsonTextReader(sr))
            {
                JsonSerializerSettings jsonSerializerSettings = new JsonSerializerSettings()
                {
                    DateParseHandling = DateParseHandling.None,
                    MaxDepth = 64, // https://github.com/advisories/GHSA-5crp-9r3c-p9vr
                };

                itemJObj = JsonSerializer.Create(jsonSerializerSettings).Deserialize<JObject>(jsonTextReader);
            }

            return itemJObj;
        }
    }
}