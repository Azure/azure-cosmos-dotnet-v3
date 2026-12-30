//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------
namespace Microsoft.Azure.Cosmos
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Core.Trace;
    using Microsoft.Azure.Cosmos.Handler;

    /// <summary>
    /// This is a thread safe AsyncCache that allows refreshing values in the background.
    /// The benefits of AsyncCacheNonBlocking over AsyncCache is it keeps stale values until the refresh is completed. 
    /// AsyncCache removes values causing it to block all requests until the refresh is complete.
    /// 1. For example 1 replica moved out of the 4 replicas available. 3 replicas could still be processing requests.
    ///    The request going to the 1 stale replica would be retried.
    /// 2. AsyncCacheNonBlocking updates the value in the cache rather than recreating it on each refresh. This will help reduce object creation.
    /// </summary>
    internal sealed class AsyncCacheNonBlocking<TKey, TValue> : IDisposable
    {
        private readonly bool enableAsyncCacheExceptionNoSharing;
        private readonly CancellationTokenSource cancellationTokenSource;
        private readonly ConcurrentDictionary<TKey, AsyncLazyWithRefreshTask<TValue>> values;
        private readonly Func<Exception, bool> removeFromCacheOnBackgroundRefreshException;

        private readonly IEqualityComparer<TKey> keyEqualityComparer;
        private bool isDisposed;

        public AsyncCacheNonBlocking(
            Func<Exception, bool> removeFromCacheOnBackgroundRefreshException = null,
            IEqualityComparer<TKey> keyEqualityComparer = null,
            CancellationToken cancellationToken = default,
            bool enableAsyncCacheExceptionNoSharing = true)
        {
            this.keyEqualityComparer = keyEqualityComparer ?? EqualityComparer<TKey>.Default;
            this.values = new ConcurrentDictionary<TKey, AsyncLazyWithRefreshTask<TValue>>(this.keyEqualityComparer);
            this.removeFromCacheOnBackgroundRefreshException = removeFromCacheOnBackgroundRefreshException ?? AsyncCacheNonBlocking<TKey, TValue>.RemoveNotFoundFromCacheOnException;
            this.cancellationTokenSource = cancellationToken == default
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            this.enableAsyncCacheExceptionNoSharing = enableAsyncCacheExceptionNoSharing;
        }

        public AsyncCacheNonBlocking(bool enableAsyncCacheExceptionNoSharing = true)
            : this(removeFromCacheOnBackgroundRefreshException: null,
                  keyEqualityComparer: null,
                  enableAsyncCacheExceptionNoSharing: enableAsyncCacheExceptionNoSharing)
        {
        }

        private static bool RemoveNotFoundFromCacheOnException(Exception e)
        {
            if (e is Documents.DocumentClientException dce
                && dce.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return true;
            }

            if (e is CosmosException cosmosException
                && cosmosException.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// <para>
        /// Gets value corresponding to <paramref name="key"/>.
        /// </para>
        /// <para>
        /// If another initialization function is already running, new initialization function will not be started.
        /// The result will be result of currently running initialization function.
        /// </para>
        /// <para>
        /// If previous initialization function is successfully completed it will return the value. It is possible this
        /// value is stale and will only be updated after the force refresh task is complete.
        /// </para>
        /// <para>
        /// Force refresh is true:
        /// If the key does not exist: It will create and await the new task
        /// If the key exists and the current task is still running: It will return the existing task
        /// If the key exists and the current task is already done: It will start a new task to get the updated values. 
        ///     Once the refresh task is complete it will be returned to caller. 
        ///     If it is a success the value in the cache will be updated. If the refresh task throws an exception the key will be removed from the cache. 
        /// </para>
        /// <para>
        /// If previous initialization function failed - new one will be launched.
        /// </para>
        /// </summary>
        public Task<TValue> GetAsync(
           TKey key,
           Func<TValue, Task<TValue>> singleValueInitFunc,
           Func<TValue, bool> forceRefresh)
        {
            return this.GetAsync(key, singleValueInitFunc, forceRefresh, refreshAfterInitialization: true);
        }

        public async Task<TValue> GetAsync(
           TKey key,
           Func<TValue, Task<TValue>> singleValueInitFunc,
           Func<TValue, bool> forceRefresh,
           bool refreshAfterInitialization)
        {
            if (this.values.TryGetValue(key, out AsyncLazyWithRefreshTask<TValue> initialLazyValue))
            {
                try
                {
                    // An in-flight initialization can already satisfy a refresh request.
                    bool canRefresh = refreshAfterInitialization || initialLazyValue.HasCompletedValue;
                    TValue cachedResult = await initialLazyValue.GetValueAsync(singleValueInitFunc);
                    if (!canRefresh || forceRefresh == null || !forceRefresh(cachedResult))
                    {
                        return cachedResult;
                    }
                }
                catch (Exception e)
                {
                    // This is needed for scenarios where the initial GetAsync was
                    // called but never awaited.
                    if (initialLazyValue.ShouldRemoveFromCacheThreadSafe())
                    {
                        bool removed = this.TryRemove(key, initialLazyValue);

                        if (DiagnosticsHandlerHelper.ShouldTrace(System.Diagnostics.TraceEventType.Error))
                        {
                            DefaultTrace.TraceError(
                                "AsyncCacheNonBlocking Failed GetAsync. key: {0}, tryRemoved: {1}, Exception: {2}",
                                key,
                                removed,
                                e.Message);
                        }
                    }

                    if (this.enableAsyncCacheExceptionNoSharing)
                    {
                        // Creates a shallow copy of specific exception types to prevent stack trace proliferation
                        // and rethrows them, doesn't process other exceptions.
                        if (ExceptionHandlingUtility.TryCloneException(e, out Exception clone))
                        {
                            throw clone;
                        }
                    }
                    throw;
                }

                return await this.UpdateCacheAndGetValueFromBackgroundTaskAsync(
                    key: key,
                    initialValue: initialLazyValue,
                    callbackDelegate: singleValueInitFunc,
                    operationName: nameof(GetAsync));
            }

            // The AsyncLazyWithRefreshTask is lazy and won't create the task until GetValue is called.
            // It's possible multiple threads will call the GetOrAdd for the same key. The current asyncLazy may
            // not be used if another thread adds it first.
            AsyncLazyWithRefreshTask<TValue> asyncLazy = new AsyncLazyWithRefreshTask<TValue>(this.cancellationTokenSource.Token);
            AsyncLazyWithRefreshTask<TValue> result = this.values.GetOrAdd(
                key,
                asyncLazy);

            // Another thread async lazy was inserted. Just await on the inserted lazy object.
            if (!object.ReferenceEquals(asyncLazy, result))
            {
                return await result.GetValueAsync(singleValueInitFunc);
            }

            // This means the current caller async lazy was inserted into the concurrent dictionary.
            // The task is now awaited on so if an exception occurs it can be removed from
            // the concurrent dictionary.
            try
            {
                return await result.GetValueAsync(singleValueInitFunc);
            }
            catch (Exception e)
            {
                if (DiagnosticsHandlerHelper.ShouldTrace(System.Diagnostics.TraceEventType.Error))
                {
                    DefaultTrace.TraceError(
                        "AsyncCacheNonBlocking Failed GetAsync with key: {0}, Exception: {1}",
                        key.ToString(),
                        e.Message);
                }

                // Remove the failed task from the dictionary so future requests can send other calls..
                this.TryRemove(key, result);

                if (this.enableAsyncCacheExceptionNoSharing)
                {
                    // Creates a shallow copy of specific exception types to prevent stack trace proliferation
                    // and rethrows them, doesn't process other exceptions.
                    if (ExceptionHandlingUtility.TryCloneException(e, out Exception clone))
                    {
                        throw clone;
                    }
                }
                throw;
            }
        }

        public void Set(
           TKey key,
           TValue value)
        {
            AsyncLazyWithRefreshTask<TValue> updateValue = new AsyncLazyWithRefreshTask<TValue>(value, this.cancellationTokenSource.Token);
            this.values.AddOrUpdate(
                key,
                updateValue,
                (key, originalValue) => updateValue);
        }

        public bool TryRemove(TKey key)
        {
            return this.values.TryRemove(key, out _);
        }

        private bool TryRemove(
            TKey key,
            AsyncLazyWithRefreshTask<TValue> expectedValue)
        {
            return ((ICollection<KeyValuePair<TKey, AsyncLazyWithRefreshTask<TValue>>>)this.values).Remove(
                new KeyValuePair<TKey, AsyncLazyWithRefreshTask<TValue>>(key, expectedValue));
        }

        /// <summary>
        /// Refreshes the async non blocking cache on-demand for the given <paramref name="key"/>
        /// and caches the result for later usage. Note that this method doesn't control the number
        /// of tasks created in parallel, and the concurrency needed to be controlled at the caller.
        /// </summary>
        /// <param name="key">The requested key to be refreshed.</param>
        /// <param name="singleValueInitFunc">A func delegate to be invoked at a later point of time.</param>
        public void Refresh(
           TKey key,
           Func<TValue, Task<TValue>> singleValueInitFunc)
        {
            if (this.values.TryGetValue(key, out AsyncLazyWithRefreshTask<TValue> initialLazyValue))
            {
                Task backgroundRefreshTask = this.GetAsync(
                        key: key,
                        singleValueInitFunc: singleValueInitFunc,
                        forceRefresh: (_) => true);

                Task continuationTask = backgroundRefreshTask
                    .ContinueWith(
                        task =>
                        {
                            // The exception must be observed unconditionally. Nothing awaits
                            // backgroundRefreshTask, so if this continuation never reads
                            // task.Exception the faulted task is surfaced later through
                            // TaskScheduler.UnobservedTaskException. Read it first, then decide
                            // whether the trace sink actually wants the (more expensive) message.
                            AggregateException backgroundRefreshException = task.Exception;

                            if (DiagnosticsHandlerHelper.ShouldTrace(System.Diagnostics.TraceEventType.Verbose))
                            {
                                DefaultTrace.TraceVerbose("Failed to refresh addresses in the background with exception: {0}", backgroundRefreshException.Message);
                            }
                        },
                        TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        /// <summary>
        /// Creates a background task to invoke the callback delegate and updates the cache with the value returned from the delegate.
        /// </summary>
        /// <param name="key">The requested key to be updated.</param>
        /// <param name="initialValue">An instance of <see cref="AsyncLazyWithRefreshTask{T}"/> containing the initial cached value.</param>
        /// <param name="callbackDelegate">A func callback delegate to be invoked at a later point of time.</param>
        /// <param name="operationName">A string indicating the operation on the cache.</param>
        /// <returns>A <see cref="Task{TValue}"/> containing the updated, refreshed value.</returns>
        private async Task<TValue> UpdateCacheAndGetValueFromBackgroundTaskAsync(
            TKey key,
            AsyncLazyWithRefreshTask<TValue> initialValue,
            Func<TValue, Task<TValue>> callbackDelegate,
            string operationName)
        {
            try
            {
                return await initialValue.CreateAndWaitForBackgroundRefreshTaskAsync(
                   createRefreshTask: callbackDelegate);
            }
            catch (Exception ex)
            {
                // In some scenarios when a background failure occurs like a 404
                // the initial cache value should be removed. The removal latch
                // (ShouldRemoveFromCacheThreadSafe) is a one-shot that can only fire
                // once for the lifetime of this cached entry, so it must only be
                // consumed when a removal is actually performed. Evaluate whether the
                // exception is removable first; a non-removable (e.g. transient/non-404)
                // background-refresh failure must not burn the latch, otherwise a later
                // genuine 404 would find the latch already consumed and fail to evict
                // the stale entry.
                if (this.removeFromCacheOnBackgroundRefreshException(ex)
                    && initialValue.ShouldRemoveFromCacheThreadSafe())
                {
                    bool removed = this.TryRemove(key, initialValue);

                    if (DiagnosticsHandlerHelper.ShouldTrace(System.Diagnostics.TraceEventType.Error))
                    {
                        DefaultTrace.TraceError(
                            "AsyncCacheNonBlocking Failed. key: {0}, operation: {1}, tryRemoved: {2}, Exception: {3}",
                            key,
                            operationName,
                            removed,
                            ex.Message);
                    }
                }
                else if (DiagnosticsHandlerHelper.ShouldTrace(System.Diagnostics.TraceEventType.Verbose))
                {
                    // A non-removable (e.g. transient/non-404) background-refresh failure retains
                    // the stale value (stale-while-refresh) and intentionally does not consume the
                    // removal latch. Trace at Verbose so the failure remains observable without
                    // emitting Error-level noise for what is an expected transient condition.
                    DefaultTrace.TraceVerbose(
                        "AsyncCacheNonBlocking background refresh failed without removing the entry. key: {0}, operation: {1}, Exception: {2}",
                        key,
                        operationName,
                        ex.Message);
                }

                throw;
            }
        }

        /// <summary>
        /// This is AsyncLazy that has an additional Task that can
        /// be used to update the value. This allows concurrent requests
        /// to use the stale value while the refresh is occurring. 
        /// </summary>
        private sealed class AsyncLazyWithRefreshTask<T>
        {
            private readonly CancellationToken cancellationToken;
            private readonly object valueLock = new ();
            private readonly object removedFromCacheLock = new ();

            private bool removedFromCache = false;
            private Task<T> value;
            private Task<T> refreshInProgress;

            public AsyncLazyWithRefreshTask(
                T value,
                CancellationToken cancellationToken)
            {
                this.cancellationToken = cancellationToken;
                this.value = Task.FromResult(value);
                this.refreshInProgress = null;
            }

            public AsyncLazyWithRefreshTask(
                CancellationToken cancellationToken)
            {
                this.cancellationToken = cancellationToken;
                this.value = null;
                this.refreshInProgress = null;
            }

            public bool IsValueCreated => this.value != null;

            public bool HasCompletedValue => this.value?.Status == TaskStatus.RanToCompletion;

            public Task<T> GetValueAsync(
                Func<T, Task<T>> createValueFunc)
            {
                // The task was already created so just return it.
                Task<T> valueSnapshot = this.value;
                if (valueSnapshot != null)
                {
                    return valueSnapshot;
                }

                // Avoid creating a task if the cancellationToken has been canceled. 
                this.cancellationToken.ThrowIfCancellationRequested();

                lock (this.valueLock)
                {
                    if (this.value != null)
                    {
                        return this.value;
                    }

                    this.cancellationToken.ThrowIfCancellationRequested();
                    this.value = createValueFunc(default);
                    return this.value;
                }
            }

            public async Task<T> CreateAndWaitForBackgroundRefreshTaskAsync(
                Func<T, Task<T>> createRefreshTask)
            {
                this.cancellationToken.ThrowIfCancellationRequested();

                // The original task is still being created. Just return the original task.
                Task<T> valueSnapshot = this.value;
                if (AsyncLazyWithRefreshTask<T>.IsTaskRunning(valueSnapshot))
                {
                    return await valueSnapshot;
                }

                // The above check handles the scenario where this value task is still processing.
                // It will only get here if the valueSnapshot is completed. This is needed for the
                // callback to compare the original value to the new value.
                T originalValue = default;
                if (valueSnapshot != null)
                {
                    originalValue = await valueSnapshot;
                }

                // Use a local reference to avoid it being updated between the check and the await
                Task<T> refresh = this.refreshInProgress;
                if (AsyncLazyWithRefreshTask<T>.IsTaskRunning(refresh))
                {
                    return await refresh;
                }

                lock (this.valueLock)
                {
                    if (AsyncLazyWithRefreshTask<T>.IsTaskRunning(this.refreshInProgress))
                    {
                        refresh = this.refreshInProgress;
                    }
                    else
                    {
                        // Keep refreshInProgress incomplete until the refreshed value is published.
                        // Otherwise another caller can observe the callback as complete, start a
                        // second refresh from the old value, and race the first caller's update.
                        this.refreshInProgress = this.CreateRefreshTaskAndUpdateValueAsync(
                            createRefreshTask,
                            originalValue);
                        refresh = this.refreshInProgress;
                    }
                }

                return await refresh;
            }

            private async Task<T> CreateRefreshTaskAndUpdateValueAsync(
                Func<T, Task<T>> createRefreshTask,
                T originalValue)
            {
                T itemResult = await createRefreshTask(originalValue);
                lock (this.valueLock)
                {
                    this.value = Task.FromResult(itemResult);
                }

                return itemResult;
            }

            public bool ShouldRemoveFromCacheThreadSafe()
            {
                if (this.removedFromCache)
                {
                    return false;
                }

                lock (this.removedFromCacheLock)
                {
                    if (this.removedFromCache)
                    {
                        return false;
                    }

                    this.removedFromCache = true;
                    return true;
                }
            }

            private static bool IsTaskRunning(Task t)
            {
                if (t == null)
                {
                    return false;
                }

                return !t.IsCompleted;
            }
        }

        private void Dispose(bool disposing)
        {
            if (this.isDisposed)
            {
                return;
            }

            if (disposing)
            {
                try
                {
                    this.cancellationTokenSource.Cancel();
                    this.cancellationTokenSource.Dispose();
                }
                catch (ObjectDisposedException exception)
                {
                    // Need to access the exception to avoid unobserved exception
                    DefaultTrace.TraceInformation($"AsyncCacheNonBlocking was already disposed: {0}", exception.Message);
                }

                this.isDisposed = true;
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            this.Dispose(disposing: true);
        }
    }
}