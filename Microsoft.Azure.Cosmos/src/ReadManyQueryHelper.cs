//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.CosmosElements;
    using Microsoft.Azure.Cosmos.Diagnostics;
    using Microsoft.Azure.Cosmos.Query.Core;
    using Microsoft.Azure.Cosmos.Routing;
    using Microsoft.Azure.Cosmos.Serializer;
    using Microsoft.Azure.Cosmos.Tracing;
    using Microsoft.Azure.Documents;

    internal sealed class ReadManyQueryHelper : ReadManyHelper
    {
        private readonly List<string> partitionKeySelectors;
        private readonly PartitionKeyDefinition partitionKeyDefinition;
        private readonly int maxConcurrency = Environment.ProcessorCount * 10;
        private readonly int maxItemsPerQuery = 1000;
        private readonly ContainerCore container;
        private readonly CosmosClientContext clientContext;

        public ReadManyQueryHelper(PartitionKeyDefinition partitionKeyDefinition,
                                   ContainerCore container)
        {
            this.partitionKeyDefinition = partitionKeyDefinition;
            this.partitionKeySelectors = this.CreatePkSelectors(partitionKeyDefinition);
            this.container = container;
            this.clientContext = container.ClientContext;
        }

        public override async Task<ResponseMessage> ExecuteReadManyRequestAsync(IReadOnlyList<(string, PartitionKey)> items,
                                                                                ReadManyRequestOptions readManyRequestOptions,
                                                                                ITrace trace,
                                                                                CancellationToken cancellationToken)
        {
            IDictionary<PartitionKeyRange, List<(string, PartitionKey)>> partitionKeyRangeItemMap;
            string resourceId;
            try
            {
                resourceId = await this.container.GetCachedRIDAsync(cancellationToken);
                partitionKeyRangeItemMap = await this.CreatePartitionKeyRangeItemListMapAsync(items, trace, cancellationToken);
            }
            catch (CosmosException ex)
            {
                return ex.ToCosmosResponseMessage(request: null);
            }

            List<ResponseMessage>[] queryResponses = await this.ReadManyTaskHelperAsync(partitionKeyRangeItemMap,
                                                                                readManyRequestOptions,
                                                                                trace,
                                                                                cancellationToken);

            return this.CombineStreamsFromQueryResponses(queryResponses, resourceId, trace); // also disposes the response messages
        }

        public override async Task<FeedResponse<T>> ExecuteReadManyRequestAsync<T>(IReadOnlyList<(string, PartitionKey)> items,
                                                                            ReadManyRequestOptions readManyRequestOptions,
                                                                            ITrace trace,
                                                                            CancellationToken cancellationToken)
        {
            IDictionary<PartitionKeyRange, List<(string, PartitionKey)>> partitionKeyRangeItemMap =
                                await this.CreatePartitionKeyRangeItemListMapAsync(items, trace, cancellationToken);

            List<ResponseMessage>[] queryResponses = await this.ReadManyTaskHelperAsync(partitionKeyRangeItemMap,
                                                                readManyRequestOptions,
                                                                trace,
                                                                cancellationToken);

            return this.CombineFeedResponseFromQueryResponses<T>(queryResponses, trace);
        }

        internal async Task<List<ResponseMessage>[]> ReadManyTaskHelperAsync(IDictionary<PartitionKeyRange, List<(string, PartitionKey)>> partitionKeyRangeItemMap,
                                  ReadManyRequestOptions readManyRequestOptions,
                                  ITrace trace,
                                  CancellationToken cancellationToken)
        {
            using CancellationTokenSource batchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using SemaphoreSlim semaphore = new SemaphoreSlim(this.maxConcurrency, this.maxConcurrency);
            List<Task<List<ResponseMessage>>> tasks = new List<Task<List<ResponseMessage>>>();
            List<ResponseMessage> failure = null;

            foreach (KeyValuePair<PartitionKeyRange, List<(string, PartitionKey)>> entry in partitionKeyRangeItemMap)
            {
                if (batchCancellation.IsCancellationRequested)
                {
                    break;
                }

                // A single tuple in a physical partition can use a cheaper point read.
                bool isPointRead = entry.Value.Count == 1;
                for (int startIndex = 0; startIndex < entry.Value.Count; startIndex += this.maxItemsPerQuery)
                {
                    // Always drain the started tasks before disposing their semaphore and token source.
                    await semaphore.WaitAsync();
                    if (batchCancellation.IsCancellationRequested)
                    {
                        semaphore.Release();
                        break;
                    }

                    ITrace childTrace = trace.StartChild(
                        isPointRead ? "Point read for a partitionkeyrange" : "Execute query for a partitionkeyrange",
                        TraceComponent.Query,
                        TraceLevel.Info);
                    int indexCopy = startIndex;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            batchCancellation.Token.ThrowIfCancellationRequested();
                            List<ResponseMessage> responses;
                            if (isPointRead)
                            {
                                (string itemId, PartitionKey itemPartitionKey) = entry.Value[0];
                                responses = await this.GeneratePointReadResponseForPartitionAsync(
                                    itemId, itemPartitionKey, readManyRequestOptions, childTrace, batchCancellation.Token);
                            }
                            else
                            {
                                QueryDefinition queryDefinition = this.partitionKeySelectors.Count == 1 && this.partitionKeySelectors[0] == "[\"id\"]"
                                    ? this.CreateReadManyQueryDefinitionForId(entry.Value, indexCopy)
                                    : this.CreateReadManyQueryDefinitionForOther(entry.Value, indexCopy);
                                responses = await this.GenerateStreamResponsesForPartitionAsync(
                                    queryDefinition, entry.Key, readManyRequestOptions, childTrace, batchCancellation.Token);
                            }

                            // Both paths return only the failed response on error. Publish it before
                            // signaling siblings so their cancellation cannot mask the original failure.
                            if (responses.Count == 1 && !responses[0].IsSuccessStatusCode &&
                                Interlocked.CompareExchange(ref failure, responses, null) == null)
                            {
                                batchCancellation.Cancel();
                            }

                            return responses;
                        }
                        catch (OperationCanceledException) when (batchCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }
                        catch
                        {
                            batchCancellation.Cancel();
                            throw;
                        }
                        finally
                        {
                            semaphore.Release();
                            childTrace.Dispose();
                        }
                    }));
                }
            }

            List<ResponseMessage>[] results;
            Task<List<ResponseMessage>[]> allTasks = Task.WhenAll(tasks);
            try
            {
                results = await allTasks;
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception exception)
            {
                foreach (Task<List<ResponseMessage>> task in tasks)
                {
                    if (task.Status == TaskStatus.RanToCompletion && task.Result != null)
                    {
                        DisposePages(task.Result);
                    }
                }

                if (allTasks.IsCanceled && cancellationToken.IsCancellationRequested &&
                    exception is OperationCanceledException canceled && canceled.CancellationToken != cancellationToken)
                {
                    throw new CosmosOperationCanceledException(canceled, trace, cancellationToken);
                }

                throw;
            }

            if (failure == null)
            {
                return results;
            }

            foreach (List<ResponseMessage> pages in results)
            {
                if (pages != null && pages != failure)
                {
                    DisposePages(pages);
                }
            }

            return new[] { failure };
        }

        private async Task<IDictionary<PartitionKeyRange, List<(string, PartitionKey)>>> CreatePartitionKeyRangeItemListMapAsync(
            IReadOnlyList<(string, PartitionKey)> items,
            ITrace trace,
            CancellationToken cancellationToken = default)
        {
            CollectionRoutingMap collectionRoutingMap = await this.container.GetRoutingMapAsync(cancellationToken);

            IDictionary<PartitionKeyRange, List<(string, PartitionKey)>> partitionKeyRangeItemMap = new
                Dictionary<PartitionKeyRange, List<(string, PartitionKey)>>();

            foreach ((string id, PartitionKey pk) in items)
            {
                (PartitionKey? partitionKey, _) = await this.container.EnsureIdGetsAppendedToPartitionKeyIfNeededAsync(pk, id, null, cancellationToken);
                (string id, PartitionKey pk) item = (id, partitionKey ?? pk);

                Documents.Routing.PartitionKeyInternal partitionKeyInternal = 
                            await this.GetPartitionKeyInternalAsync(item.pk, trace, cancellationToken);
                string effectivePartitionKeyValue = partitionKeyInternal.GetEffectivePartitionKeyString(this.partitionKeyDefinition);
                PartitionKeyRange partitionKeyRange = collectionRoutingMap.GetRangeByEffectivePartitionKey(effectivePartitionKeyValue);
                if (partitionKeyRangeItemMap.TryGetValue(partitionKeyRange, out List<(string, PartitionKey)> itemList))
                {
                    itemList.Add(item);
                }
                else
                {
                    List<(string, PartitionKey)> newList = new List<(string, PartitionKey)> { item };
                    partitionKeyRangeItemMap[partitionKeyRange] = newList;
                }
            }

            return partitionKeyRangeItemMap;
        }

        private ResponseMessage CombineStreamsFromQueryResponses(List<ResponseMessage>[] queryResponses,
                                                                 string collectionRid,
                                                                 ITrace trace)
        {
            List<CosmosElement> cosmosElements = new List<CosmosElement>();
            double requestCharge = 0;
            foreach (List<ResponseMessage> responseMessagesForSinglePartition in queryResponses)
            {
                if (responseMessagesForSinglePartition == null)
                {
                    continue;
                }

                foreach (ResponseMessage responseMessage in responseMessagesForSinglePartition)
                {
                    using (responseMessage)
                    {
                        if (!responseMessage.IsSuccessStatusCode)
                        {
                            return new ResponseMessage(
                                responseMessage.StatusCode,
                                requestMessage: null,
                                responseMessage.Headers,
                                responseMessage.CosmosException,
                                trace);
                        }

                        if (responseMessage is QueryResponse queryResponse)
                        {
                            cosmosElements.AddRange(queryResponse.CosmosElements);
                            requestCharge += queryResponse.Headers.RequestCharge;
                        }
                        else
                        {
                            throw new InvalidOperationException("Read Many is being used with Query");
                        }
                    }
                }
            }

            ResponseMessage combinedResponseMessage = new ResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = CosmosElementSerializer.ToStream(collectionRid, cosmosElements, ResourceType.Document),
                Trace = trace
            };
            combinedResponseMessage.Headers.RequestCharge = requestCharge;
            return combinedResponseMessage;
        }

        private FeedResponse<T> CombineFeedResponseFromQueryResponses<T>(List<ResponseMessage>[] queryResponses,
                                                                         ITrace trace)
        {
            int count = 0;
            double requestCharge = 0;

            List<FeedResponse<T>> typedResponses = new List<FeedResponse<T>>();
            foreach (List<ResponseMessage> responseMessages in queryResponses)
            {
                if (responseMessages == null)
                {
                    continue;
                }

                foreach (ResponseMessage responseMessage in responseMessages)
                {
                    using (responseMessage)
                    {
                        responseMessage.EnsureSuccessStatusCode();
                        FeedResponse<T> feedResponse = this.clientContext.ResponseFactory.CreateQueryFeedUserTypeResponse<T>(responseMessage);
                        count += feedResponse.Count;
                        requestCharge += feedResponse.RequestCharge;
                        typedResponses.Add(feedResponse);
                    }
                }
            }
            
            Headers headers = new Headers
            {
                RequestCharge = requestCharge
            };

            ReadManyFeedResponseEnumerable<T> enumerable =
                    new ReadManyFeedResponseEnumerable<T>(typedResponses);

            return new ReadFeedResponse<T>(System.Net.HttpStatusCode.OK,
                                        enumerable,
                                        count,
                                        headers,
                                        new CosmosTraceDiagnostics(trace),
                                        null);
        }

        private QueryDefinition CreateReadManyQueryDefinitionForId(List<(string, PartitionKey)> items,
                                                                    int startIndex)
        {
            int totalItemCount = Math.Min(items.Count, startIndex + this.maxItemsPerQuery);
            StringBuilder queryStringBuilder = new StringBuilder();
            SqlParameterCollection sqlParameters = new SqlParameterCollection();
            queryStringBuilder.Append("SELECT * FROM c WHERE c.id IN ( ");
            for (int i = startIndex; i < totalItemCount; i++)
            {
                string idParamName = "@param_id" + i;
                sqlParameters.Add(new SqlParameter(idParamName, items[i].Item1));
                queryStringBuilder.Append(idParamName);
                if (i < totalItemCount - 1)
                {
                    queryStringBuilder.Append(",");
                }
            }
            queryStringBuilder.Append(" )");

            return QueryDefinition.CreateFromQuerySpec(new SqlQuerySpec(queryStringBuilder.ToString(),
                                                        sqlParameters));
        }

        private QueryDefinition CreateReadManyQueryDefinitionForOther(List<(string, PartitionKey)> items,
                                                                        int startIndex)
        {
            int totalItemCount = Math.Min(items.Count, startIndex + this.maxItemsPerQuery);
            StringBuilder queryStringBuilder = new StringBuilder();
            SqlParameterCollection sqlParameters = new SqlParameterCollection();

            queryStringBuilder.Append("SELECT * FROM c WHERE ( ");
            for (int i = startIndex; i < totalItemCount; i++)
            {             
                string pkParamName = "@param_pk" + i;
                string idParamName = "@param_id" + i;
                sqlParameters.Add(new SqlParameter(idParamName, items[i].Item1));

                queryStringBuilder.Append("( ");
                queryStringBuilder.Append("c.id = ");
                queryStringBuilder.Append(idParamName);
                if (items[i].Item2.IsNone)
                {
                    foreach (string partitionKeySelector in this.partitionKeySelectors)
                    {
                        queryStringBuilder.Append(" AND ");
                        queryStringBuilder.Append("IS_DEFINED(c");
                        queryStringBuilder.Append(partitionKeySelector);
                        queryStringBuilder.Append(") = false");
                    }
                }
                else 
                {
                    object[] pkValues = items[i].Item2.InternalKey.ToObjectArray();
                    if (pkValues.Length != this.partitionKeyDefinition.Paths.Count)
                    {
                        throw new ArgumentException("Number of components in the partition key " +
                            "value does not match the definition.");
                    }
                    for (int j = 0; j < this.partitionKeySelectors.Count; j++)
                    {
                        if (pkValues[j] == Undefined.Value)
                        {
                            queryStringBuilder.Append(" AND ");
                            queryStringBuilder.Append("IS_DEFINED(c");
                            queryStringBuilder.Append(this.partitionKeySelectors[j]);
                            queryStringBuilder.Append(") = false");
                            continue;
                        }

                        queryStringBuilder.Append(" AND ");
                        queryStringBuilder.Append("c");
                        queryStringBuilder.Append(this.partitionKeySelectors[j]);
                        queryStringBuilder.Append(" = ");

                        string pkParamNameForSinglePath = pkParamName + j;
                        sqlParameters.Add(new SqlParameter(pkParamNameForSinglePath, pkValues[j]));
                        queryStringBuilder.Append(pkParamNameForSinglePath);
                    }
                }
                
                queryStringBuilder.Append(" )");

                if (i < totalItemCount - 1)
                {
                    queryStringBuilder.Append(" OR ");
                }
            }
            queryStringBuilder.Append(" )");

            return QueryDefinition.CreateFromQuerySpec(new SqlQuerySpec(queryStringBuilder.ToString(),
                                                        sqlParameters));
        }

        private List<string> CreatePkSelectors(PartitionKeyDefinition partitionKeyDefinition)
        {
            List<string> pathSelectors = new List<string>();
            foreach (string path in partitionKeyDefinition.Paths)
            {
                IReadOnlyList<string> pathParts = PathParser.GetPathParts(path);
                List<string> modifiedPathParts = new List<string>();

                foreach (string pathPart in pathParts)
                {
                    modifiedPathParts.Add("[\"" + pathPart + "\"]");
                }

                string selector = String.Join(string.Empty, modifiedPathParts);
                pathSelectors.Add(selector);
            }

            return pathSelectors;
        }

        private async Task<List<ResponseMessage>> GenerateStreamResponsesForPartitionAsync(QueryDefinition queryDefinition,
                                                                                  PartitionKeyRange partitionKeyRange,
                                                                                  ReadManyRequestOptions readManyRequestOptions,
                                                                                  ITrace trace,
                                                                                  CancellationToken cancellationToken)
        {
            List<ResponseMessage> pages = new List<ResponseMessage>();
            using FeedIteratorInternal feedIterator = (FeedIteratorInternal)this.container.GetItemQueryStreamIterator(
                                                    new FeedRangeEpk(partitionKeyRange.ToRange()),
                                                    queryDefinition,
                                                    continuationToken: null,
                                                    requestOptions: readManyRequestOptions?.ConvertToQueryRequestOptions());
            try
            {
                while (feedIterator.HasMoreResults)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ResponseMessage responseMessage = await feedIterator.ReadNextAsync(trace, cancellationToken);
                    if (!responseMessage.IsSuccessStatusCode)
                    {
                        // Reading again would restart the failed page's retry budget.
                        DisposePages(pages);
                        return new List<ResponseMessage> { responseMessage };
                    }

                    pages.Add(responseMessage);
                }

                return pages;
            }
            catch
            {
                DisposePages(pages);
                throw;
            }
        }

        /// <summary>
        /// Issues a point read for a single (id, partitionKey) tuple and wraps the result
        /// as a <see cref="QueryResponse"/> so the existing aggregation logic in
        /// <see cref="CombineStreamsFromQueryResponses"/> / <see cref="CombineFeedResponseFromQueryResponses{T}"/>
        /// can consume it unchanged.
        ///
        /// 404/Unknown is treated as "item is not present" — the request charge is still
        /// aggregated, but no element contributes to the result set. This mirrors the
        /// behavior of the Java and Python SDKs' readMany point-read branch.
        /// </summary>
        private async Task<List<ResponseMessage>> GeneratePointReadResponseForPartitionAsync(
            string itemId,
            PartitionKey partitionKey,
            ReadManyRequestOptions readManyRequestOptions,
            ITrace trace,
            CancellationToken cancellationToken)
        {
            ItemRequestOptions itemRequestOptions = readManyRequestOptions?.ConvertToItemRequestOptions();
            ResponseMessage pointReadResponse = await this.container.ReadItemStreamAsync(
                id: itemId,
                partitionKey: partitionKey,
                trace: trace,
                requestOptions: itemRequestOptions,
                cancellationToken: cancellationToken);

            using (pointReadResponse)
            {
                // Treat 404/Unknown as "missing item" — do not fail the overall ReadMany.
                // This matches the Java SDK behavior (see pointReadsForReadMany in
                // RxDocumentClientImpl.java) and parallels its bug fixes (azure-sdk-for-java
                // PRs 34966, 35513) for swallowing missing-item 404s in the point-read
                // fast path. The guard reads pointReadResponse.Headers directly so it
                // remains anchored to the real wire value regardless of how the synthetic
                // header is shaped below.
                if (pointReadResponse.StatusCode == System.Net.HttpStatusCode.NotFound
                    && pointReadResponse.Headers?.SubStatusCode == Documents.SubStatusCodes.Unknown)
                {
                    return new List<ResponseMessage>
                    {
                        QueryResponse.CreateSuccess(
                            result: Array.Empty<CosmosElement>(),
                            count: 0,
                            responseHeaders: ReadManyQueryHelper.BuildSyntheticQueryResponseHeaders(pointReadResponse, containerRid: null),
                            serializationOptions: null,
                            trace: trace)
                    };
                }

                // Any other non-success status — propagate via QueryResponse.CreateFailure
                // so CombineStreamsFromQueryResponses short-circuits and surfaces the error
                // exactly as the query path does today.
                if (!pointReadResponse.IsSuccessStatusCode)
                {
                    return new List<ResponseMessage>
                    {
                        QueryResponse.CreateFailure(
                            responseHeaders: ReadManyQueryHelper.BuildSyntheticQueryResponseHeaders(pointReadResponse, containerRid: null),
                            statusCode: pointReadResponse.StatusCode,
                            requestMessage: null,
                            cosmosException: pointReadResponse.CosmosException,
                            trace: trace)
                    };
                }

                // Success: parse the single-document body into a CosmosElement, then derive
                // the container RID from the document's _rid field. A document's resource
                // ID encodes the parent container's RID hierarchically (see CollectionCache
                // and NetworkAttachedDocumentContainer for the canonical pattern), so we
                // avoid an extra ContainerCore.GetCachedRIDAsync hop. If the derivation
                // fails (malformed _rid, non-document element) the synthetic header's
                // containerRid is non-load-bearing on this code path — but
                // BuildSyntheticQueryResponseHeaders below coerces null to string.Empty
                // before storing it, so any downstream consumer that realizes the
                // Lazy<MemoryStream> via QueryResponse.Content (e.g. diagnostics,
                // logging, middleware) will not hit a latent NRE inside
                // CosmosElementSerializer.ToStream's WriteStringValue(null) call.
                CosmosElement element = await ReadManyQueryHelper.ReadStreamAsCosmosElementAsync(
                    pointReadResponse.Content,
                    cancellationToken);

                string containerRid = ReadManyQueryHelper.TryGetContainerRidFromDocument(element);
                IReadOnlyList<CosmosElement> elements = element != null
                    ? (IReadOnlyList<CosmosElement>)new[] { element }
                    : Array.Empty<CosmosElement>();

                return new List<ResponseMessage>
                {
                    QueryResponse.CreateSuccess(
                        result: elements,
                        count: elements.Count,
                        responseHeaders: ReadManyQueryHelper.BuildSyntheticQueryResponseHeaders(pointReadResponse, containerRid: containerRid),
                        serializationOptions: null,
                        trace: trace)
                };
            }
        }

        /// <summary>
        /// Shapes the synthetic <see cref="CosmosQueryResponseMessageHeaders"/> that the
        /// point-read fast path hands to <see cref="QueryResponse.CreateSuccess"/> /
        /// <see cref="QueryResponse.CreateFailure"/>. Mirrors the wire response's
        /// SubStatusCode so non-404 failures (e.g. 400/410/503) surface the same
        /// diagnostic signal a caller would see on a direct ReadItemStreamAsync call;
        /// without this, the stream overload's combined ResponseMessage would surface
        /// SubStatusCode=Unknown for those failures.
        /// </summary>
        /// <remarks>
        /// <paramref name="containerRid"/> is coerced to <see cref="string.Empty"/>
        /// when null. <see cref="QueryResponse.CreateSuccess"/> captures the header's
        /// <c>ContainerRid</c> inside a <c>Lazy&lt;MemoryStream&gt;</c> that, on
        /// realization via <see cref="ResponseMessage.Content"/>, calls
        /// <c>CosmosElementSerializer.ToStream</c> → <c>IJsonWriter.WriteStringValue(containerRid)</c>.
        /// A null value would throw <see cref="ArgumentNullException"/> deep inside
        /// UTF-8 encoding (<c>Encoding.UTF8.GetByteCount(null)</c>). Today's callers in
        /// <c>CombineStreamsFromQueryResponses</c> read <c>.CosmosElements</c> directly
        /// and never materialize <c>.Content</c>, so the latent NRE has no observable
        /// effect — but coercing here lets any future diagnostic / logging /
        /// middleware path realize the stream safely. The coerced empty string is
        /// non-load-bearing on the failure / 404 / malformed-_rid branches that pass
        /// null in the first place.
        /// </remarks>
        internal static CosmosQueryResponseMessageHeaders BuildSyntheticQueryResponseHeaders(
            ResponseMessage pointReadResponse,
            string containerRid)
        {
            return new CosmosQueryResponseMessageHeaders(
                continauationToken: null,
                disallowContinuationTokenMessage: null,
                resourceType: Documents.ResourceType.Document,
                containerRid: containerRid ?? string.Empty)
            {
                RequestCharge = pointReadResponse.Headers?.RequestCharge ?? 0,
                ActivityId = pointReadResponse.Headers?.ActivityId,
                SubStatusCode = pointReadResponse.Headers?.SubStatusCode ?? Documents.SubStatusCodes.Unknown
            };
        }

        /// <summary>
        /// Extracts the parent container RID from a document's <c>_rid</c> field. A
        /// document's resource ID encodes the container RID hierarchically; this is the
        /// same derivation used by <c>CollectionCache</c> and
        /// <c>NetworkAttachedDocumentContainer</c>. Returns <c>null</c> when the element
        /// is not a document object, lacks <c>_rid</c>, or carries a malformed resource id —
        /// in which case callers should treat the synthetic header's containerRid as unknown.
        /// </summary>
        internal static string TryGetContainerRidFromDocument(CosmosElement document)
        {
            if (document is CosmosObject documentObject
                && documentObject.TryGetValue("_rid", out CosmosString ridString)
                && ridString != null
                && Documents.ResourceId.TryParse(ridString.Value, out Documents.ResourceId resourceId))
            {
                return resourceId.DocumentCollectionId.ToString();
            }

            return null;
        }

        internal static async Task<CosmosElement> ReadStreamAsCosmosElementAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            if (stream == null)
            {
                return null;
            }

            // When the caller hands us a MemoryStream, it owns the buffer's lifetime
            // (in the point-read path the outer `using (pointReadResponse)` already
            // disposes ResponseMessage.Content). We must NOT dispose it ourselves —
            // doing so would be a contract violation now that this helper is internal
            // and visible to other call sites. TryGetBuffer / ToArray are position-
            // independent, so we read the full underlying buffer without touching the
            // caller's Position.
            if (stream is MemoryStream callerMemoryStream)
            {
                return ReadManyQueryHelper.ReadFromMemoryStreamBuffer(callerMemoryStream);
            }

            // Non-MemoryStream: copy into an owned MemoryStream that we DO dispose.
            // CopyToAsync reads from the source's current Position to EOF (the standard
            // stream contract). The helper-owned MemoryStream lives entirely within
            // this `using` block.
            using (MemoryStream ownedMemoryStream = new MemoryStream())
            {
                await stream.CopyToAsync(ownedMemoryStream, bufferSize: 81920, cancellationToken);
                return ReadManyQueryHelper.ReadFromMemoryStreamBuffer(ownedMemoryStream);
            }
        }

        private static CosmosElement ReadFromMemoryStreamBuffer(MemoryStream memoryStream)
        {
            if (memoryStream.Length == 0)
            {
                return null;
            }

            ReadOnlyMemory<byte> buffer = memoryStream.TryGetBuffer(out ArraySegment<byte> segment)
                ? new ReadOnlyMemory<byte>(segment.Array, segment.Offset, segment.Count)
                : memoryStream.ToArray();

            return CosmosElement.CreateFromBuffer(buffer);
        }

        private static void DisposePages(List<ResponseMessage> pages)
        {
            foreach (ResponseMessage page in pages)
            {
                page.Dispose();
            }
        }

        private ValueTask<Documents.Routing.PartitionKeyInternal> GetPartitionKeyInternalAsync(PartitionKey partitionKey,
                                                                                    ITrace trace,
                                                                                    CancellationToken cancellationToken)
        {
            if (partitionKey.IsNone)
            {
                return new ValueTask<Documents.Routing.PartitionKeyInternal>(
                    this.container.GetNonePartitionKeyValueAsync(trace, cancellationToken));
            }

            return new ValueTask<Documents.Routing.PartitionKeyInternal>(partitionKey.InternalKey);
        }

        private class ReadManyFeedResponseEnumerable<T> : IEnumerable<T>
        {
            private readonly List<FeedResponse<T>> typedResponses;

            public ReadManyFeedResponseEnumerable(List<FeedResponse<T>> queryResponses)
            {
                this.typedResponses = queryResponses;
            }

            public IEnumerator<T> GetEnumerator()
            {
                foreach (FeedResponse<T> feedResponse in this.typedResponses)
                {
                    foreach (T item in feedResponse)
                    {
                        yield return item;
                    }
                }
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return this.GetEnumerator();
            }
        }
    }
}
