//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.QueryPlan
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Query.Core.Monads;
    using Microsoft.Azure.Cosmos.Query.Core.Parser;
    using Microsoft.Azure.Cosmos.Query.Core.QueryClient;
    using Microsoft.Azure.Cosmos.SqlObjects;
    using Microsoft.Azure.Cosmos.Tracing;
    using OperationType = Documents.OperationType;
    using PartitionKeyDefinition = Documents.PartitionKeyDefinition;
    using ResourceType = Documents.ResourceType;

    internal static class QueryPlanRetriever
    {
        private static readonly QueryFeatures SupportedQueryFeatures =
            QueryFeatures.Aggregate
            | QueryFeatures.Distinct
            | QueryFeatures.GroupBy
            | QueryFeatures.MultipleOrderBy
            | QueryFeatures.MultipleAggregates
            | QueryFeatures.OffsetAndLimit
            | QueryFeatures.OrderBy
            | QueryFeatures.Top
            | QueryFeatures.NonValueAggregate
            | QueryFeatures.DCount
            | QueryFeatures.NonStreamingOrderBy
            | QueryFeatures.CountIf
            | QueryFeatures.HybridSearch
            | QueryFeatures.WeightedRankFusion
            | QueryFeatures.HybridSearchSkipOrderByRewrite
            | QueryFeatures.CombinedScore;

        private static readonly QueryFeatures SupportedQueryFeaturesWithHybridSearchQueryPlanOptimizationDisabled =
            SupportedQueryFeatures & (~QueryFeatures.HybridSearchSkipOrderByRewrite);

        private static readonly string SupportedQueryFeaturesString = SupportedQueryFeatures.ToString();

        private static readonly string SupportedQueryFeaturesWithHybridSearchQueryPlanOptimizationDisabledString =
            SupportedQueryFeaturesWithHybridSearchQueryPlanOptimizationDisabled.ToString();

        private static string GetSupportedQueryFeaturesString(bool isHybridSearchQueryPlanOptimizationDisabled)
        {
            return isHybridSearchQueryPlanOptimizationDisabled ?
                SupportedQueryFeaturesWithHybridSearchQueryPlanOptimizationDisabledString :
                SupportedQueryFeaturesString;
        }

        public static bool BypassQueryParsing()
        {
            return ConfigurationManager.ForceBypassQueryParsing() || QueryPlanInterop.Instance.BypassQueryParsing();
        }

        // The packaged native planner accepts only two to four VectorDistance operands (SC2050).
        // Don't redirect unrelated queries on the same container, UDFs, or matches in string literals.
        internal static bool RequiresMultiVectorGatewayPlan(VectorEmbeddingPolicy policy, SqlQuerySpec query)
        {
            if (policy == null || string.IsNullOrEmpty(query?.QueryText) ||
                query.QueryText.IndexOf(SqlFunctionCallScalarExpression.Names.VectorDistance, StringComparison.OrdinalIgnoreCase) < 0 ||
                !policy.Embeddings.Any(embedding => embedding?.MultiVectorEmbedding != null) ||
                !SqlQueryParser.TryParse(query.QueryText, out SqlQuery parsed) || parsed.OrderByClause == null)
            {
                return false;
            }

            foreach (SqlOrderByItem item in parsed.OrderByClause.OrderByItems)
            {
                if (item.Expression is SqlFunctionCallScalarExpression call && !call.IsUdf && call.Arguments.Length == 5 &&
                    string.Equals(call.Name.Value, SqlFunctionCallScalarExpression.Names.VectorDistance, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static async Task<PartitionedQueryExecutionInfo> GetQueryPlanWithServiceInteropAsync(
            CosmosQueryClient queryClient,
            SqlQuerySpec sqlQuerySpec,
            Documents.ResourceType resourceType,
            PartitionKeyDefinition partitionKeyDefinition,
            VectorEmbeddingPolicy vectorEmbeddingPolicy,
            bool hasLogicalPartitionKey,
            GeospatialType geospatialType,
            bool useSystemPrefix,
            bool isHybridSearchQueryPlanOptimizationDisabled,
            ITrace trace,
            CancellationToken cancellationToken = default)
        {
            if (queryClient == null)
            {
                throw new ArgumentNullException(nameof(queryClient));
            }

            if (sqlQuerySpec == null)
            {
                throw new ArgumentNullException(nameof(sqlQuerySpec));
            }

            if (partitionKeyDefinition == null)
            {
                throw new ArgumentNullException(nameof(partitionKeyDefinition));
            }

            cancellationToken.ThrowIfCancellationRequested();

            using (ITrace serviceInteropTrace = trace.StartChild("Service Interop Query Plan", TraceComponent.Query, TraceLevel.Info))
            {
                QueryPlanHandler queryPlanHandler = new QueryPlanHandler(queryClient);

                TryCatch<PartitionedQueryExecutionInfo> tryGetQueryPlan = await queryPlanHandler.TryGetQueryPlanAsync(
                    sqlQuerySpec,
                    resourceType,
                    partitionKeyDefinition,
                    vectorEmbeddingPolicy,
                    hasLogicalPartitionKey,
                    useSystemPrefix,
                    isHybridSearchQueryPlanOptimizationDisabled,
                    geospatialType,
                    cancellationToken);

                if (!tryGetQueryPlan.Succeeded)
                {
                    if (ExceptionToCosmosException.TryCreateFromException(tryGetQueryPlan.Exception, serviceInteropTrace, out CosmosException cosmosException))
                    {
                        throw cosmosException;
                    }
                    else
                    {
                        throw ExceptionWithStackTraceException.UnWrapMonadExcepion(tryGetQueryPlan.Exception, serviceInteropTrace);
                    }
                }

                return tryGetQueryPlan.Result;
            }
        }

        public static Task<PartitionedQueryExecutionInfo> GetQueryPlanThroughGatewayAsync(
            CosmosQueryContext queryContext,
            SqlQuerySpec sqlQuerySpec,
            string resourceLink,
            PartitionKey? partitionKey,
            bool isHybridSearchQueryPlanOptimizationDisabled,
            IReadOnlyList<string> excludeRegions,
            ITrace trace,
            CancellationToken cancellationToken = default,
            bool isMultiVectorPlan = false)
        {
            if (queryContext == null)
            {
                throw new ArgumentNullException(nameof(queryContext));
            }

            if (sqlQuerySpec == null)
            {
                throw new ArgumentNullException(nameof(sqlQuerySpec));
            }

            if (resourceLink == null)
            {
                throw new ArgumentNullException(nameof(resourceLink));
            }

            cancellationToken.ThrowIfCancellationRequested();

            using (ITrace gatewayQueryPlanTrace = trace.StartChild("Gateway QueryPlan", TraceComponent.Query, TraceLevel.Info))
            {
                if (isMultiVectorPlan)
                {
                    gatewayQueryPlanTrace.AddDatum("Multi-vector query", true);
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                            && Documents.ServiceInteropWrapper.Is64BitProcess)
                {
                    // It's Windows and x64, should have loaded the DLL
                    gatewayQueryPlanTrace.AddDatum("ServiceInterop unavailable", true);
                }
                
                return queryContext.ExecuteQueryPlanRequestAsync(
                    resourceLink,
                    ResourceType.Document,
                    OperationType.QueryPlan,
                    sqlQuerySpec,
                    partitionKey,
                    GetSupportedQueryFeaturesString(isHybridSearchQueryPlanOptimizationDisabled),
                    excludeRegions,
                    trace,
                    cancellationToken);
            }
        }
    }
}