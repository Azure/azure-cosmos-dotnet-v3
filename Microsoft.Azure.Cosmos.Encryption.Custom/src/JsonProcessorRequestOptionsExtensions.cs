//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Microsoft.Azure.Cosmos;

    /// <summary>
    /// Provides extension methods for <see cref="RequestOptions"/> to configure JSON processor selection for encryption operations.
    /// Centralizes handling of the JsonProcessor override communicated via <see cref="RequestOptions.Properties"/>.
    /// </summary>
    internal static class JsonProcessorRequestOptionsExtensions
    {
        /// <summary>
        /// The property bag key used to store the JsonProcessor override in RequestOptions.Properties.
        /// </summary>
        internal const string JsonProcessorPropertyBagKey = "encryption-json-processor";

        /// <summary>
        /// Attempts to read a JsonProcessor override from the RequestOptions.Properties dictionary.
        /// Supports both JsonProcessor enum values and string representations (case-insensitive).
        /// </summary>
        /// <param name="requestOptions">The request options to read from.</param>
        /// <param name="jsonProcessor">When this method returns, contains the JsonProcessor value if found; otherwise, JsonProcessor.Newtonsoft.</param>
        /// <returns><c>true</c> if a valid JsonProcessor override was found; otherwise, <c>false</c>.</returns>
        internal static bool TryReadJsonProcessorOverride(this RequestOptions requestOptions, out JsonProcessor jsonProcessor)
        {
            jsonProcessor = JsonProcessor.Newtonsoft;
            if (requestOptions?.Properties != null &&
                requestOptions.Properties.TryGetValue(JsonProcessorPropertyBagKey, out object value) && value != null)
            {
                if (value is JsonProcessor enumVal)
                {
                    jsonProcessor = enumVal;
                    return true;
                }
                else if (value is string s && Enum.TryParse(s, true, out JsonProcessor parsed))
                {
                    jsonProcessor = parsed;
                    return true;
                }
            }

            return false;
        }

        internal static JsonProcessor GetJsonProcessor(this RequestOptions requestOptions, JsonProcessor defaultJsonProcessor = JsonProcessor.Newtonsoft)
        {
            if (requestOptions.TryReadJsonProcessorOverride(out JsonProcessor jsonProcessor))
            {
                return jsonProcessor;
            }

            return defaultJsonProcessor;
        }

        internal static TRequestOptions StripJsonProcessorSelector<TRequestOptions>(this TRequestOptions requestOptions)
            where TRequestOptions : RequestOptions
        {
            IReadOnlyDictionary<string, object> properties = requestOptions?.Properties;
            if (properties == null || !properties.ContainsKey(JsonProcessorPropertyBagKey))
            {
                return requestOptions;
            }

            Dictionary<string, object> forwardedProperties = properties.ToDictionary(
                property => property.Key,
                property => property.Value,
                properties is Dictionary<string, object> dictionary ? dictionary.Comparer : StringComparer.Ordinal);
            if (!forwardedProperties.Remove(JsonProcessorPropertyBagKey))
            {
                // A read-only property bag can use case-insensitive lookup without exposing its comparer.
                string selectorKey = properties.Keys.FirstOrDefault(key => string.Equals(key, JsonProcessorPropertyBagKey, StringComparison.OrdinalIgnoreCase));
                if (selectorKey == null)
                {
                    return requestOptions;
                }

                forwardedProperties.Remove(selectorKey);
            }

            TRequestOptions forwardedOptions = (TRequestOptions)requestOptions.ShallowCopy();
            forwardedOptions.Properties = forwardedProperties.Count == 0 ? null : forwardedProperties;
            return forwardedOptions;
        }
    }
}
