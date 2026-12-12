//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.IO;
    using System.Text;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Json;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    /// <summary>
    /// Test class for <see cref="CosmosSerializationUtil"/>
    /// </summary>
    [TestClass]
    public class CosmosSerializationUtilTests
    {
        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void ToStreamForTextJson_PreservesSettingsAndBinarySerializerConfiguration(int wrapperCount)
        {
            CosmosSerializer serializer = new CosmosJsonDotNetSerializer(
                new Newtonsoft.Json.JsonSerializerSettings
                {
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
                    Converters = { new CosmosSerializerHelper.FormatNumbersAsTextConverter() },
                },
                binaryEncodingEnabled: true);
            for (int i = 0; i < wrapperCount; i++)
            {
                serializer = new CosmosJsonSerializerWrapper(serializer);
            }

            var value = new { OriginalName = 42 };
            using (Stream binary = serializer.ToStream(value))
            {
                Assert.AreEqual((int)JsonSerializationFormat.Binary, binary.ReadByte());
            }

            using (Stream text = CosmosSerializationUtil.ToStreamForTextJson(serializer, value))
            using (StreamReader reader = new StreamReader(text))
            {
                Assert.AreEqual("{\"originalName\":\"42\"}", reader.ReadToEnd());
            }

            using (Stream binary = serializer.ToStream(value))
            {
                Assert.AreEqual((int)JsonSerializationFormat.Binary, binary.ReadByte(), "Text preference must not mutate the configured serializer.");
            }
        }

        [TestMethod]
        public void ToStreamForTextJson_RejectsNullSerializer()
        {
            Assert.ThrowsException<ArgumentNullException>(() => CosmosSerializationUtil.ToStreamForTextJson<object>(null, null));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ReadStreamAsTextJson_PreservesOwnershipAndReadsFromCurrentPosition(bool binaryInput)
        {
            const string json = "\"value\"";
            using Stream encoded = CosmosSerializationUtil.ConvertToStreamUsingJsonSerializationFormat(
                Encoding.UTF8.GetBytes(json),
                binaryInput ? JsonSerializationFormat.Binary : JsonSerializationFormat.Text);
            using MemoryStream stream = new MemoryStream();
            stream.WriteByte(0);
            encoded.CopyTo(stream);
            stream.Position = 1;

            Assert.AreEqual(json, CosmosSerializationUtil.ReadStreamAsTextJson(stream));
            Assert.IsTrue(stream.CanRead);
            Assert.AreEqual(stream.Length, stream.Position);
        }

        [TestMethod]
        public void ReadStreamAsTextJson_RejectsNullStream()
        {
            Assert.ThrowsException<ArgumentNullException>(() => CosmosSerializationUtil.ReadStreamAsTextJson(null));
        }

        [TestMethod]
        public void TryConvertBinaryToText_ExtendedScalars_ProducesStandardJson()
        {
            (Action<IJsonWriter> Write, string ExpectedJson)[] values =
            {
                (writer => writer.WriteInt8Value(sbyte.MinValue), "-128"),
                (writer => writer.WriteInt16Value(7), "7"),
                (writer => writer.WriteInt16Value(short.MinValue), "-32768"),
                (writer => writer.WriteInt16Value(short.MaxValue), "32767"),
                (writer => writer.WriteInt32Value(int.MinValue), "-2147483648"),
                (writer => writer.WriteInt64Value(long.MinValue), "-9223372036854775808"),
                (writer => writer.WriteInt64Value(long.MaxValue), "9223372036854775807"),
                (writer => writer.WriteUInt32Value(uint.MaxValue), "4294967295"),
                (writer => writer.WriteNumberValue(ulong.MaxValue), "18446744073709551615"),
                (writer => writer.WriteFloat32Value(1.5F), "1.5"),
                (writer => writer.WriteFloat64Value(-1.25), "-1.25"),
                (writer => writer.WriteGuidValue(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef")), "\"01234567-89ab-cdef-0123-456789abcdef\""),
                (writer => writer.WriteBinaryValue(new byte[] { 0, 1, 254, 255 }), "\"AAH+/w==\""),
            };
            IJsonWriter binaryWriter = JsonWriter.Create(JsonSerializationFormat.Binary, writeOptions: JsonWriteOptions.EnableUInt64Values);
            binaryWriter.WriteArrayStart();
            foreach ((Action<IJsonWriter> write, string _) in values)
            {
                write(binaryWriter);
            }

            binaryWriter.WriteArrayEnd();
            ReadOnlyMemory<byte> binary = binaryWriter.GetResult();
            byte[] original = binary.ToArray();

            Assert.IsTrue(CosmosSerializationUtil.TryConvertBinaryToText(binary, out byte[] text));
            CollectionAssert.AreEqual(original, binary.ToArray(), "Normalization must not modify the supplied binary bytes.");
            using JsonDocument document = JsonDocument.Parse(text);
            Assert.AreEqual(values.Length, document.RootElement.GetArrayLength());
            for (int i = 0; i < values.Length; i++)
            {
                Assert.AreEqual(values[i].ExpectedJson, document.RootElement[i].GetRawText(), $"Scalar at index {i} must use its standard JSON representation.");
            }
        }

        [TestMethod]
        public void ConvertToStreamUsingJsonSerializationFormat_PreservesExtendedTextSemantics()
        {
            IJsonWriter binaryWriter = JsonWriter.Create(JsonSerializationFormat.Binary);
            binaryWriter.WriteInt16Value(7);
            using Stream converted = CosmosSerializationUtil.ConvertToStreamUsingJsonSerializationFormat(
                binaryWriter.GetResult(),
                JsonSerializationFormat.Text);
            using StreamReader reader = new StreamReader(converted);

            Assert.AreEqual("H7", reader.ReadToEnd());
        }

        [TestMethod]
        [DataRow("{\"value\":\"SGVsbG8gV29ybGQhSGVsbG8gV29ybGQ=\"}", (int)JsonWriteOptions.EnableBase64Strings)]
        [DataRow("[1000,1001,1002,1003,1004,1005,1006,1007]", (int)JsonWriteOptions.EnableNumberArrays)]
        [DataRow("{\"value\":18446744073709551615}", (int)JsonWriteOptions.EnableUInt64Values)]
        [DataRow("{\"base64\":\"SGVsbG8gV29ybGQhSGVsbG8gV29ybGQ=\",\"numbers\":[1000,1001,1002,1003,1004,1005,1006,1007],\"uint64\":18446744073709551615}",
            (int)(JsonWriteOptions.EnableBase64Strings | JsonWriteOptions.EnableNumberArrays | JsonWriteOptions.EnableUInt64Values))]
        public void ConvertToText_PreservesBinaryFeatureValues(string json, int writeOptions)
        {
            byte[] text = Encoding.UTF8.GetBytes(json);
            IJsonWriter binaryWriter = JsonWriter.Create(JsonSerializationFormat.Binary, (JsonWriteOptions)writeOptions);
            JsonReader.Create(text).WriteAll(binaryWriter);

            IJsonWriter legacyWriter = JsonWriter.Create(JsonSerializationFormat.Binary);
            JsonReader.Create(text).WriteAll(legacyWriter);
            CollectionAssert.AreNotEqual(legacyWriter.GetResult().ToArray(), binaryWriter.GetResult().ToArray());

            using Stream converted = CosmosSerializationUtil.ConvertToStreamUsingJsonSerializationFormat(
                binaryWriter.GetResult(),
                JsonSerializationFormat.Text);
            using StreamReader reader = new StreamReader(converted);
            Assert.AreEqual(json, reader.ReadToEnd());
        }

        [TestMethod]
        public void GetStringWithPropertyNamingPolicy_CamelCase()
        {
            // Arrange
            CosmosLinqSerializerOptions options = new() { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase };
            string propertyName = "TestProperty";

            // Act
            string result = CosmosSerializationUtil.GetStringWithPropertyNamingPolicy(options, propertyName);

            // Assert
            Assert.AreEqual("testProperty", result);
        }

        [TestMethod]
        public void GetStringWithPropertyNamingPolicy_Default()
        {
            // Arrange
            CosmosLinqSerializerOptions options = new() { PropertyNamingPolicy = CosmosPropertyNamingPolicy.Default };
            string propertyName = "TestProperty";

            // Act
            string result = CosmosSerializationUtil.GetStringWithPropertyNamingPolicy(options, propertyName);

            // Assert
            Assert.AreEqual("TestProperty", result);
        }

        [TestMethod]
        public void IsBinaryFormat_True()
        {
            // Arrange
            int firstByte = (int)JsonSerializationFormat.Binary;
            JsonSerializationFormat format = JsonSerializationFormat.Binary;

            // Act
            bool result = CosmosSerializerUtils.IsBinaryFormat(firstByte, format);

            // Assert
            Assert.IsTrue(result);
        }

        [TestMethod]
        public void IsBinaryFormat_False()
        {
            // Arrange
            int firstByte = (int)JsonSerializationFormat.Text;
            JsonSerializationFormat format = JsonSerializationFormat.Binary;

            // Act
            bool result = CosmosSerializerUtils.IsBinaryFormat(firstByte, format);

            // Assert
            Assert.IsFalse(result);
        }

        [TestMethod]
        public void IsTextFormat_True()
        {
            // Arrange
            int firstByte = (int)JsonSerializationFormat.Text;
            JsonSerializationFormat format = JsonSerializationFormat.Text;

            // Act
            bool result = CosmosSerializerUtils.IsTextFormat(firstByte, format);

            // Assert
            Assert.IsTrue(result);
        }

        [TestMethod]
        public void IsTextFormat_False()
        {
            // Arrange
            int firstByte = (int)JsonSerializationFormat.Binary;
            JsonSerializationFormat format = JsonSerializationFormat.Text;

            // Act
            bool result = CosmosSerializerUtils.IsTextFormat(firstByte, format);

            // Assert
            Assert.IsFalse(result);
        }

        [TestMethod]
        [DataRow("text", "binary", DisplayName = "Validate Text to Binary Conversation.")]
        [DataRow("binary", "text", DisplayName = "Validate Binary to Text Conversation.")]
        public async Task TrySerializeStreamToTargetFormat_Success(string expected, string target)
        {
            // Arrange
            JsonSerializationFormat expectedFormat = expected.Equals("text") ? JsonSerializationFormat.Text : JsonSerializationFormat.Binary;
            JsonSerializationFormat targetFormat = target.Equals("text") ? JsonSerializationFormat.Text : JsonSerializationFormat.Binary;
            string json = "{\"name\":\"test\"}";

            Stream inputStream = JsonSerializationFormat.Text.Equals(expectedFormat)
                ? CosmosSerializerUtils.ConvertInputToTextStream(json, Newtonsoft.Json.JsonSerializer.Create())
                : CosmosSerializerUtils.ConvertInputToBinaryStream(json, Newtonsoft.Json.JsonSerializer.Create());

            // Act
            CloneableStream cloneableStream = await StreamExtension.AsClonableStreamAsync(inputStream);
            Stream outputStream = CosmosSerializationUtil.TrySerializeStreamToTargetFormat(targetFormat, cloneableStream);

            // Assert
            Assert.IsNotNull(outputStream);
            Assert.IsTrue(CosmosSerializerUtils.CheckFirstBufferByte(outputStream, targetFormat, out byte[] binBytes));
            Assert.IsNotNull(binBytes);
            Assert.IsTrue(binBytes.Length > 0);
        }

        [TestMethod]
        public async Task TrySerializeStreamToTargetFormat_Failure()
        {
            // Arrange
            string json = "{\"name\":\"test\"}";
            Stream inputStream = CosmosSerializerUtils.ConvertInputToTextStream(json, Newtonsoft.Json.JsonSerializer.Create());
            JsonSerializationFormat targetFormat = JsonSerializationFormat.Text;

            // Act
            CloneableStream cloneableStream = await StreamExtension.AsClonableStreamAsync(inputStream);
            Stream outputStream = CosmosSerializationUtil.TrySerializeStreamToTargetFormat(targetFormat, cloneableStream);

            // Assert
            Assert.IsNotNull(outputStream);
            Assert.AreEqual(cloneableStream, outputStream);
        }
    }
}