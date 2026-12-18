//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Query.Core.Pipeline.SecondaryIndexRouting
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Query.Core.Parser;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.SqlObjects;
    using Microsoft.Azure.Cosmos.Tracing;
    using HttpConstants = Microsoft.Azure.Documents.HttpConstants;
    using PartitionKeyDefinition = Microsoft.Azure.Documents.PartitionKeyDefinition;
    using TraceLevel = Microsoft.Azure.Cosmos.Tracing.TraceLevel;

    /// <summary>
    /// Discovers secondary indexes from collection secondaryIndexesMetadata and normalizes them to
    /// the provider-neutral query-routing contract.
    /// </summary>
    internal sealed class SecondaryIndexMetadataProvider : ISecondaryIndexMetadataProvider
    {
        private readonly DocumentClient documentClient;

        internal SecondaryIndexMetadataProvider(DocumentClient documentClient)
        {
            this.documentClient = documentClient ?? throw new ArgumentNullException(nameof(documentClient));
        }

        public async Task<IEnumerable<ISecondaryIndexMetadata>> GetSecondaryIndexMetadataAsync(
            ContainerProperties source,
            ITrace trace,
            CancellationToken cancellationToken)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            if (source.ResourceId == null)
            {
                throw new ArgumentException("The source container must have a resource identifier.", nameof(source));
            }

            using ITrace discoveryTrace = trace.StartChild("SecondaryIndexDiscovery", TraceComponent.Query, TraceLevel.Info);

            ClientCollectionCache collectionCache = await this.documentClient.GetCollectionCacheAsync(discoveryTrace);
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<MaterializedViewProperties> mvReferences = source.MaterializedViews;

            List<ISecondaryIndexMetadata> secondaryIndexesMetadata = new ();
            HashSet<string> discoveredRids = new (StringComparer.Ordinal);
            foreach (MaterializedViewProperties mvReference in mvReferences)
            {
                if (!discoveredRids.Add(mvReference.ResourceId))
                {
                    continue;
                }

                ContainerProperties candidate = await collectionCache.ResolveByRidAsync(
                    HttpConstants.Versions.CurrentVersion,
                    mvReference.ResourceId,
                    discoveryTrace,
                    clientSideRequestStatistics: null,
                    cancellationToken);
                if (TryCreateMetadata(candidate, source, out SecondaryIndexMetadata secondaryIndexMetadata))
                {
                    secondaryIndexesMetadata.Add(secondaryIndexMetadata);
                }
            }

            discoveryTrace.AddDatum("SecondaryIndexDiscovery.CandidateCount", secondaryIndexesMetadata.Count);
            return secondaryIndexesMetadata;
        }

        private static bool IsMaterializedViewForSource(
            ContainerProperties candidate,
            ContainerProperties source)
        {
            if (candidate == null || source == null)
            {
                return false;
            }

            MaterializedViewDefinition definition = candidate.MaterializedViewDefinition;
            return definition != null
                && string.Equals(definition.SourceContainerResourceId, source.ResourceId, StringComparison.Ordinal)
                && string.Equals(definition.SourceContainerId, source.Id, StringComparison.Ordinal);
        }

        // Query parsing logic is temporary and not exhaustive. This is intended to cover MVP scenarios, which intentionally limits possible defintion queries.
        private static bool TryGetIncludedProperties(
            string definition,
            out IReadOnlyDictionary<string, PropertyPath> includedProperties,
            out bool hasAliases,
            out int projectedItemCount)
        {
            includedProperties = null;
            hasAliases = false;
            projectedItemCount = 0;
            if (definition == null)
            {
                throw new ArgumentNullException(nameof(definition));
            }

            if (!SqlQueryParser.TryParse(definition, out SqlQuery query)
                || query.WhereClause != null
                || !TryGetRootCollectionIdentifier(query.FromClause, out string rootCollectionIdentifier))
            {
                return false;
            }

            Dictionary<string, PropertyPath> projections = new (StringComparer.Ordinal);
            switch (query.SelectClause.SelectSpec)
            {
                case SqlSelectListSpec selectList:
                    projectedItemCount = selectList.Items.Length;
                    foreach (SqlSelectItem item in selectList.Items)
                    {
                        if (!TryGetSourcePathSegments(
                            item.Expression,
                            rootCollectionIdentifier,
                            out IReadOnlyList<string> sourcePathSegments))
                        {
                            return false;
                        }

                        PropertyPath sourcePath = new PropertyPath(sourcePathSegments);
                        string projectedProperty = item.Alias?.Value ?? sourcePathSegments[sourcePathSegments.Count - 1];
                        if (projectedProperty == null)
                        {
                            return false;
                        }

                        if (projections.TryGetValue(projectedProperty, out PropertyPath existingPath) && !existingPath.Equals(sourcePath))
                        {
                            return false;
                        }

                        hasAliases |= item.Alias != null;
                        projections[projectedProperty] = sourcePath;
                    }

                    break;

                default:
                    return false;
            }

            if (projections.Count == 0)
            {
                return false;
            }

            includedProperties = projections;
            return true;
        }

        private static bool TryCreateMetadata(
            ContainerProperties candidate,
            ContainerProperties source,
            out SecondaryIndexMetadata metadata)
        {
            metadata = null;
            if (!IsMaterializedViewForSource(candidate, source)
                || candidate.Id == null
                || candidate.ResourceId == null
                || source.PartitionKey == null
                || candidate.PartitionKey == null
                || candidate.IndexingPolicy == null)
            {
                return false;
            }

            MaterializedViewDefinition definition = candidate.MaterializedViewDefinition;
            if (!TryGetPartitionKeyPath(source.PartitionKey, requireFlattenedPath: false, out PropertyPath sourcePartitionKeyPath, out _)
                || !TryGetPartitionKeyPath(candidate.PartitionKey, requireFlattenedPath: true, out _, out string candidatePartitionKeyProperty)
                || !IsScalarPathIndexed(candidate.IndexingPolicy, candidate.PartitionKey.Paths[0])
                || !TryGetIncludedProperties(
                    definition.Definition,
                    out IReadOnlyDictionary<string, PropertyPath> includedProperties,
                    out bool hasAliases,
                    out int projectedItemCount)
                || hasAliases
                || projectedItemCount != 2
                || !HasRequiredProjections(includedProperties, sourcePartitionKeyPath, candidatePartitionKeyProperty))
            {
                return false;
            }

            metadata = new SecondaryIndexMetadata(
                candidate.Id,
                candidate.ResourceId,
                source.ResourceId,
                candidate.PartitionKey,
                candidate.IndexingPolicy,
                includedProperties,
                ConsistencyLevel.Eventual); // MV secondaryIndexesMetadata does not expose consistency level. Current MV-backed indexes are Eventual.
            return true;
        }

        private static bool HasRequiredProjections(
            IReadOnlyDictionary<string, PropertyPath> includedProperties,
            PropertyPath sourcePartitionKeyPath,
            string candidatePartitionKeyProperty)
        {
            if (includedProperties.Count != 2)
            {
                return false;
            }

            string sourcePartitionKeyProjection = null;
            foreach (KeyValuePair<string, PropertyPath> projection in includedProperties)
            {
                if (projection.Value.Equals(sourcePartitionKeyPath))
                {
                    if (sourcePartitionKeyProjection != null)
                    {
                        return false;
                    }

                    sourcePartitionKeyProjection = projection.Key;
                }
            }

            return sourcePartitionKeyProjection != null
                && !string.Equals(sourcePartitionKeyProjection, candidatePartitionKeyProperty, StringComparison.Ordinal)
                && includedProperties.ContainsKey(candidatePartitionKeyProperty);
        }

        private static bool IsScalarPathIndexed(
            IndexingPolicy indexingPolicy,
            string partitionKeyPath)
        {
            if (!indexingPolicy.Automatic
                || indexingPolicy.IndexingMode != IndexingMode.Consistent
                || !TryGetPathParts(partitionKeyPath, out IReadOnlyList<string> partitionKeyPathParts))
            {
                return false;
            }

            List<string> scalarPathParts = new List<string>(partitionKeyPathParts)
            {
                "?",
            };

            int includedSpecificity = -1;
            foreach (IncludedPath includedPath in indexingPolicy.IncludedPaths)
            {
                if (TryGetPathParts(includedPath.Path, out IReadOnlyList<string> indexPathParts)
                    && TryGetMatchingPathSpecificity(indexPathParts, scalarPathParts, out int specificity))
                {
                    includedSpecificity = Math.Max(includedSpecificity, specificity);
                }
            }

            int excludedSpecificity = -1;
            foreach (ExcludedPath excludedPath in indexingPolicy.ExcludedPaths)
            {
                if (TryGetPathParts(excludedPath.Path, out IReadOnlyList<string> indexPathParts)
                    && TryGetMatchingPathSpecificity(indexPathParts, scalarPathParts, out int specificity))
                {
                    excludedSpecificity = Math.Max(excludedSpecificity, specificity);
                }
            }

            return includedSpecificity >= 0 && includedSpecificity > excludedSpecificity;
        }

        private static bool TryGetMatchingPathSpecificity(
            IReadOnlyList<string> indexPathParts,
            IReadOnlyList<string> scalarPathParts,
            out int specificity)
        {
            specificity = 0;
            for (int index = 0; index < indexPathParts.Count; index++)
            {
                string indexPathPart = indexPathParts[index];
                bool isLastIndexPart = index == indexPathParts.Count - 1;
                if (string.Equals(indexPathPart, "*", StringComparison.Ordinal))
                {
                    return isLastIndexPart;
                }

                if (string.Equals(indexPathPart, "?", StringComparison.Ordinal))
                {
                    specificity++;
                    return isLastIndexPart
                        && index == scalarPathParts.Count - 1
                        && string.Equals(scalarPathParts[index], "?", StringComparison.Ordinal);
                }

                if (index >= scalarPathParts.Count
                    || !string.Equals(indexPathPart, scalarPathParts[index], StringComparison.Ordinal))
                {
                    return false;
                }

                specificity++;
            }

            return indexPathParts.Count == scalarPathParts.Count;
        }

        private static bool TryGetPartitionKeyPath(
            PartitionKeyDefinition partitionKey,
            bool requireFlattenedPath,
            out PropertyPath propertyPath,
            out string flattenedProperty)
        {
            propertyPath = null;
            flattenedProperty = null;
            if (partitionKey.Kind != Microsoft.Azure.Documents.PartitionKind.Hash
                || partitionKey.Paths == null
                || partitionKey.Paths.Count != 1
                || !TryGetPathParts(partitionKey.Paths[0], out IReadOnlyList<string> pathParts)
                || pathParts.Count == 0
                || (requireFlattenedPath && pathParts.Count != 1))
            {
                return false;
            }

            propertyPath = new PropertyPath(pathParts);
            flattenedProperty = pathParts[pathParts.Count - 1];
            return true;
        }

        private static bool TryGetPathParts(
            string path,
            out IReadOnlyList<string> pathParts)
        {
            pathParts = null;
            if (path == null)
            {
                return false;
            }

            try
            {
                pathParts = PathParser.GetPathParts(path);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static bool TryGetRootCollectionIdentifier(
            SqlFromClause fromClause,
            out string rootCollectionIdentifier)
        {
            rootCollectionIdentifier = null;
            if (fromClause?.Expression is not SqlAliasedCollectionExpression aliasedCollection
                || aliasedCollection.Collection is not SqlInputPathCollection inputPathCollection
                || inputPathCollection.RelativePath != null)
            {
                return false;
            }

            rootCollectionIdentifier = aliasedCollection.Alias?.Value ?? inputPathCollection.Input.Value;
            return !string.IsNullOrEmpty(rootCollectionIdentifier);
        }

        private static bool TryGetSourcePathSegments(
            SqlScalarExpression expression,
            string rootCollectionIdentifier,
            out IReadOnlyList<string> sourcePathSegments)
        {
            List<string> segments = new List<string>();
            while (expression != null)
            {
                switch (expression)
                {
                    case SqlPropertyRefScalarExpression propertyReference:
                        segments.Add(propertyReference.Identifier.Value);
                        expression = propertyReference.Member;
                        break;

                    case SqlMemberIndexerScalarExpression memberIndexer
                        when memberIndexer.Indexer is SqlLiteralScalarExpression literalExpression
                            && literalExpression.Literal is SqlStringLiteral stringLiteral:
                        segments.Add(stringLiteral.Value);
                        expression = memberIndexer.Member;
                        break;

                    default:
                        sourcePathSegments = null;
                        return false;
                }
            }

            if (segments.Count < 2)
            {
                sourcePathSegments = null;
                return false;
            }

            if (!string.Equals(segments[segments.Count - 1], rootCollectionIdentifier, StringComparison.Ordinal))
            {
                sourcePathSegments = null;
                return false;
            }

            segments.RemoveAt(segments.Count - 1);
            segments.Reverse();
            sourcePathSegments = segments;
            return true;
        }
    }
}