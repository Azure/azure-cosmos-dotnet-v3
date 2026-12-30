// ------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
// ------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    /// <summary>
    /// Options that apply to an entire <see cref="DistributedReadTransaction"/>.
    /// </summary>
#if PREVIEW
    public
#else
    internal
#endif
    class DistributedReadTransactionRequestOptions : DistributedTransactionRequestOptions
    {
        /// <summary>
        /// Gets or sets whether missing items are allowed in a distributed read transaction.
        /// The default is <see langword="false"/>.
        /// </summary>
        /// <remarks>
        /// When <see langword="true"/>, the response for a missing item has HTTP status 204 (No Content)
        /// instead of HTTP 404 (Not Found), so missing items do not fail the transaction.
        /// </remarks>
        public bool IfExists { get; set; }
    }
}
