//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom.Tests
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Encryption.Tests;
    using Microsoft.Extensions.Caching.Distributed;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Moq;

    /// <summary>
    /// Tests the public constructors and cache-options factories of <see cref="CosmosDataEncryptionKeyProvider"/>.
    /// </summary>
    [TestClass]
    public class CosmosDataEncryptionKeyProviderConstructorTests
    {
        #region EncryptionKeyWrapProvider-only constructor

#pragma warning disable CS0618 // EncryptionKeyWrapProvider ctor is itself obsolete; we still test it for back-compat.

        [TestMethod]
        public void WrapProviderOnly_ValidArgs_SetsProperties()
        {
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                wrapProvider,
                dekPropertiesTimeToLive: TimeSpan.FromMinutes(30));

            Assert.AreSame(wrapProvider, provider.EncryptionKeyWrapProvider);
            Assert.IsNull(provider.EncryptionKeyStoreProvider);
            Assert.IsNotNull(provider.DekCache);
            Assert.IsNotNull(provider.DataEncryptionKeyContainer);
        }

        [TestMethod]
        public void WrapProviderOnly_NullProvider_ThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                new CosmosDataEncryptionKeyProvider(
                    encryptionKeyWrapProvider: (EncryptionKeyWrapProvider)null));

            Assert.AreEqual("encryptionKeyWrapProvider", ex.ParamName);
        }

        [TestMethod]
        public void WrapProviderOnly_DefaultTTL_CreatesSuccessfully()
        {
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(wrapProvider);

            Assert.IsNotNull(provider.DekCache);
        }

#pragma warning restore CS0618

        #endregion

        #region EncryptionKeyStoreProvider-only constructor

#pragma warning disable CS0618 // The released constructor must remain callable.

        [TestMethod]
        public void StoreProviderOnly_ValidArgs_SetsProperties()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                storeProvider,
                TimeSpan.FromMinutes(30));

            Assert.AreSame(storeProvider, provider.EncryptionKeyStoreProvider);
            Assert.IsNotNull(provider.MdeKeyWrapProvider);
            Assert.IsNotNull(provider.DekCache);
        }

        [TestMethod]
        public void StoreProviderOnly_NullProvider_ThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                new CosmosDataEncryptionKeyProvider(encryptionKeyStoreProvider: null));

            Assert.AreEqual("encryptionKeyStoreProvider", ex.ParamName);
        }

        [TestMethod]
        public void StoreProviderOnly_DefaultTTL_CreatesSuccessfully()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            using CosmosDataEncryptionKeyProvider omitted = new CosmosDataEncryptionKeyProvider(storeProvider);
            using CosmosDataEncryptionKeyProvider nullLiteral = new CosmosDataEncryptionKeyProvider(storeProvider, null);
            using CosmosDataEncryptionKeyProvider defaultLiteral = new CosmosDataEncryptionKeyProvider(storeProvider, default);

            Assert.AreSame(storeProvider, omitted.EncryptionKeyStoreProvider);
            Assert.AreSame(storeProvider, nullLiteral.EncryptionKeyStoreProvider);
            Assert.AreSame(storeProvider, defaultLiteral.EncryptionKeyStoreProvider);
        }

#pragma warning restore CS0618

        #endregion

        #region Dual-provider (EncryptionKeyWrapProvider + EncryptionKeyStoreProvider) constructor

#pragma warning disable CS0618 // Dual-provider ctor is itself obsolete; we still test it for back-compat.

        [TestMethod]
        public void DualProvider_ValidArgs_SetsBothProviders()
        {
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                wrapProvider,
                storeProvider,
                dekPropertiesTimeToLive: TimeSpan.FromMinutes(30));

            Assert.AreSame(wrapProvider, provider.EncryptionKeyWrapProvider);
            Assert.AreSame(storeProvider, provider.EncryptionKeyStoreProvider);
            Assert.IsNotNull(provider.MdeKeyWrapProvider);
            Assert.IsNotNull(provider.DekCache);
        }

        [TestMethod]
        public void DualProvider_NullWrapProvider_ThrowsArgumentNullException()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            ArgumentNullException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                new CosmosDataEncryptionKeyProvider(
                    encryptionKeyWrapProvider: (EncryptionKeyWrapProvider)null,
                    encryptionKeyStoreProvider: storeProvider));

            Assert.AreEqual("encryptionKeyWrapProvider", ex.ParamName);
        }

        [TestMethod]
        public void DualProvider_NullStoreProvider_ThrowsArgumentNullException()
        {
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();

            ArgumentNullException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                new CosmosDataEncryptionKeyProvider(
                    encryptionKeyWrapProvider: wrapProvider,
                    encryptionKeyStoreProvider: null));

            Assert.AreEqual("encryptionKeyStoreProvider", ex.ParamName);
        }

        [TestMethod]
        public void DualProvider_DefaultTTL_CreatesSuccessfully()
        {
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                wrapProvider,
                storeProvider);

            Assert.IsNotNull(provider.DekCache);
        }

#pragma warning restore CS0618

        #endregion

        #region DekCacheOptions factory

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Create_DefaultsAndEmptyOptions_MatchConstructorDefaults(bool useLegacyWrapProvider)
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();
            TestKeyWrapProvider wrapProvider = useLegacyWrapProvider ? new TestKeyWrapProvider() : null;

#pragma warning disable CS0618 // Compare the factories with their released constructors.
            using CosmosDataEncryptionKeyProvider constructor = useLegacyWrapProvider
                ? new CosmosDataEncryptionKeyProvider(wrapProvider, storeProvider)
                : new CosmosDataEncryptionKeyProvider(storeProvider);
#pragma warning restore CS0618

            using CosmosDataEncryptionKeyProvider defaults = useLegacyWrapProvider
                ? CosmosDataEncryptionKeyProvider.Create(wrapProvider, storeProvider)
                : CosmosDataEncryptionKeyProvider.Create(storeProvider);
            using CosmosDataEncryptionKeyProvider emptyOptions = useLegacyWrapProvider
                ? CosmosDataEncryptionKeyProvider.Create(wrapProvider, storeProvider, new DekCacheOptions())
                : CosmosDataEncryptionKeyProvider.Create(storeProvider, new DekCacheOptions());

            TimeSpan defaultLifetime = TimeSpan.FromMinutes(Constants.DekPropertiesDefaultTTLInMinutes);
            await AssertCacheLifetimeAsync(constructor.DekCache, defaultLifetime);
            foreach (CosmosDataEncryptionKeyProvider factory in new[] { defaults, emptyOptions })
            {
                Assert.AreSame(constructor.EncryptionKeyStoreProvider, factory.EncryptionKeyStoreProvider);
                Assert.AreSame(constructor.EncryptionKeyWrapProvider, factory.EncryptionKeyWrapProvider);
                Assert.AreEqual(constructor.PdekCacheTimeToLive, factory.PdekCacheTimeToLive);
                await AssertCacheLifetimeAsync(factory.DekCache, defaultLifetime);
            }
        }

        [TestMethod]
        public void Create_NullOptions_ThrowsArgumentNullException()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            Assert.AreEqual("dekCacheOptions", Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(storeProvider, null)).ParamName);
            Assert.AreEqual("dekCacheOptions", Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(storeProvider, default)).ParamName);
            Assert.AreEqual("dekCacheOptions", Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(new TestKeyWrapProvider(), storeProvider, null)).ParamName);
        }

        [TestMethod]
        public void Create_DefaultOptionsWithNullProviders_ThrowsArgumentNullException()
        {
            Assert.AreEqual("encryptionKeyStoreProvider", Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(null)).ParamName);
            Assert.AreEqual("encryptionKeyWrapProvider", Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(null, new TestEncryptionKeyStoreProvider())).ParamName);
            Assert.AreEqual("encryptionKeyStoreProvider", Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(new TestKeyWrapProvider(), null)).ParamName);
        }

        [TestMethod]
        public void Create_OptionsOverloads_RequireOptionsArgument()
        {
            Func<TestEncryptionKeyStoreProvider, DekCacheOptions, CosmosDataEncryptionKeyProvider> store =
                CosmosDataEncryptionKeyProvider.Create;
            Func<TestKeyWrapProvider, TestEncryptionKeyStoreProvider, DekCacheOptions, CosmosDataEncryptionKeyProvider> hybrid =
                CosmosDataEncryptionKeyProvider.Create;

            Assert.IsFalse(store.Method.GetParameters()[^1].IsOptional);
            Assert.IsFalse(hybrid.Method.GetParameters()[^1].IsOptional);
        }

        [TestMethod]
        public void StoreProviderWithOptions_FullOptions_WiresEverythingThrough()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();
            InMemoryDistributedCache distributedCache = new InMemoryDistributedCache();

            CosmosDataEncryptionKeyProvider provider = CosmosDataEncryptionKeyProvider.Create(
                storeProvider,
                new DekCacheOptions
                {
                    DekPropertiesTimeToLive = TimeSpan.FromMinutes(30),
                    RefreshBeforeExpiry = TimeSpan.FromMinutes(5),
                    DistributedCache = new DistributedCacheOptions
                    {
                        Cache = distributedCache,
                        KeyPrefix = "options-bag-test",
                        EntryLifetime = TimeSpan.FromMinutes(120),
                    },
                });

            Assert.AreSame(storeProvider, provider.EncryptionKeyStoreProvider);
            Assert.IsNotNull(provider.DekCache);
        }

        [TestMethod]
        public void StoreProviderWithOptions_NullProvider_ThrowsArgumentNullException()
        {
            ArgumentNullException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(
                    encryptionKeyStoreProvider: null,
                    dekCacheOptions: new DekCacheOptions()));

            Assert.AreEqual("encryptionKeyStoreProvider", ex.ParamName);
        }

        [TestMethod]
        public void DualProviderWithOptions_NullProviders_ThrowArgumentNullException()
        {
            ArgumentNullException nullWrapProvider = Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(null, new TestEncryptionKeyStoreProvider(), new DekCacheOptions()));
            ArgumentNullException nullStoreProvider = Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(new TestKeyWrapProvider(), null, new DekCacheOptions()));

            Assert.AreEqual("encryptionKeyWrapProvider", nullWrapProvider.ParamName);
            Assert.AreEqual("encryptionKeyStoreProvider", nullStoreProvider.ParamName);
        }

        [TestMethod]
        public void StoreProviderWithOptions_DistributedCacheWithoutPrefix_PropagatesValidationFromDekCache()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();
            InMemoryDistributedCache distributedCache = new InMemoryDistributedCache();

            // Validation lives in DekCache: distributedCache without a prefix is rejected so
            // multiple providers sharing one cache cannot silently collide.
            ArgumentException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(
                    storeProvider,
                    new DekCacheOptions
                    {
                        DistributedCache = new DistributedCacheOptions
                        {
                            Cache = distributedCache,
                            KeyPrefix = null,
                        },
                    }));

            Assert.AreEqual("DistributedCache.KeyPrefix", ex.ParamName);
        }

        [TestMethod]
        public void StoreProviderWithOptions_NoDistributedCache_UsesL1Only()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            // Leaving DistributedCache null disables L2 and uses only the in-memory cache.
            CosmosDataEncryptionKeyProvider provider = CosmosDataEncryptionKeyProvider.Create(
                storeProvider,
                new DekCacheOptions
                {
                });

            Assert.IsNotNull(provider.DekCache);
        }

        [TestMethod]
        public void StoreProviderWithOptions_DistributedCacheOptionsWithoutCache_RejectsConfiguration()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            // A non-null DistributedCache options bag enables L2, so Cache becomes required.
            ArgumentNullException ex = Assert.ThrowsException<ArgumentNullException>(() =>
                CosmosDataEncryptionKeyProvider.Create(
                    storeProvider,
                    new DekCacheOptions
                    {
                        DistributedCache = new DistributedCacheOptions
                        {
                            Cache = null,
                            KeyPrefix = "tenant",
                        },
                    }));

            Assert.AreEqual("DistributedCache.Cache", ex.ParamName);
        }

        [TestMethod]
        // REQ: with the nested DistributedCacheOptions shape, omitting DistributedCache cleanly disables L2.
        // SOURCE: PR #5428 review comment 3271415007.
        public void StoreProviderWithOptions_NoDistributedCache_IgnoresL2EntryLifetimeValidation()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            // EntryLifetime is now nested under DistributedCacheOptions, so leaving DistributedCache
            // null means there is no L2 configuration to validate.
            CosmosDataEncryptionKeyProvider provider = CosmosDataEncryptionKeyProvider.Create(
                storeProvider,
                new DekCacheOptions
                {
                    DekPropertiesTimeToLive = TimeSpan.FromHours(1),
                });

            Assert.IsNotNull(provider.DekCache);
        }

        [TestMethod]
        // REQ: L2-on path still validates entry lifetime > TTL.
        // SOURCE: PR #5428 review comment 3271415007.
        public void StoreProviderWithOptions_WithDistributedCache_RejectsEntryLifetimeShorterThanTtl()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();
            InMemoryDistributedCache distributedCache = new InMemoryDistributedCache();

            ArgumentOutOfRangeException ex = Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
                CosmosDataEncryptionKeyProvider.Create(
                    storeProvider,
                    new DekCacheOptions
                    {
                        DekPropertiesTimeToLive = TimeSpan.FromHours(1),
                        DistributedCache = new DistributedCacheOptions
                        {
                            Cache = distributedCache,
                            KeyPrefix = "tenant",
                            EntryLifetime = TimeSpan.FromMinutes(30),
                        },
                    }));

            Assert.AreEqual("DistributedCache.EntryLifetime", ex.ParamName);
        }

        #endregion

        #region DekCache integration — distributed cache is actually wired through

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Create_DistributedCacheIsWiredToDekCache(bool useLegacyWrapProvider)
        {
            InMemoryDistributedCache distributedCache = new InMemoryDistributedCache();
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();
            TestKeyWrapProvider wrapProvider = useLegacyWrapProvider ? new TestKeyWrapProvider() : null;
            DekCacheOptions options = new DekCacheOptions
            {
                DekPropertiesTimeToLive = TimeSpan.FromMinutes(30),
                DistributedCache = new DistributedCacheOptions
                {
                    Cache = distributedCache,
                    KeyPrefix = "test-dek",
                },
            };

            using CosmosDataEncryptionKeyProvider provider = useLegacyWrapProvider
                ? CosmosDataEncryptionKeyProvider.Create(wrapProvider, storeProvider, options)
                : CosmosDataEncryptionKeyProvider.Create(storeProvider, options);
            Assert.AreSame(wrapProvider, provider.EncryptionKeyWrapProvider);
            Assert.AreSame(storeProvider, provider.EncryptionKeyStoreProvider);
            await AssertCacheLifetimeAsync(provider.DekCache, options.DekPropertiesTimeToLive.Value);

            int fetchCount = 0;
            DataEncryptionKeyProperties props = await provider.DekCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) =>
                {
                    fetchCount++;
                    return Task.FromResult(CreateDekProperties(id));
                },
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);

            Assert.AreEqual(1, fetchCount);
            await provider.DekCache.WhenAllPendingWritesAsync();

            // A peer DekCache sharing the same L2 (simulating a second process / cold L1) must
            // read the populated entry without invoking its fetcher.
            DekCache peerCache = new DekCache(
                new DekCacheOptions
                {
                    DekPropertiesTimeToLive = TimeSpan.FromMinutes(30),
                    DistributedCache = new DistributedCacheOptions
                    {
                        Cache = distributedCache,
                        KeyPrefix = "test-dek",
                    },
                }
            );
            int peerFetchCount = 0;
            DataEncryptionKeyProperties peerProps = await peerCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) =>
                {
                    peerFetchCount++;
                    return Task.FromResult(CreateDekProperties(id));
                },
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);

            Assert.AreEqual(0, peerFetchCount, "Peer cache must read L2 without invoking its fetcher.");
            Assert.AreEqual(props.Id, peerProps.Id);
        }

        [TestMethod]
        public async Task StoreProvider_DistributedCacheFailure_ContinuesOperation()
        {
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            Mock<IDistributedCache> mockCache = new Mock<IDistributedCache>();
            mockCache.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((byte[])null);
            mockCache.Setup(x => x.SetAsync(
                    It.IsAny<string>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<DistributedCacheEntryOptions>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Cache unavailable"));

            CosmosDataEncryptionKeyProvider provider = CosmosDataEncryptionKeyProvider.Create(
                storeProvider,
                new DekCacheOptions
                {
                    DekPropertiesTimeToLive = TimeSpan.FromMinutes(30),
                    DistributedCache = new DistributedCacheOptions
                    {
                        Cache = mockCache.Object,
                        KeyPrefix = "test-dek",
                    },
                });

            // Should not throw even though distributed cache fails.
            DataEncryptionKeyProperties result = await provider.DekCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) => Task.FromResult(CreateDekProperties(id)),
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual("dek1", result.Id);
        }

#pragma warning disable CS0618 // Wrap-provider ctor is obsolete; we still smoke-test memory-cache behaviour for back-compat.

        [TestMethod]
        public async Task WrapProvider_WithoutDistributedCache_MemoryCacheHonored()
        {
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                wrapProvider,
                dekPropertiesTimeToLive: TimeSpan.FromMinutes(30));

            int fetchCount = 0;
            await provider.DekCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) =>
                {
                    fetchCount++;
                    return Task.FromResult(CreateDekProperties(id));
                },
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);
            Assert.AreEqual(1, fetchCount);

            await provider.DekCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) =>
                {
                    fetchCount++;
                    return Task.FromResult(CreateDekProperties(id));
                },
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);
            Assert.AreEqual(1, fetchCount, "Memory cache must serve the second call.");
        }

        [TestMethod]
        public async Task DualProvider_WithoutDistributedCache_MemoryCacheHonored()
        {
            // Same as WrapProvider_WithoutDistributedCache_MemoryCacheHonored, via the dual ctor.
            TestKeyWrapProvider wrapProvider = new TestKeyWrapProvider();
            TestEncryptionKeyStoreProvider storeProvider = new TestEncryptionKeyStoreProvider();

            CosmosDataEncryptionKeyProvider provider = new CosmosDataEncryptionKeyProvider(
                wrapProvider,
                storeProvider,
                dekPropertiesTimeToLive: TimeSpan.FromMinutes(30));

            int fetchCount = 0;
            await provider.DekCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) =>
                {
                    fetchCount++;
                    return Task.FromResult(CreateDekProperties(id));
                },
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);
            Assert.AreEqual(1, fetchCount);

            await provider.DekCache.GetOrAddDekPropertiesAsync(
                "dek1",
                (id, ctx, ct) =>
                {
                    fetchCount++;
                    return Task.FromResult(CreateDekProperties(id));
                },
                CosmosDiagnosticsContext.Create(null),
                CancellationToken.None);
            Assert.AreEqual(1, fetchCount, "Memory cache must serve the second call.");
        }

#pragma warning restore CS0618

        #endregion

        #region Helpers

        private static async Task AssertCacheLifetimeAsync(DekCache cache, TimeSpan expectedLifetime)
        {
            const string id = "ttl-test";
            DateTime earliestExpiry = DateTime.UtcNow + expectedLifetime;
            cache.SetDekProperties(id, CreateDekProperties(id));
            DateTime latestExpiry = DateTime.UtcNow + expectedLifetime;

            CachedDekProperties cached = await cache.DekPropertiesCache.GetAsync(
                id,
                null,
                () => throw new InvalidOperationException("The properties should already be cached."),
                CancellationToken.None);
            Assert.IsTrue(
                cached.ServerPropertiesExpiryUtc >= earliestExpiry && cached.ServerPropertiesExpiryUtc <= latestExpiry,
                $"Expected cache expiry between {earliestExpiry:O} and {latestExpiry:O}; got {cached.ServerPropertiesExpiryUtc:O}.");
        }

        private static DataEncryptionKeyProperties CreateDekProperties(string id)
        {
            return new DataEncryptionKeyProperties(
                id,
                "AEAD_AES_256_CBC_HMAC_SHA256",
                new byte[] { 1, 2, 3 },
                new EncryptionKeyWrapMetadata("test", "test", "RSA-OAEP", "test"),
                DateTime.UtcNow);
        }

        /// <summary>
        /// Minimal test implementation of the obsolete EncryptionKeyWrapProvider.
        /// </summary>
#pragma warning disable CS0618 // Type or member is obsolete
        private class TestKeyWrapProvider : EncryptionKeyWrapProvider
        {
            public override Task<EncryptionKeyUnwrapResult> UnwrapKeyAsync(
                byte[] wrappedKey,
                EncryptionKeyWrapMetadata metadata,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new EncryptionKeyUnwrapResult(wrappedKey, TimeSpan.FromMinutes(60)));
            }

            public override Task<EncryptionKeyWrapResult> WrapKeyAsync(
                byte[] key,
                EncryptionKeyWrapMetadata metadata,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new EncryptionKeyWrapResult(key, metadata));
            }
        }
#pragma warning restore CS0618

        #endregion
    }
}
