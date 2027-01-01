//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Query.Pipeline
{
    using System;
    using System.Collections.Generic;
    using System.Reflection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Key = Microsoft.Azure.Cosmos.Query.Core.Pipeline.CrossPartition.HybridSearch.HybridSearchStatisticsCacheKey;

    [TestClass]
    public class HybridSearchStatisticsCacheKeyTests
    {
        public TestContext TestContext { get; set; }

        [TestMethod]
        public void KindsIdentifyDistinctScalarStatistics()
        {
            Key documentCount = Key.CreateTotalDocumentCount("rid", "etag");
            Key wordCount = Key.CreateDocumentPathWordCount("rid", "etag", new[] { "text" });
            Key hitCount = Key.CreateDocumentPathTermHitCount("rid", "etag", new[] { "text" }, "run", null);
            Assert.AreNotEqual(documentCount, wordCount);
            Assert.AreNotEqual(documentCount, hitCount);
            Assert.AreNotEqual(wordCount, hitCount);
        }

        [TestMethod]
        public void EveryKindIncludesOrdinalContainerIdentity()
        {
            List<KeyKindTestCase> testCases = new List<KeyKindTestCase>
            {
                new KeyKindTestCase("Document count", Key.CreateTotalDocumentCount),
                new KeyKindTestCase("Path word count", (rid, etag) => Key.CreateDocumentPathWordCount(rid, etag, new[] { "text" })),
                new KeyKindTestCase("Term hit count", (rid, etag) => Key.CreateDocumentPathTermHitCount(rid, etag, new[] { "text" }, "run", null)),
            };

            for (int index = 0; index < testCases.Count; index++)
            {
                KeyKindTestCase testCase = testCases[index];
                this.TestContext.WriteLine($"Case {index}: {testCase.Name}, RID=rid, ETag=etag");
                Func<string, string, Key> create = testCase.Create;
                Key key = create("rid", "etag");
                Key equal = create("rid", "etag");
                Assert.AreEqual(key, equal);
                Assert.AreEqual(key.GetHashCode(), equal.GetHashCode());
                Assert.IsTrue(key.Equals((object)equal));
                Assert.AreNotEqual(key, create("other", "etag"));
                Assert.AreNotEqual(key, create("RID", "etag"));
                Assert.AreNotEqual(key, create("rid", "other"));
                Assert.AreNotEqual(key, create("rid", "ETAG"));
                Assert.IsFalse(key.Equals(null));
                Assert.IsFalse(key.Equals(new object()));
            }
        }

        [TestMethod]
        public void PathsUseStructuralEqualityAndPreserveSegmentBoundaries()
        {
            Key key = Key.CreateDocumentPathWordCount("rid", "etag", new[] { "author", "bio" });
            Key equal = Key.CreateDocumentPathWordCount("rid", "etag", new List<string> { "author", "bio" });
            Assert.AreEqual(key, equal);
            Assert.AreEqual(key.GetHashCode(), equal.GetHashCode());
            Assert.AreNotEqual(key, Key.CreateDocumentPathWordCount("rid", "etag", new[] { "author/bio" }));
            Assert.AreNotEqual(key, Key.CreateDocumentPathWordCount("rid", "etag", new[] { "bio", "author" }));
            Assert.AreNotEqual(key, Key.CreateDocumentPathWordCount("rid", "etag", new[] { "Author", "bio" }));
            Assert.AreNotEqual(key, Key.CreateDocumentPathWordCount("rid", "etag", new[] { "author", "Bio" }));
            Assert.AreNotEqual(key, Key.CreateDocumentPathWordCount("rid", "etag", new[] { "author" }));
            Assert.AreNotEqual(key, Key.CreateDocumentPathWordCount("rid", "etag", new[] { "author", "bio", "" }));
        }

        [TestMethod]
        public void HitCountsIncludeExactTermAndDistance()
        {
            string[] path = { "text" };
            Key key = Key.CreateDocumentPathTermHitCount("rid", "etag", path, "United States", null);
            Assert.AreEqual(key, Key.CreateDocumentPathTermHitCount("rid", "etag", path, "United States", null));
            Assert.AreNotEqual(key, Key.CreateDocumentPathTermHitCount("rid", "etag", path, "united states", null));
            Assert.AreNotEqual(key, Key.CreateDocumentPathTermHitCount("rid", "etag", path, "United", null));
            Assert.AreNotEqual(key, Key.CreateDocumentPathTermHitCount("rid", "etag", path, "United States", 0));
            Assert.AreNotEqual(
                Key.CreateDocumentPathTermHitCount("rid", "etag", path, "run", 1),
                Key.CreateDocumentPathTermHitCount("rid", "etag", path, "run", 2));
            Assert.AreEqual(
                Key.CreateDocumentPathTermHitCount("rid", "etag", path, "", int.MaxValue),
                Key.CreateDocumentPathTermHitCount("rid", "etag", path, "", int.MaxValue));
        }

        [TestMethod]
        public void KeysDoNotExposeIdentityInToString()
        {
            Key hitCount = Key.CreateDocumentPathTermHitCount("private-rid", "etag", new[] { "text" }, "private-search-text", 2);
            Assert.IsFalse(hitCount.ToString().Contains("private-search-text"));
            Assert.IsFalse(hitCount.ToString().Contains("private-rid"));
        }

        [TestMethod]
        public void HashBucketCollisionsCompareFullIdentity()
        {
            Dictionary<Key, long> values = new Dictionary<Key, long>(new CollidingComparer())
            {
                [Key.CreateTotalDocumentCount("rid", "etag")] = 10,
                [Key.CreateDocumentPathWordCount("rid", "etag", new[] { "text" })] = 100,
                [Key.CreateDocumentPathTermHitCount("rid", "etag", new[] { "text" }, "run", null)] = 2,
            };
            Assert.AreEqual(3, values.Count);
            Assert.AreEqual(10L, values[Key.CreateTotalDocumentCount("rid", "etag")]);
            Assert.AreEqual(100L, values[Key.CreateDocumentPathWordCount("rid", "etag", new[] { "text" })]);
            Assert.AreEqual(2L, values[Key.CreateDocumentPathTermHitCount("rid", "etag", new[] { "text" }, "run", null)]);
        }

        [TestMethod]
        public void FactoriesRejectNullRequiredArguments()
        {
            string[] path = { "text" };
            List<NullArgumentTestCase> testCases = new List<NullArgumentTestCase>
            {
                new NullArgumentTestCase("containerResourceId", () => Key.CreateTotalDocumentCount(null, "etag")),
                new NullArgumentTestCase("containerETag", () => Key.CreateTotalDocumentCount("rid", null)),
                new NullArgumentTestCase("containerResourceId", () => Key.CreateDocumentPathWordCount(null, "etag", path)),
                new NullArgumentTestCase("containerETag", () => Key.CreateDocumentPathWordCount("rid", null, path)),
                new NullArgumentTestCase("path", () => Key.CreateDocumentPathWordCount("rid", "etag", null)),
                new NullArgumentTestCase("containerResourceId", () => Key.CreateDocumentPathTermHitCount(null, "etag", path, "run", null)),
                new NullArgumentTestCase("containerETag", () => Key.CreateDocumentPathTermHitCount("rid", null, path, "run", null)),
                new NullArgumentTestCase("path", () => Key.CreateDocumentPathTermHitCount("rid", "etag", null, "run", null)),
                new NullArgumentTestCase("term", () => Key.CreateDocumentPathTermHitCount("rid", "etag", path, null, null)),
            };

            for (int index = 0; index < testCases.Count; index++)
            {
                NullArgumentTestCase testCase = testCases[index];
                this.TestContext.WriteLine($"Case {index}: null {testCase.ParameterName}");
                ArgumentNullException exception = Assert.ThrowsException<ArgumentNullException>(() => testCase.Create(), $"Case {index}");
                Assert.AreEqual(testCase.ParameterName, exception.ParamName, $"Case {index}");
            }

            Assert.AreEqual(
                Key.CreateDocumentPathTermHitCount("rid", "etag", path, "run", null),
                Key.CreateDocumentPathTermHitCount("rid", "etag", path, "run", null),
                "A null distance is optional.");
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void EveryKindIncludesNormalizedStatisticsTargetRanges(int kind)
        {
            Key.StatisticsTargetRanges split = new (new[]
            {
                CreateRange("BB", "FF"),
                CreateRange("", "AA"),
                CreateRange("AA", "BB"),
            });
            Key merged = CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { FeedRangeEpk.FullRange }));
            Key equivalent = CreateRangeScopedKey(kind, split);
            Assert.AreEqual(merged, equivalent);
            Assert.AreEqual(merged.GetHashCode(), equivalent.GetHashCode());

            Key[] globalKeys =
            {
                Key.CreateTotalDocumentCount("rid", "etag"),
                Key.CreateDocumentPathWordCount("rid", "etag", new[] { "text" }),
                Key.CreateDocumentPathTermHitCount("rid", "etag", new[] { "text" }, "run", null),
            };
            Assert.AreEqual(globalKeys[kind], CreateRangeScopedKey(kind, null));
            Assert.AreEqual(globalKeys[kind].GetHashCode(), CreateRangeScopedKey(kind, null).GetHashCode());
            Assert.AreNotEqual(globalKeys[kind], merged);
            Assert.AreNotEqual(merged, CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { CreateRange("0", "FF") })));
            Assert.AreNotEqual(merged, CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { CreateRange("", "AA") })));
            Assert.AreNotEqual(merged, CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { CreateRange("", "FF", isMaxInclusive: true) })));

            Key gapped = CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { CreateRange("", "AA"), CreateRange("BB", "FF") }));
            Assert.AreNotEqual(merged, gapped);
            Dictionary<Key, int> values = new (new CollidingComparer())
            {
                [globalKeys[kind]] = 1,
                [merged] = 2,
                [gapped] = 3,
            };
            Assert.AreEqual(3, values.Count);
            Assert.AreEqual(1, values[CreateRangeScopedKey(kind, null)]);
            Assert.AreEqual(2, values[equivalent]);
            Assert.AreEqual(3, values[CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { CreateRange("BB", "FF"), CreateRange("", "AA") }))]);
        }

        [TestMethod]
        public void NormalizationPreservesGapsAndExactBoundaries()
        {
            Key.StatisticsTargetRanges split = new (new[]
            {
                CreateRange("DD", "FF"),
                CreateRange("AA", "BB"),
                CreateRange("CC", "DD"),
                CreateRange("0", "AA"),
            });
            Key.StatisticsTargetRanges merged = new (new[] { CreateRange("0", "BB"), CreateRange("CC", "FF") });
            Assert.AreEqual(merged, split);
            Assert.AreEqual(merged.GetHashCode(), split.GetHashCode());
            Assert.AreNotEqual(merged, new Key.StatisticsTargetRanges(new[] { CreateRange("0", "FF") }));
            Assert.AreNotEqual(merged, new Key.StatisticsTargetRanges(new[] { CreateRange("00", "BB"), CreateRange("CC", "FF") }));
            Assert.AreNotEqual(merged, new Key.StatisticsTargetRanges(new[] { CreateRange("0", "BB"), CreateRange("cc", "ff") }));
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void RangeHashCollisionsCompareFullIdentity(int kind)
        {
            Key.StatisticsTargetRanges first = new (new[] { CreateRange("0", "AA"), CreateRange("BB", "FF") });
            Key.StatisticsTargetRanges second = new (new[] { CreateRange("0", "AA"), CreateRange("CC", "FF") });
            FieldInfo hashCodeField = typeof(Key.StatisticsTargetRanges).GetField("hashCode", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(hashCodeField);
            hashCodeField.SetValue(second, first.GetHashCode());

            Key firstKey = CreateRangeScopedKey(kind, first);
            Key secondKey = CreateRangeScopedKey(kind, second);
            Assert.AreEqual(firstKey.GetHashCode(), secondKey.GetHashCode());
            Assert.AreNotEqual(first, second);
            Assert.AreNotEqual(firstKey, secondKey);
            Dictionary<Key, int> values = new () { [firstKey] = 1, [secondKey] = 2 };
            Assert.AreEqual(2, values.Count);
            Assert.AreEqual(1, values[firstKey]);
            Assert.AreEqual(2, values[secondKey]);
        }

        [TestMethod]
        public void NonCoalescibleRangesRetainExactIdentity()
        {
            (string Name, FeedRangeEpk Range)[] cases =
            {
                ("Duplicate", CreateRange("10", "20")),
                ("Overlap", CreateRange("18", "FF")),
                ("Inclusive upper bound", CreateRange("20", "FF", isMaxInclusive: true)),
                ("Empty interval", CreateRange("30", "30")),
                ("Reversed interval", CreateRange("40", "30")),
            };

            foreach ((string name, FeedRangeEpk range) in cases)
            {
                this.TestContext.WriteLine(name);
                FeedRangeEpk[] input = { CreateRange("0", "10"), CreateRange("10", "20"), range };
                Key.StatisticsTargetRanges identity = new (input);
                Array.Reverse(input);
                Key.StatisticsTargetRanges reordered = new (input);
                Assert.AreEqual(identity, reordered, name);
                Assert.AreEqual(identity.GetHashCode(), reordered.GetHashCode(), name);
                Assert.AreNotEqual(identity, new Key.StatisticsTargetRanges(new[] { CreateRange("0", "20"), range }), name);
                Assert.AreNotEqual(identity, new Key.StatisticsTargetRanges(new[] { CreateRange("0", "FF") }), name);
            }
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void RangeIdentitySnapshotsTheInputWithoutMutatingIt(int kind)
        {
            FeedRangeEpk[] original = { CreateRange("AA", "FF"), CreateRange("", "AA") };
            List<FeedRangeEpk> input = new (original);
            Key key = CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(input));
            int hashCode = key.GetHashCode();
            Dictionary<Key, int> values = new () { [key] = 42 };
            CollectionAssert.AreEqual(original, input);

            input.Clear();
            input.Add(CreateRange("", "AA"));

            Assert.AreEqual(hashCode, key.GetHashCode());
            Assert.AreEqual(42, values[CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(new[] { FeedRangeEpk.FullRange }))]);
            Assert.AreNotEqual(key, CreateRangeScopedKey(kind, new Key.StatisticsTargetRanges(input)));
        }

        [TestMethod]
        public void RangeIdentityRejectsNullInputsAndKeepsEmptyLocalDistinctFromGlobal()
        {
            ArgumentNullException nullList = Assert.ThrowsException<ArgumentNullException>(() => new Key.StatisticsTargetRanges(null));
            Assert.AreEqual("ranges", nullList.ParamName);
            ArgumentException nullElement = Assert.ThrowsException<ArgumentException>(() => new Key.StatisticsTargetRanges(new FeedRangeEpk[] { null }));
            Assert.AreEqual("ranges", nullElement.ParamName);

            Key.StatisticsTargetRanges empty = new (Array.Empty<FeedRangeEpk>());
            Assert.AreEqual(empty, new Key.StatisticsTargetRanges(new List<FeedRangeEpk>()));
            Assert.AreEqual(empty.GetHashCode(), new Key.StatisticsTargetRanges(Array.Empty<FeedRangeEpk>()).GetHashCode());
            Assert.IsFalse(empty.Equals(null));
            Assert.IsFalse(empty.Equals(new object()));
            Assert.AreNotEqual(Key.CreateTotalDocumentCount("rid", "etag"), Key.CreateTotalDocumentCount("rid", "etag", empty));
        }

        private static FeedRangeEpk CreateRange(string min, string max, bool isMaxInclusive = false)
        {
            return new FeedRangeEpk(new Documents.Routing.Range<string>(min, max, isMinInclusive: true, isMaxInclusive: isMaxInclusive));
        }

        private static Key CreateRangeScopedKey(int kind, Key.StatisticsTargetRanges ranges)
        {
            return kind switch
            {
                0 => Key.CreateTotalDocumentCount("rid", "etag", ranges),
                1 => Key.CreateDocumentPathWordCount("rid", "etag", new[] { "text" }, ranges),
                2 => Key.CreateDocumentPathTermHitCount("rid", "etag", new[] { "text" }, "run", null, ranges),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
        }

        private readonly struct NullArgumentTestCase
        {
            public NullArgumentTestCase(string parameterName, Func<Key> create)
            {
                this.ParameterName = parameterName;
                this.Create = create;
            }

            public string ParameterName { get; }

            public Func<Key> Create { get; }
        }

        private readonly struct KeyKindTestCase
        {
            public KeyKindTestCase(string name, Func<string, string, Key> create)
            {
                this.Name = name;
                this.Create = create;
            }

            public string Name { get; }

            public Func<string, string, Key> Create { get; }
        }

        private sealed class CollidingComparer : IEqualityComparer<Key>
        {
            public bool Equals(Key left, Key right) => left.Equals(right);

            public int GetHashCode(Key key) => 0;
        }
    }
}
