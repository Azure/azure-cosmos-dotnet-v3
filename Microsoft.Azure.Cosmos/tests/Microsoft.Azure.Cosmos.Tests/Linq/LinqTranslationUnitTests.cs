//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests.Linq
{
    using System;
    using System.Linq;
    using System.Linq.Expressions;
    using Microsoft.Azure.Cosmos.Linq;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class LinqTranslationUnitTests
    {
        [DataTestMethod]
        [DataRow("where", "SELECT VALUE root FROM root WHERE (root[\"Value\"] > 3)")]
        [DataRow("projection", "SELECT VALUE {\"Name\": root[\"Name\"], \"Value\": root[\"Value\"]} FROM root")]
        [DataRow("ordering", "SELECT VALUE root FROM root ORDER BY root[\"Value\"] ASC, root[\"Name\"] DESC")]
        [DataRow("take", "SELECT TOP 4 VALUE root FROM root")]
        [DataRow("skip-limit", "SELECT VALUE root FROM root OFFSET 3 LIMIT 5")]
        [DataRow("distinct", "SELECT DISTINCT VALUE root[\"Name\"] FROM root")]
        [DataRow("string", "SELECT VALUE root FROM root WHERE STARTSWITH(root[\"Name\"], \"A\")")]
        [DataRow("array", "SELECT VALUE root FROM root WHERE ARRAY_CONTAINS(root[\"Tags\"], \"red\")")]
        [DataRow("count", "SELECT VALUE COUNT(1) FROM root")]
        [DataRow("sum", "SELECT VALUE SUM(root[\"Value\"]) FROM root")]
        public void RepresentativeExpressionsTranslate(string scenario, string expected)
        {
            using CosmosClient client = new CosmosClient(
                "https://localhost:8081",
                Convert.ToBase64String(new byte[64]));
            IQueryable<QueryDocument> source = client.GetContainer("db", "coll").GetItemLinqQueryable<QueryDocument>();
            static string Translate<T>(IQueryable<T> query) => query.ToQueryDefinition().QueryText;
            string actual = scenario switch
            {
                "where" => Translate(source.Where(document => document.Value > 3)),
                "projection" => Translate(source.Select(document => new { document.Name, document.Value })),
                "ordering" => Translate(source.OrderBy(document => document.Value).ThenByDescending(document => document.Name)),
                "take" => Translate(source.Take(4)),
                "skip-limit" => Translate(source.Skip(3).Take(5)),
                "distinct" => Translate(source.Select(document => document.Name).Distinct()),
                "string" => Translate(source.Where(document => document.Name.StartsWith("A"))),
                "array" => Translate(source.Where(document => document.Tags.Contains("red"))),
                "count" => Translate(source.Provider.CreateQuery<int>(Expression.Call(
                    typeof(Queryable), nameof(Queryable.Count), new[] { typeof(QueryDocument) }, source.Expression))),
                "sum" => Translate(source.Provider.CreateQuery<int>(Expression.Call(
                    typeof(Queryable), nameof(Queryable.Sum), new[] { typeof(QueryDocument) }, source.Expression,
                    (Expression<Func<QueryDocument, int>>)(document => document.Value)))),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };

            Assert.AreEqual(expected, actual);
        }

        private sealed class QueryDocument
        {
            public string Name { get; set; }

            public int Value { get; set; }

            public string[] Tags { get; set; }
        }
    }
}
