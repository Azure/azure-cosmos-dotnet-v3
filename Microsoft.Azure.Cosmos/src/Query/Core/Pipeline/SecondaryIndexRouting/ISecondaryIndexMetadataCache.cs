//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Tracing;

    /// <summary>
    /// Caches normalized secondary index metadata by source collection resource identifier.
    /// </summary>
    internal interface ISecondaryIndexMetadataCache
    {
        /// <summary>
        /// Gets secondary index metadata cached by the source resource identifier. A cache miss uses the
        /// supplied source container properties. A changed GSI reference list or expired snapshot refreshes
        /// the source and referenced candidate metadata from the service.
        /// Expiration is evaluated lazily when the snapshot is read.
        /// </summary>
        /// <returns>The cached or newly discovered secondary index metadata.</returns>
        Task<IEnumerable<ISecondaryIndexMetadata>> GetSecondaryIndexMetadataAsync(
            ContainerProperties source,
            ITrace trace,
            CancellationToken cancellationToken);
    }
}
