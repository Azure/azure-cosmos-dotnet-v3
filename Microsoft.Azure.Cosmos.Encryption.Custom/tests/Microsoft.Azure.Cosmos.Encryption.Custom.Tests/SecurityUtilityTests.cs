//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Tests
{
    using System;
    using System.Linq;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class SecurityUtilityTests
    {
        [TestMethod]
        public void CompareBytes_EqualBuffers_ReturnsTrue()
        {
            byte[] a = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            byte[] b = (byte[])a.Clone();

            Assert.IsTrue(SecurityUtility.CompareBytes(a, b, 0, a.Length));
        }

        [TestMethod]
        public void CompareBytes_SingleByteDifference_AtEveryPosition_ReturnsFalse()
        {
            byte[] a = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

            for (int pos = 0; pos < a.Length; pos++)
            {
                byte[] b = (byte[])a.Clone();
                b[pos] ^= 0xFF;

                Assert.IsFalse(
                    SecurityUtility.CompareBytes(a, b, 0, a.Length),
                    $"A difference at position {pos} must be rejected.");
            }
        }

        [TestMethod]
        public void CompareBytes_Buffer1ShorterThanLength_ReturnsFalse_EvenWhenPrefixMatches()
        {
            byte[] a = new byte[] { 1, 2, 3 };
            byte[] b = new byte[] { 1, 2, 3, 4, 5 };

            Assert.IsFalse(SecurityUtility.CompareBytes(a, b, 0, b.Length));
        }

        [TestMethod]
        public void CompareBytes_Buffer2RangeTooShort_ReturnsFalse()
        {
            byte[] a = new byte[] { 1, 2, 3, 4 };
            byte[] b = new byte[] { 0, 1, 2 };

            Assert.IsFalse(SecurityUtility.CompareBytes(a, b, 1, 4));
        }

        [TestMethod]
        public void CompareBytes_WithOffset_ComparesCorrectSlice()
        {
            byte[] a = new byte[] { 10, 20, 30, 40, 50 };
            byte[] b = new byte[] { 99, 10, 20, 30, 40, 60 };

            Assert.IsTrue(SecurityUtility.CompareBytes(a, b, 1, 4));
            Assert.IsFalse(SecurityUtility.CompareBytes(a, b, 0, 4));
        }

        [DataTestMethod]
        [DataRow(0, -1, false)]
        [DataRow(-1, 0, false)]
        [DataRow(4, 0, false)]
        [DataRow(3, 0, true)]
        [DataRow(3, 1, false)]
        [DataRow(1, 2, true)]
        public void CompareBytes_SliceAtBoundary_ReturnsExpectedResult(int offset, int length, bool expected)
        {
            byte[] a = new byte[] { 10, 20, 99 };
            byte[] b = new byte[] { 0, 10, 20 };

            Assert.AreEqual(expected, SecurityUtility.CompareBytes(a, b, offset, length));
        }

        [TestMethod]
        public void CompareBytes_EmptyBuffers_ReturnsTrue()
        {
            Assert.IsTrue(SecurityUtility.CompareBytes(Array.Empty<byte>(), Array.Empty<byte>(), 0, 0));
        }

        [TestMethod]
        public void CompareBytes_NullBuffer_ReturnsFalse()
        {
            Assert.IsFalse(SecurityUtility.CompareBytes(null, new byte[4], 0, 4));
            Assert.IsFalse(SecurityUtility.CompareBytes(new byte[4], null, 0, 4));
        }
    }
}
