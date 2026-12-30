//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Generic;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Converters;
    using Newtonsoft.Json.Linq;

    /// <summary>Describes dense candidate retrieval and multi-vector scoring at one embedding path.</summary>
#if PREVIEW
    public
#else
    internal
#endif
    sealed class MultiVectorEmbedding : IEquatable<MultiVectorEmbedding>
    {
        /// <summary>Initializes the dimensions and metrics for both stages of vector search.</summary>
        /// <param name="denseVectorDimensions">Length of the denseVector array.</param>
        /// <param name="multiVectorDimensions">Length of each row of multiVector, not its row count.</param>
        /// <param name="denseVectorDistanceFunction">Metric used to retrieve candidates.</param>
        /// <param name="multiVectorDistanceFunction">Metric used for final scoring.</param>
        [JsonConstructor]
        public MultiVectorEmbedding(
            int denseVectorDimensions,
            int multiVectorDimensions,
            DistanceFunction denseVectorDistanceFunction,
            MultiVectorDistanceFunction multiVectorDistanceFunction)
        {
            if (denseVectorDimensions <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(denseVectorDimensions));
            }

            if (multiVectorDimensions <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(multiVectorDimensions));
            }

            if (denseVectorDistanceFunction != DistanceFunction.Cosine &&
                denseVectorDistanceFunction != DistanceFunction.DotProduct &&
                denseVectorDistanceFunction != DistanceFunction.Euclidean)
            {
                throw new ArgumentOutOfRangeException(nameof(denseVectorDistanceFunction));
            }

            if (multiVectorDistanceFunction != MultiVectorDistanceFunction.MaxSim)
            {
                throw new ArgumentOutOfRangeException(nameof(multiVectorDistanceFunction));
            }

            this.DenseVectorDimensions = denseVectorDimensions;
            this.MultiVectorDimensions = multiVectorDimensions;
            this.DenseVectorDistanceFunction = denseVectorDistanceFunction;
            this.MultiVectorDistanceFunction = multiVectorDistanceFunction;
        }

        /// <summary>Gets the length of denseVector.</summary>
        [JsonProperty("denseVectorDimensions", Required = Required.Always)]
        public int DenseVectorDimensions { get; }

        /// <summary>Gets the length of each row of multiVector.</summary>
        [JsonProperty("multiVectorDimensions", Required = Required.Always)]
        public int MultiVectorDimensions { get; }

        /// <summary>Gets the distance function for dense candidate retrieval.</summary>
        [JsonProperty("denseVectorDistanceFunction", Required = Required.Always)]
        [JsonConverter(typeof(StringEnumConverter))]
        public DistanceFunction DenseVectorDistanceFunction { get; }

        /// <summary>Gets the final multi-vector scoring function.</summary>
        [JsonProperty("multiVectorDistanceFunction", Required = Required.Always)]
        [JsonConverter(typeof(StringEnumConverter))]
        public MultiVectorDistanceFunction MultiVectorDistanceFunction { get; }

        [JsonExtensionData]
        internal IDictionary<string, JToken> AdditionalProperties { get; private set; }

        /// <inheritdoc/>
        public bool Equals(MultiVectorEmbedding other) => other != null
            && this.DenseVectorDimensions == other.DenseVectorDimensions
            && this.MultiVectorDimensions == other.MultiVectorDimensions
            && this.DenseVectorDistanceFunction == other.DenseVectorDistanceFunction
            && this.MultiVectorDistanceFunction == other.MultiVectorDistanceFunction;

        /// <inheritdoc/>
        public override bool Equals(object obj) => this.Equals(obj as MultiVectorEmbedding);

        /// <inheritdoc/>
        public override int GetHashCode() => (this.DenseVectorDimensions, this.MultiVectorDimensions,
            this.DenseVectorDistanceFunction, this.MultiVectorDistanceFunction).GetHashCode();
    }
}