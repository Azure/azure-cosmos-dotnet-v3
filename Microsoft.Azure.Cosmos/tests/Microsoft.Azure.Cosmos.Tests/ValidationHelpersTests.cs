//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class ValidationHelpersTest
    {
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void TestIsValidConsistencyLevelOverwrite_AllCombinations(
            bool isValidConsistencyLevelOverwrite)
        {
            ConsistencyLevel[] allConsistencies = Enum.GetValues<ConsistencyLevel>();

            // All overrides when target is 'Strong' are VALID
            ConsistencyLevel desiredConsistencyLevel = ConsistencyLevel.Strong;
            foreach (ConsistencyLevel backendConsistencyLevel in allConsistencies)
            {
                if (backendConsistencyLevel == desiredConsistencyLevel)
                {
                    continue;
                }

                foreach (KeyValuePair<Documents.OperationType, bool> entry in ValidationHelpersTest.GetPerOperationExpectations())
                {
                    bool result = ValidationHelpers.IsValidConsistencyLevelOverwrite(backendConsistencyLevel,
                        desiredConsistencyLevel,
                        isValidConsistencyLevelOverwrite,
                        (Documents.OperationType)entry.Key,
                        Documents.ResourceType.Document);

                    Assert.AreEqual(isValidConsistencyLevelOverwrite && entry.Value, result,
                        $"({isValidConsistencyLevelOverwrite}, {backendConsistencyLevel}, {desiredConsistencyLevel}) ({entry.Key}, {entry.Value})");
                }
            }
        }

        [TestMethod]
        [DataRow(ConsistencyLevel.Eventual, ConsistencyLevel.BoundedStaleness)]
        [DataRow(ConsistencyLevel.ConsistentPrefix, ConsistencyLevel.BoundedStaleness)]
        [DataRow(ConsistencyLevel.Session, ConsistencyLevel.BoundedStaleness)]
        public void TestIsValidConsistencyLevelOverwrite_BoundedPromotionsRejected(
            ConsistencyLevel backendConsistencyLevel,
            ConsistencyLevel desiredConsistencyLevel)
        {
            foreach (KeyValuePair<Documents.OperationType, bool> entry in ValidationHelpersTest.GetPerOperationExpectations())
            {
                bool result = ValidationHelpers.IsValidConsistencyLevelOverwrite(backendConsistencyLevel,
                    desiredConsistencyLevel,
                    true,
                    (Documents.OperationType)entry.Key,
                    Documents.ResourceType.Document);

                Assert.AreEqual(false, result,
                    $"({backendConsistencyLevel}, {desiredConsistencyLevel}) ({entry.Key}, {entry.Value})");
            }
        }

        [TestMethod]
        public void TestIsValidConsistencyLevelOverwrite_FullMatrixWithoutLocalQuorum()
        {
            // Rows: account (backend) level; columns: desired level. Order: Strong, BoundedStaleness, Session, Eventual, ConsistentPrefix.
            // A request may only weaken the account level. Session/Eventual/ConsistentPrefix accounts are interchangeable among themselves,
            // so Session is accepted as the desired level on Eventual and ConsistentPrefix accounts (locked in as current behavior).
            ConsistencyLevel[] order = new[]
            {
                ConsistencyLevel.Strong, ConsistencyLevel.BoundedStaleness, ConsistencyLevel.Session, ConsistencyLevel.Eventual, ConsistencyLevel.ConsistentPrefix
            };
            bool[,] expected = new bool[,]
            {
                // desired:  Strong  Bounded Session Eventual Prefix
                /* Strong  */ { true,  true,  true,  true,  true },
                /* Bounded */ { false, true,  true,  true,  true },
                /* Session */ { false, false, true,  true,  true },
                /* Eventual*/ { false, false, true,  true,  true },
                /* Prefix  */ { false, false, true,  true,  true },
            };

            int checkedCells = 0;
            for (int b = 0; b < order.Length; b++)
            {
                for (int d = 0; d < order.Length; d++)
                {
                    foreach (Documents.OperationType operationType in new[] { Documents.OperationType.Read, Documents.OperationType.Create })
                    {
                        bool result = ValidationHelpers.IsValidConsistencyLevelOverwrite(
                            order[b], order[d], false, operationType, Documents.ResourceType.Document);
                        Assert.AreEqual(expected[b, d], result, $"backend={order[b]} desired={order[d]} op={operationType}");
                        checkedCells++;
                    }
                }
            }

            Assert.AreEqual(50, checkedCells);
        }

        [TestMethod]
        [DataRow((int)Documents.OperationType.Read, (int)Documents.ResourceType.Document, true, DisplayName = "Doc Read upgraded")]
        [DataRow((int)Documents.OperationType.Query, (int)Documents.ResourceType.Document, true, DisplayName = "Doc Query upgraded")]
        [DataRow((int)Documents.OperationType.ReadFeed, (int)Documents.ResourceType.Document, true, DisplayName = "Doc ReadFeed upgraded")]
        [DataRow((int)Documents.OperationType.Create, (int)Documents.ResourceType.Document, false, DisplayName = "Doc Create not upgraded")]
        [DataRow((int)Documents.OperationType.Read, (int)Documents.ResourceType.Collection, false, DisplayName = "Collection Read not upgraded")]
        [DataRow((int)Documents.OperationType.Read, (int)Documents.ResourceType.Database, false, DisplayName = "Database Read not upgraded")]
        public void TestIsValidConsistencyLevelOverwrite_LocalQuorumOnlyUpgradesStrongDocumentReads(int operationType, int resourceType, bool expectedWithFlag)
        {
            foreach (ConsistencyLevel backend in new[] { ConsistencyLevel.Eventual, ConsistencyLevel.ConsistentPrefix })
            {
                Assert.AreEqual(
                    expectedWithFlag,
                    ValidationHelpers.IsValidConsistencyLevelOverwrite(backend, ConsistencyLevel.Strong, true, (Documents.OperationType)operationType, (Documents.ResourceType)resourceType),
                    $"flag=true backend={backend}");

                // Negative control: without the flag, Strong over a weaker account is always rejected.
                Assert.IsFalse(
                    ValidationHelpers.IsValidConsistencyLevelOverwrite(backend, ConsistencyLevel.Strong, false, (Documents.OperationType)operationType, (Documents.ResourceType)resourceType),
                    $"flag=false backend={backend}");

                // The flag only affects a desired level of Strong; BoundedStaleness stays rejected.
                Assert.IsFalse(
                    ValidationHelpers.IsValidConsistencyLevelOverwrite(backend, ConsistencyLevel.BoundedStaleness, true, (Documents.OperationType)operationType, (Documents.ResourceType)resourceType),
                    $"BoundedStaleness flag=true backend={backend}");
            }
        }

        private static Dictionary<Documents.OperationType, bool> GetPerOperationExpectations()
        {
            Dictionary<Documents.OperationType, bool> perOperationOverride = new Dictionary<Documents.OperationType, bool>();

            foreach (Documents.OperationType operationType in Enum.GetValues<Documents.OperationType>())
            {
                perOperationOverride.Add(
                        operationType,
                        Documents.OperationTypeExtensions.IsReadOperation(operationType)
                            && operationType != Documents.OperationType.Head
                            && operationType != Documents.OperationType.HeadFeed
                            && operationType != Documents.OperationType.QueryPlan
                            && operationType != Documents.OperationType.MetadataCheckAccess);
            }

            return perOperationOverride;
        }
    }
}