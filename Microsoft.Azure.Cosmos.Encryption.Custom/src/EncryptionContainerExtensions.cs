//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Microsoft.Azure.Cosmos.Linq;

    /// <summary>
    /// This class provides extension methods for <see cref="EncryptionContainer"/>.
    /// </summary>
    public static class EncryptionContainerExtensions
    {
        /// <summary>
        /// Get container with <see cref="Encryptor"/> for performing operations using client-side encryption.
        /// </summary>
        /// <param name="container">Regular cosmos container.</param>
        /// <param name="encryptor">Provider that allows encrypting and decrypting data.</param>
        /// <returns>Container to perform operations supporting client-side encryption / decryption.</returns>
        public static Container WithEncryptor(
            this Container container,
            Encryptor encryptor)
        {
            return new EncryptionContainer(
                container,
                encryptor);
        }

        /// <summary>
        /// Returns a container that rejects documents whose encrypted values were not written with
        /// <see cref="EncryptionOptions.UseAuthenticatedTypeMarkers"/>, and that always writes with them.
        /// </summary>
        /// <param name="container">A container returned by <see cref="WithEncryptor(Container, Encryptor)"/>.</param>
        /// <returns>A new container instance; <paramref name="container"/> itself is not modified.</returns>
        /// <exception cref="ArgumentException">Thrown if <paramref name="container"/> was not returned by <see cref="WithEncryptor(Container, Encryptor)"/>.</exception>
        /// <remarks>
        /// <para>
        /// Reads through the returned container fail for documents in encryption format 3 or written with a legacy
        /// encryption algorithm. Enable it only after every document has been rewritten with authenticated type markers.
        /// Every reader must use it: readers that do not can be given a format 4 document relabelled as format 3.
        /// </para>
        /// <para>
        /// This setting validates values that a document lists as encrypted. It does not detect a property whose
        /// encryption metadata was removed and replaced by a plaintext value; use
        /// <see cref="RequireAuthenticatedTypeMarkers(Container, IEnumerable{string})"/> or check
        /// <see cref="DecryptionInfo.PathsDecrypted"/> on the returned <see cref="DecryptionContext"/> for that.
        /// </para>
        /// </remarks>
        public static Container RequireAuthenticatedTypeMarkers(this Container container)
        {
            return GetEncryptionContainer(container).WithIntegrityPolicy(EncryptionIntegrityPolicy.AuthenticatedTypeMarkersRequired);
        }

        /// <summary>
        /// Returns a container that behaves like <see cref="RequireAuthenticatedTypeMarkers(Container)"/> and also rejects
        /// documents in which a non-null value at any of <paramref name="requiredEncryptedPaths"/> is not listed as encrypted.
        /// </summary>
        /// <param name="container">A container returned by <see cref="WithEncryptor(Container, Encryptor)"/>.</param>
        /// <param name="requiredEncryptedPaths">Top-level paths, for example <c>/ssn</c>, that must always be encrypted when present.</param>
        /// <returns>A new container instance; <paramref name="container"/> itself is not modified.</returns>
        /// <exception cref="ArgumentException">Thrown if <paramref name="container"/> was not returned by <see cref="WithEncryptor(Container, Encryptor)"/>, or a path is not a top-level path other than <c>/id</c>.</exception>
        /// <remarks>
        /// A document fails to read when a required property is present with a non-null value and the document has no
        /// encryption metadata or its metadata does not list that path. Absent or null properties are accepted.
        /// </remarks>
        public static Container RequireAuthenticatedTypeMarkers(this Container container, IEnumerable<string> requiredEncryptedPaths)
        {
            EncryptionContainer encryptionContainer = GetEncryptionContainer(container);
            return encryptionContainer.WithIntegrityPolicy(EncryptionIntegrityPolicy.Create(requiredEncryptedPaths));
        }

        private static EncryptionContainer GetEncryptionContainer(Container container)
        {
            if (container is not EncryptionContainer encryptionContainer)
            {
                throw new ArgumentException(
                    $"{nameof(RequireAuthenticatedTypeMarkers)} is only supported with {nameof(EncryptionContainer)}.",
                    nameof(container));
            }

            return encryptionContainer;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Configures the specified <see cref="Container"/> to use streaming JSON processing by default.
        /// </summary>
        /// <param name="container">The <see cref="Container"/> instance to configure. Must be an <see cref="EncryptionContainer"/>.</param>
        /// <returns>The configured <see cref="EncryptionContainer"/> instance.</returns>
        /// <exception cref="ArgumentException">Thrown if <paramref name="container"/> is not an <see cref="EncryptionContainer"/>.</exception>
        /// <remarks>
        /// <para>
        /// Streaming JSON processing uses pooled <c>ArrayPool&lt;byte&gt;</c> buffers to reduce allocations on the
        /// decrypt path. When the result type is <see cref="DecryptableItem"/>, individual items are decrypted
        /// lazily inside <see cref="DecryptableItem.GetItemAsync{T}"/> and hold a rented buffer until the item is
        /// disposed.
        /// </para>
        /// <para>
        /// <strong>Per-call opt-in.</strong> This method sets the streaming processor as the container-wide default.
        /// To opt in (or out) on an individual feed call instead, set the encryption JSON-processor override on that
        /// call's <see cref="RequestOptions.Properties"/> bag using the key <c>"encryption-json-processor"</c> with the
        /// string value <c>"Stream"</c> (to use streaming) or <c>"Newtonsoft"</c> (to force the default Newtonsoft path):
        /// <code language="c#">
        /// <![CDATA[
        /// QueryRequestOptions requestOptions = new QueryRequestOptions
        /// {
        ///     Properties = new Dictionary<string, object> { ["encryption-json-processor"] = "Stream" }
        /// };
        /// ]]>
        /// </code>
        /// The per-call override takes precedence over the container default. A strongly-typed surface for this
        /// override is planned; until then the string form above is the supported per-call mechanism. Note that the
        /// LINQ entry points (<see cref="ToEncryptionFeedIterator{T}"/> and <see cref="ToEncryptionStreamIterator{T}"/>)
        /// honor only the container default and do not currently accept per-call options.
        /// </para>
        /// <para>
        /// <strong>Disposal contract for <c>FeedResponse&lt;DecryptableItem&gt;</c>.</strong> The <c>FeedResponse&lt;T&gt;</c>
        /// returned from <c>FeedIterator&lt;DecryptableItem&gt;.ReadNextAsync</c> implements <see cref="IAsyncDisposable"/>
        /// at runtime, but the compile-time return type does not advertise it. Callers SHOULD cast each page to
        /// <see cref="IAsyncDisposable"/> and dispose it (typically in a <c>finally</c> block) so that any items the
        /// caller skipped, did not enumerate, or did not call <c>GetItemAsync</c> on promptly return their pooled
        /// buffers to the pool. Disposal is the prompt path; if it is missed, a finalizer on the underlying pooled
        /// stream still returns and zeroes the buffer when the page is garbage-collected, so a missed dispose degrades
        /// to a delayed cleanup rather than a permanent pool leak or lingering plaintext. See the example on
        /// <see cref="DecryptableItem"/> for the recommended pattern.
        /// </para>
        /// </remarks>
        public static Container UseStreamingJsonProcessingByDefault(this Container container)
        {
            if (container is not EncryptionContainer encryptionContainer)
            {
                throw new ArgumentException(
                    $"{nameof(UseStreamingJsonProcessingByDefault)} is only supported with {nameof(EncryptionContainer)}.",
                    nameof(container));
            }

            encryptionContainer.UseStreamingJsonProcessingByDefault();

            return encryptionContainer;
        }
#endif

        /// <summary>
        /// This method gets the FeedIterator from LINQ IQueryable to execute query asynchronously.
        /// This will create the fresh new FeedIterator when called which will support decryption.
        /// </summary>
        /// <typeparam name="T">the type of object to query.</typeparam>
        /// <param name="container">the encryption container.</param>
        /// <param name="query">the IQueryable{T} to be converted.</param>
        /// <returns>An iterator to go through the items.</returns>
        /// <remarks>
        /// On .NET 8+, this iterator uses the container's default JSON processor (see
        /// <c>UseStreamingJsonProcessingByDefault</c>). It does not accept per-call
        /// <see cref="RequestOptions"/>, so the per-call <c>"encryption-json-processor"</c> override is not honored on
        /// the LINQ path; set the container default if you need streaming for LINQ-sourced iterators.
        /// </remarks>
        /// <example>
        /// This example shows how to get FeedIterator from LINQ.
        ///
        /// <code language="c#">
        /// <![CDATA[
        /// IOrderedQueryable<ToDoActivity> linqQueryable = this.container.GetItemLinqQueryable<ToDoActivity>();
        /// FeedIterator setIterator = this.container.ToEncryptionFeedIterator<ToDoActivity>(linqQueryable);
        /// ]]>
        /// </code>
        /// </example>
        public static FeedIterator<T> ToEncryptionFeedIterator<T>(
            this Container container,
            IQueryable<T> query)
        {
            if (container is not EncryptionContainer encryptionContainer)
            {
                throw new ArgumentOutOfRangeException(nameof(query), $"{nameof(ToEncryptionFeedIterator)} is only supported with {nameof(EncryptionContainer)}.");
            }

            return new EncryptionFeedIterator<T>(
                (EncryptionFeedIterator)encryptionContainer.ToEncryptionStreamIterator(query),
                encryptionContainer.ResponseFactory,
                encryptionContainer.Encryptor,
                encryptionContainer.CosmosSerializer,
                encryptionContainer.DefaultJsonProcessor,
                encryptionContainer.IntegrityPolicy);
        }

        /// <summary>
        /// This method gets the FeedIterator from LINQ IQueryable to execute query asynchronously.
        /// This will create the fresh new FeedIterator when called which will support decryption.
        /// </summary>
        /// <typeparam name="T">the type of object to query.</typeparam>
        /// <param name="container">the encryption container.</param>
        /// <param name="query">the IQueryable{T} to be converted.</param>
        /// <returns>An iterator to go through the items.</returns>
        /// <remarks>
        /// On .NET 8+, this iterator uses the container's default JSON processor (see
        /// <c>UseStreamingJsonProcessingByDefault</c>). It does not accept per-call
        /// <see cref="RequestOptions"/>, so the per-call <c>"encryption-json-processor"</c> override is not honored on
        /// the LINQ path; set the container default if you need streaming for LINQ-sourced iterators.
        /// </remarks>
        /// <example>
        /// This example shows how to get FeedIterator from LINQ.
        ///
        /// <code language="c#">
        /// <![CDATA[
        /// IOrderedQueryable<ToDoActivity> linqQueryable = this.container.GetItemLinqQueryable<ToDoActivity>();
        /// FeedIterator setIterator = this.container.ToEncryptionStreamIterator<ToDoActivity>(linqQueryable);
        /// ]]>
        /// </code>
        /// </example>
        public static FeedIterator ToEncryptionStreamIterator<T>(
            this Container container,
            IQueryable<T> query)
        {
            if (container is not EncryptionContainer encryptionContainer)
            {
                throw new ArgumentOutOfRangeException(nameof(query), $"{nameof(ToEncryptionStreamIterator)} is only supported with {nameof(EncryptionContainer)}.");
            }

            return new EncryptionFeedIterator(
                query.ToStreamIterator(),
                encryptionContainer.Encryptor,
                encryptionContainer.DefaultJsonProcessor,
                encryptionContainer.IntegrityPolicy);
        }
    }
}
