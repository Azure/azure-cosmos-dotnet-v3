//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Text.Json;
    using System.Text.Json.Nodes;

    internal static class CompatibilityMatrixStreamReadOracle
    {
        internal static void Validate(JsonElement document, JsonElement expected)
        {
            if (document.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("Decrypted JSON was not an object.");
            }

            foreach (JsonProperty property in expected.EnumerateObject())
            {
                if (!document.TryGetProperty(property.Name, out JsonElement actual) ||
                    actual.ValueKind != property.Value.ValueKind ||
                    !Matches(actual, property.Value))
                {
                    throw new InvalidOperationException($"Decrypted JSON did not preserve {property.Name}.");
                }
            }
        }

        private static bool Matches(JsonElement actual, JsonElement expected)
        {
            return expected.ValueKind == JsonValueKind.Number
                ? string.Equals(actual.GetRawText(), expected.GetRawText(), StringComparison.Ordinal)
                : JsonNode.DeepEquals(JsonNode.Parse(actual.GetRawText()), JsonNode.Parse(expected.GetRawText()));
        }
    }
}
#endif
