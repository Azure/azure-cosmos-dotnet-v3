//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting
{
    using System;
    using Microsoft.Azure.Documents.Routing;

    internal sealed class SecondaryIndexQueryPlan
    {
        public SecondaryIndexQueryPlan(
            ISecondaryIndexMetadata metadata,
            Range<string> queryRange)
        {
            this.Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
            this.QueryRange = queryRange ?? throw new ArgumentNullException(nameof(queryRange));
        }

        public ISecondaryIndexMetadata Metadata { get; }

        public Range<string> QueryRange { get; }
    }
}