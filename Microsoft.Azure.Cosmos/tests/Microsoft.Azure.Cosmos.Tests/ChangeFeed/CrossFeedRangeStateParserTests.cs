//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.ChangeFeed
{
    using System;
    using System.Collections.Generic;
    using Microsoft.Azure.Cosmos.ChangeFeed;
    using Microsoft.Azure.Cosmos.ChangeFeed.Pagination;
    using Microsoft.Azure.Cosmos.Pagination;
    using Microsoft.Azure.Cosmos.ReadFeed;
    using Microsoft.Azure.Cosmos.ReadFeed.Pagination;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public sealed class CrossFeedRangeStateParserTests
    {
        [TestMethod]
        public void ChangeFeedCrossFeedRangeStateEmptyArrayIsParseFailure()
        {
            ChangeFeedCrossFeedRangeState state = ChangeFeedCrossFeedRangeState.CreateFromBeginning();
            Assert.IsTrue(
                ChangeFeedCrossFeedRangeState.TryParse(state.ToString(), out ChangeFeedCrossFeedRangeState roundTripped));
            Assert.AreEqual(state.ToString(), roundTripped.ToString());

            Assert.IsTrue(ChangeFeedCrossFeedRangeState.Monadic.Parse("[]").Failed);
            Assert.IsInstanceOfType(
                ChangeFeedCrossFeedRangeState.Monadic.Parse("[]").Exception.InnerException,
                typeof(FormatException));
            Assert.IsFalse(ChangeFeedCrossFeedRangeState.TryParse("[]", out state));
            AssertParseThrowsFormatException(
                () => ChangeFeedCrossFeedRangeState.Parse("[]"));

            Assert.ThrowsException<ArgumentNullException>(
                () => ChangeFeedCrossFeedRangeState.Parse(null));
            Assert.IsFalse(ChangeFeedCrossFeedRangeState.TryParse("{}", out state));
        }

        [TestMethod]
        public void ReadFeedCrossFeedRangeStateEmptyArrayIsParseFailure()
        {
            ReadFeedCrossFeedRangeState state = ReadFeedCrossFeedRangeState.CreateFromBeginning();
            Assert.IsTrue(
                ReadFeedCrossFeedRangeState.TryParse(state.ToString(), out ReadFeedCrossFeedRangeState roundTripped));
            Assert.AreEqual(state.ToString(), roundTripped.ToString());

            Assert.IsTrue(ReadFeedCrossFeedRangeState.Monadic.Parse("[]").Failed);
            Assert.IsInstanceOfType(
                ReadFeedCrossFeedRangeState.Monadic.Parse("[]").Exception.InnerException,
                typeof(FormatException));
            Assert.IsFalse(ReadFeedCrossFeedRangeState.TryParse("[]", out state));
            AssertParseThrowsFormatException(
                () => ReadFeedCrossFeedRangeState.Parse("[]"));

            Assert.ThrowsException<ArgumentNullException>(
                () => ReadFeedCrossFeedRangeState.Parse(null));
            Assert.IsFalse(ReadFeedCrossFeedRangeState.TryParse("{}", out state));
        }

        [TestMethod]
        public void CrossFeedRangeStateConstructorsPreserveEmptyStateRejection()
        {
            Assert.ThrowsException<ArgumentException>(
                () => new ChangeFeedCrossFeedRangeState(new List<FeedRangeState<ChangeFeedState>>()));
            Assert.ThrowsException<ArgumentException>(
                () => new ReadFeedCrossFeedRangeState(new List<FeedRangeState<ReadFeedState>>()));
        }

        private static void AssertParseThrowsFormatException(Action parse)
        {
            try
            {
                parse();
                Assert.Fail("Expected parsing to throw.");
            }
            catch (Exception exception)
            {
                Assert.IsInstanceOfType(
                    CrossFeedRangeStateParserTests.FindInnerException<FormatException>(exception),
                    typeof(FormatException));
            }
        }

        private static Exception FindInnerException<TException>(Exception exception)
            where TException : Exception
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is TException)
                {
                    return current;
                }
            }

            return null;
        }
    }
}
