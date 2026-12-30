//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using Microsoft.Azure.Documents;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Converters;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// Represents the embedding settings for the vector index.
    /// </summary>
    public class Embedding : IEquatable<Embedding>
    {
        // Keep track of explicitly assigned defaults (0 and Euclidean) as well as non-default values.
        private int? dimensions;
        private DistanceFunction? distanceFunction;
        private MultiVectorEmbedding multiVectorEmbedding;

        /// <summary>
        /// Gets or sets a string containing the path of the vector index.
        /// </summary>
        [JsonProperty(PropertyName = Constants.Properties.Path)]
        public string Path { get; set; }

        /// <summary>
        /// Gets or sets the <see cref="Cosmos.VectorDataType"/> representing the corresponding vector data type.
        /// </summary>
        [JsonProperty(PropertyName = "dataType")]
        [JsonConverter(typeof(StringEnumConverter))]
        public VectorDataType DataType { get; set; }

        /// <summary>
        /// Gets or sets the dimensions of a single vector. Omit for multi-vector embeddings.
        /// </summary>
        [JsonIgnore]
        public int Dimensions
        {
            get => this.dimensions.GetValueOrDefault();
            set
            {
                ValidateShape(this.MultiVectorEmbedding, hasSingleVectorSettings: true);
                this.dimensions = value;
            }
        }

        /// <summary>Gets or sets the distance function for a single vector. Omit for multi-vector embeddings.</summary>
        [JsonIgnore]
        public DistanceFunction DistanceFunction
        {
            get => this.distanceFunction.GetValueOrDefault();
            set
            {
                ValidateShape(this.MultiVectorEmbedding, hasSingleVectorSettings: true);
                this.distanceFunction = value;
            }
        }

        // Keep the public getters non-nullable. Older Json.NET versions only discover public
        // ShouldSerialize / Specified members, so use explicit wire properties instead.
        [JsonProperty("dimensions", NullValueHandling = NullValueHandling.Ignore)]
        private int? SerializedDimensions
        {
            get => this.MultiVectorEmbedding == null ? this.Dimensions : (int?)null;
            set => this.Dimensions = value.Value;
        }

        [JsonProperty("distanceFunction", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(StringEnumConverter))]
        private DistanceFunction? SerializedDistanceFunction
        {
            get => this.MultiVectorEmbedding == null ? this.DistanceFunction : (DistanceFunction?)null;
            set => this.DistanceFunction = value.Value;
        }

        /// <summary>
        /// Gets or sets the settings for an object with denseVector and multiVector children.
        /// Do not set the single-vector dimensions or distance function on the parent entry.
        /// </summary>
        [JsonProperty(PropertyName = "multiVectorEmbedding", NullValueHandling = NullValueHandling.Ignore)]
#if PREVIEW
        public
#else
        internal
#endif
        MultiVectorEmbedding MultiVectorEmbedding
        {
            get => this.multiVectorEmbedding;
            set
            {
                ValidateShape(value, this.dimensions.HasValue || this.distanceFunction.HasValue);
                this.multiVectorEmbedding = value;
            }
        }

        /// <summary>
        /// Gets or sets the optional <see cref="Cosmos.EmbeddingSource"/> describing the source
        /// document paths and embedding service that the Cosmos DB service should use to
        /// generate the vector value for this embedding.
        /// </summary>
        [JsonProperty(PropertyName = "embeddingSource", NullValueHandling = NullValueHandling.Ignore)]
#if PREVIEW
        public
#else
        internal
#endif
        EmbeddingSource EmbeddingSource { get; set; }

        /// <summary>
        /// This contains additional values for scenarios where the SDK is not aware of new fields. 
        /// This ensures that if resource is read and updated none of the fields will be lost in the process.
        /// </summary>
        [JsonExtensionData]
        internal IDictionary<string, JToken> AdditionalProperties { get; private set; }

        /// <summary>
        /// Ensures that the paths specified in the vector embedding policy are valid.
        /// </summary>
        public void ValidateEmbeddingPath()
        {
            if (string.IsNullOrEmpty(this.Path))
            {
                throw new ArgumentException("Argument {0} can't be null or empty.", nameof(this.Path));
            }

            if (this.Path[0] != '/')
            {
                throw new ArgumentException("The argument {0} is not a valid path.", this.Path);
            }
        }

        /// <inheritdoc/>
        public bool Equals(Embedding that)
        {
            if (that is null)
            {
                return false;
            }

            return this.Path.Equals(that.Path)
                && this.DataType.Equals(that.DataType)
                && this.Dimensions == that.Dimensions
                && this.DistanceFunction.Equals(that.DistanceFunction)
                && object.Equals(this.MultiVectorEmbedding, that.MultiVectorEmbedding)
                && object.Equals(this.EmbeddingSource, that.EmbeddingSource);
        }

        private static void ValidateShape(MultiVectorEmbedding settings, bool hasSingleVectorSettings)
        {
            if (settings != null && hasSingleVectorSettings)
            {
                throw new ArgumentException("A multi-vector embedding cannot specify dimensions or distanceFunction on the parent entry.");
            }
        }
    }
}
