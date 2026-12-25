//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------
namespace Microsoft.Azure.Cosmos
{
    using System.Collections.Generic;
    using Microsoft.Azure.Documents;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Converters;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// DOM for a vector index path. A vector index path is used in a vector index.
    /// </summary>
    /// <example>
    /// <![CDATA[
    /// "indexingPolicy": {
    ///     "includedPaths": [
    ///         {
    ///             "path": "/*"
    ///         }
    ///     ],
    ///     "excludedPaths": [
    ///         {
    ///             "path": "/embeddings/vector/*"
    ///         }
    ///     ],
    ///     "vectorIndexes": [
    ///         {
    ///             "path": "/vector1",
    ///             "type": "flat"
    ///         },
    ///         {
    ///             "path": "/vector2",
    ///             "type": "quantizedFlat",
    ///             "quantizationByteSize": 3,
    ///             "vectorIndexShardKey": ["/ZipCode"]
    ///         },
    ///         {
    ///             "path": "/embeddings/vector",
    ///             "type": "DiskANN",
    ///             "quantizerType": "product",  // or "spherical"
    ///             "quantizationByteSize": 2,
    ///             "indexingSearchListSize": 100,
    ///             "vectorIndexShardKey": ["/Country"]
    ///         }
    ///     ]
    /// }
    /// ]]>
    /// </example>
    public sealed class VectorIndexPath
    {
        [JsonProperty(PropertyName = "indexingSearchListSize", NullValueHandling = NullValueHandling.Ignore)]
        private int? indexingSearchListSizeInternal;

        [JsonProperty(PropertyName = "quantizationByteSize", NullValueHandling = NullValueHandling.Ignore)]
        private int? quantizationByteSizeInternal;

        /// <summary>
        /// Gets or sets the full path in a document used for vector indexing.
        /// </summary>
        [JsonProperty(PropertyName = Constants.Properties.Path)]
        public string Path { get; set; }

        /// <summary>
        /// Gets or sets the <see cref="VectorIndexType"/> for the vector index path.
        /// </summary>
        [JsonProperty(PropertyName = "type")]
        [JsonConverter(typeof(StringEnumConverter))]
        public VectorIndexType Type { get; set; }

        /// <summary>
        /// Gets or sets the quantizer type for the vector index path. This is only applicable for the quantizedFlat and diskann vector index types.
        /// Allowed values are "product" and "spherical".
        /// </summary>
        [JsonProperty(PropertyName = Constants.Properties.QuantizerType, NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(StringEnumConverter))]
        public QuantizerType? QuantizerType
        { get; set; }

        /// <summary>
        /// Gets or sets the quantization byte size for the vector index path. This is only applicable for the quantizedFlat and diskann vector index types.
        /// The allowed range for this parameter is between 1 and min(dimensions, 512). 
        /// e.g. if dimensions is 256, then allowed range for QuantizationByteSize is between 1 and 256 if dimensions is 1024, 
        /// then allowed range for QuantizationByteSize is between 1 and 512
        /// </summary>
        [JsonIgnore]
#if PREVIEW
        public
#else
        internal
#endif
        int QuantizationByteSize
        {
            get => this.quantizationByteSizeInternal == null ? 0 : this.quantizationByteSizeInternal.Value;
            set => this.quantizationByteSizeInternal = value == 0 ? (int?)null : value;
        }

        /// <summary>
        /// Gets or sets the indexing search list size for the vector index path. This is only applicable for the diskann vector index type.
        /// The allowed range for this parameter is between 25 and 500.
        /// </summary>
        [JsonIgnore]
        public int IndexingSearchListSize
        {
            get => this.indexingSearchListSizeInternal == null ? 0 : this.indexingSearchListSizeInternal.Value;
            set => this.indexingSearchListSizeInternal = value == 0 ? (int?)null : value;
        }

        /// <summary>
        /// Gets or sets the vector index shard key for the vector index path. This is only applicable for the quantizedFlat and diskann vector index types.
        /// </summary>
        [JsonProperty(PropertyName = "vectorIndexShardKey", NullValueHandling = NullValueHandling.Ignore)]
        public string[] VectorIndexShardKey { get; set; }

        /// <summary>
        /// This contains additional values for scenarios where the SDK is not aware of new fields. 
        /// This ensures that if resource is read and updated none of the fields will be lost in the process.
        /// </summary>
        [JsonExtensionData]
        internal IDictionary<string, JToken> AdditionalProperties { get; private set; }
    }
}