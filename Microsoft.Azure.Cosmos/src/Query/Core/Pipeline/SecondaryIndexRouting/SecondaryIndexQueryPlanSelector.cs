//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.Query.Core.QueryPlan;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;

    internal static class SecondaryIndexQueryPlanSelector
    {
        public static Task<SecondaryIndexQueryPlan> SelectAsync(
            CosmosQueryClient queryClient,
            SqlQuerySpec sqlQuerySpec,
            ResourceType resourceType,
            IEnumerable<ISecondaryIndexMetadata> candidates,
            Microsoft.Azure.Cosmos.GeospatialType geospatialType,
            bool useSystemPrefix,
            bool isHybridSearchQueryPlanOptimizationDisabled,
            ITrace trace,
            CancellationToken cancellationToken)
        {
            if (queryClient == null)
            {
                throw new ArgumentNullException(nameof(queryClient));
            }

            if (sqlQuerySpec == null)
            {
                throw new ArgumentNullException(nameof(sqlQuerySpec));
            }

            if (candidates == null)
            {
                throw new ArgumentNullException(nameof(candidates));
            }

            IReadOnlyList<ISecondaryIndexMetadata> candidateList = candidates as IReadOnlyList<ISecondaryIndexMetadata>
                ?? candidates.ToList();
            if (candidateList.Count == 0 || queryClient.BypassQueryParsing())
            {
                return Task.FromResult<SecondaryIndexQueryPlan>(null);
            }

            return SelectAsync(
                candidateList,
                (candidate, token) => QueryPlanRetriever.GetQueryPlanWithServiceInteropAsync(
                    queryClient,
                    sqlQuerySpec,
                    resourceType,
                    candidate.PartitionKey,
                    vectorEmbeddingPolicy: null,
                    hasLogicalPartitionKey: false,
                    geospatialType,
                    useSystemPrefix,
                    isHybridSearchQueryPlanOptimizationDisabled,
                    trace,
                    token),
                cancellationToken);
        }

        internal static async Task<SecondaryIndexQueryPlan> SelectAsync(
            IEnumerable<ISecondaryIndexMetadata> candidates,
            Func<ISecondaryIndexMetadata, CancellationToken, Task<PartitionedQueryExecutionInfo>> queryPlanner,
            CancellationToken cancellationToken)
        {
            if (candidates == null)
            {
                throw new ArgumentNullException(nameof(candidates));
            }

            if (queryPlanner == null)
            {
                throw new ArgumentNullException(nameof(queryPlanner));
            }

            SecondaryIndexQueryPlan selected = null;
            foreach (ISecondaryIndexMetadata candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PartitionedQueryExecutionInfo queryPlan = await queryPlanner(candidate, cancellationToken);
                if (queryPlan.QueryRanges.Count != 1 || !queryPlan.QueryRanges[0].IsSingleValue)
                {
                    continue;
                }

                if (selected == null || string.CompareOrdinal(candidate.Rid, selected.Metadata.Rid) < 0)
                {
                    selected = new SecondaryIndexQueryPlan(candidate, queryPlan.QueryRanges[0]);
                }
            }

            return selected;
        }
    }
}