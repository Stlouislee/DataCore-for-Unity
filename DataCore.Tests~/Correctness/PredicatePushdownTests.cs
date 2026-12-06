using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Query;
using Xunit;

namespace DataCore.Tests.Correctness
{
    /// <summary>
    /// Proves that a filter LiteDB runs selects the same rows
    /// <see cref="PredicateEvaluator"/> selects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The interesting cases are the ones where LiteDB's own semantics disagree with
    /// <see cref="ValueComparison"/>: strings compared through a case-insensitive collation,
    /// missing values that sort below every number, and columns holding more than one type. Each
    /// of those either compiles to something exactly equivalent or is left to the in-memory path,
    /// and these tests pin which.
    /// </para>
    /// <para>
    /// <c>LastRunUsedEngine</c> is asserted alongside the rows: without it, a test comparing the
    /// pushed-down path against the reference would still pass when the pushdown quietly stopped
    /// happening.
    /// </para>
    /// </remarks>
    [Collection("LiteDB")]
    public class PredicatePushdownTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly LiteDbDataStore _store;

        public PredicatePushdownTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"datacore_predicate_{Guid.NewGuid():N}.db");
            _store = new LiteDbDataStore(_dbPath);
        }

        public void Dispose()
        {
            try { _store.Dispose(); } catch { /* cleanup */ }
            try
            {
                if (File.Exists(_dbPath)) File.Delete(_dbPath);
                var logPath = _dbPath + "-log";
                if (File.Exists(logPath)) File.Delete(logPath);
            }
            catch { /* cleanup */ }
        }

        // ── fixtures ──────────────────────────────────────────────────────

        private static IDictionary<string, object> Row(params object[] pairs)
        {
            var row = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                row[(string)pairs[i]] = pairs[i + 1];
            }

            return row;
        }

        private LiteDbTabularDataset Dataset(string name, params IDictionary<string, object>[] rows)
        {
            var dataset = (LiteDbTabularDataset)_store.CreateTabular(name);
            dataset.AddRows(rows);
            return dataset;
        }

        /// <summary>Clean numeric column, text column, and a row with nothing measured.</summary>
        private LiteDbTabularDataset People(string name = "people") => Dataset(name,
            Row("name", "Alice", "age", 30.0, "city", "Beijing"),
            Row("name", "alice", "age", 25.0, "city", "Shanghai"),
            Row("name", "Bob", "age", 35.0, "city", "Beijing"),
            Row("name", "Charlie", "age", MissingValue.Numeric, "city", "Shenzhen"),
            Row("name", null, "age", 42.0, "city", "Shanghai"),
            Row("name", "Dave", "age", 28.0, "city", null));

        /// <summary>
        /// Runs the query and checks it returned exactly the rows the reference evaluator picks.
        /// </summary>
        private static void AssertMatchesReference(
            LiteDbTabularDataset dataset,
            Predicate expected,
            ITabularQuery query,
            bool expectEngine)
        {
            var matches = PredicateEvaluator.Compile(expected);
            List<string> columns = dataset.ColumnNames.ToList();

            List<string> reference = dataset.EnumerateRows()
                .Where(row => matches(row))
                .Select(row => Describe(row, columns))
                .ToList();

            List<string> actual = query.ToDictionaries().Select(row => Describe(row, columns)).ToList();

            Assert.Equal(string.Join("\n", reference), string.Join("\n", actual));
            Assert.Equal(expectEngine, ((LiteDbTabularQuery)query).LastRunUsedEngine);
        }

        /// <summary>
        /// Renders a row over the dataset's whole schema, which is the shape
        /// <c>ToDictionaries</c> projects — a row that never had a column and a row whose column
        /// is null read the same, as they should.
        /// </summary>
        private static string Describe(IReadOnlyDictionary<string, object> row, List<string> columns)
            => string.Join(", ", columns.OrderBy(column => column, StringComparer.Ordinal)
                .Select(column => column + "=" +
                                  (row.TryGetValue(column, out object value) && value != null
                                      ? value.ToString()
                                      : "null")));

        // ── pushed down ───────────────────────────────────────────────────

        [Fact]
        public void NumericRange_RunsInTheEngine()
        {
            var people = People();

            AssertMatchesReference(people,
                Predicate.And(Predicate.GreaterOrEqual("age", 28.0), Predicate.LessThan("age", 40.0)),
                people.Query().WhereGreaterThanOrEqual("age", 28.0).WhereLessThan("age", 40.0),
                expectEngine: true);
        }

        [Fact]
        public void ANumericFilterNeverMatchesAMissingMeasurement()
        {
            var people = People();

            // NaN sorts below every number in BSON, so an unguarded "< 100" would sweep it up.
            AssertMatchesReference(people,
                Predicate.LessThan("age", 100.0),
                people.Query().WhereLessThan("age", 100.0),
                expectEngine: true);
        }

        [Fact]
        public void StringEquality_IsCaseSensitiveDespiteTheCollation()
        {
            var people = People();

            AssertMatchesReference(people,
                Predicate.Equal("name", "Alice"),
                people.Query().WhereEquals("name", "Alice"),
                expectEngine: true);

            // The collation would call these equal; ValueComparison does not.
            Assert.Single(people.Query().WhereEquals("name", "Alice").ToDictionaries());
            Assert.Single(people.Query().WhereEquals("name", "alice").ToDictionaries());
        }

        [Fact]
        public void StringEquality_UsesTheIndexWhenThereIsOne()
        {
            var people = People();
            people.CreateIndex("name");

            AssertMatchesReference(people,
                Predicate.Equal("name", "Bob"),
                people.Query().WhereEquals("name", "Bob"),
                expectEngine: true);
        }

        [Fact]
        public void NumericFiltersUseTheIndexWhenThereIsOne()
        {
            var people = People();
            people.CreateIndex("age");

            AssertMatchesReference(people,
                Predicate.GreaterThan("age", 29.0),
                people.Query().WhereGreaterThan("age", 29.0),
                expectEngine: true);
        }

        [Fact]
        public void IsNullAndIsNotNull_CoverMissingNumbersAndAbsentKeys()
        {
            var people = People();

            AssertMatchesReference(people,
                Predicate.IsNull("age"),
                people.Query().WhereIsNull("age"),
                expectEngine: true);

            AssertMatchesReference(people,
                Predicate.IsNotNull("age"),
                people.Query().WhereIsNotNull("age"),
                expectEngine: true);

            AssertMatchesReference(people,
                Predicate.IsNull("name"),
                people.Query().WhereIsNull("name"),
                expectEngine: true);
        }

        [Fact]
        public void AnAbsentColumnCountsAsMissing()
        {
            var ragged = Dataset("ragged",
                Row("a", 1.0, "b", "x"),
                Row("a", 2.0),
                Row("b", "y"));

            AssertMatchesReference(ragged,
                Predicate.IsNull("b"),
                ragged.Query().WhereIsNull("b"),
                expectEngine: true);
        }

        [Fact]
        public void InSet_MatchesTheReference()
        {
            var people = People();

            AssertMatchesReference(people,
                Predicate.In("city", new object[] { "Beijing", "Shenzhen" }),
                people.Query().WhereIn("city", new[] { "Beijing", "Shenzhen" }),
                expectEngine: true);

            AssertMatchesReference(people,
                Predicate.In("age", new object[] { 30.0, 42.0 }),
                people.Query().WhereIn("age", new[] { 30.0, 42.0 }),
                expectEngine: true);
        }

        [Fact]
        public void TextSearch_IsOrdinalAndCaseSensitive()
        {
            var people = People();

            AssertMatchesReference(people,
                Predicate.Compare("city", QueryOp.Contains, "jing"),
                people.Query().WhereContains("city", "jing"),
                expectEngine: true);

            AssertMatchesReference(people,
                Predicate.Compare("city", QueryOp.StartsWith, "Shan"),
                people.Query().WhereStartsWith("city", "Shan"),
                expectEngine: true);

            Assert.Empty(people.Query().WhereContains("city", "JING").ToDictionaries());
        }

        [Fact]
        public void TextSearchWithRegexMetacharacters_IsTakenLiterally()
        {
            var codes = Dataset("codes",
                Row("code", "a.b"),
                Row("code", "axb"),
                Row("code", "a+b"));

            AssertMatchesReference(codes,
                Predicate.Compare("code", QueryOp.Contains, "a.b"),
                codes.Query().WhereContains("code", "a.b"),
                expectEngine: true);
        }

        [Fact]
        public void PagingWithoutAnOrdering_IsAppliedByTheEngineInRowOrder()
        {
            var people = People();

            List<Dictionary<string, object>> page = people.Query()
                .WhereIsNotNull("age")
                .Page(2, 2)
                .ToDictionaries();

            Assert.Equal(new object[] { 35.0, 42.0 }, page.Select(row => row["age"]).ToArray());

            int[] indices = people.Query().WhereIsNotNull("age").Skip(1).Limit(2).ToRowIndices();
            Assert.Equal(new[] { 1, 2 }, indices);
        }

        [Fact]
        public void PagingWithAnOrdering_StillSortsBeforePaging()
        {
            var people = People();

            List<Dictionary<string, object>> page = people.Query()
                .WhereIsNotNull("age")
                .OrderByDescending("age")
                .Limit(2)
                .ToDictionaries();

            Assert.Equal(new object[] { 42.0, 35.0 }, page.Select(row => row["age"]).ToArray());
        }

        [Fact]
        public void CountAndAny_AgreeWithTheRows()
        {
            var people = People();

            var counting = (LiteDbTabularQuery)people.Query().WhereGreaterThan("age", 27.0);
            Assert.Equal(4, counting.Count());
            Assert.True(counting.LastRunUsedEngine);

            var existing = (LiteDbTabularQuery)people.Query().WhereGreaterThan("age", 1000.0);
            Assert.False(existing.Any());
            Assert.True(existing.LastRunUsedEngine);

            // Count ignores paging, exactly as it did before pushdown.
            Assert.Equal(4, ((LiteDbTabularQuery)people.Query().WhereGreaterThan("age", 27.0).Limit(1)).Count());
        }

        [Fact]
        public void QueryAggregatesSeeTheFilteredRows()
        {
            var people = People();

            var query = (LiteDbTabularQuery)people.Query().WhereEquals("city", "Beijing");
            Assert.Equal(65.0, query.Sum("age"));
            Assert.True(query.LastRunUsedEngine);
        }

        // ── declined, and still correct ───────────────────────────────────

        [Fact]
        public void ComparingAColumnThatHoldsMoreThanOneType_FallsBack()
        {
            var mixed = Dataset("mixed",
                Row("value", 10.0),
                Row("value", "20"),
                Row("value", 30.0));

            // LiteDB sorts every string above every number, so "> 15" would report the string as a
            // match. The in-memory delegate compares only numbers, and that is what must survive.
            var query = (LiteDbTabularQuery)mixed.Query().WhereGreaterThan("value", 15.0);
            List<Dictionary<string, object>> rows = query.ToDictionaries();

            Assert.False(query.LastRunUsedEngine);
            Assert.Single(rows);
            Assert.Equal(30.0, rows[0]["value"]);
        }

        [Fact]
        public void SubstringSearchOnAColumnThatIsNotAllText_FallsBack()
        {
            var mixed = Dataset("mixedtext",
                Row("value", "abc"),
                Row("value", 12.0));

            var query = (LiteDbTabularQuery)mixed.Query().WhereContains("value", "b");
            Assert.Single(query.ToDictionaries());
            Assert.False(query.LastRunUsedEngine);
        }

        [Fact]
        public void EqualsNull_KeepsItsOldMeaningAndIsNotPushedDown()
        {
            var people = People();

            // BsonValueComparer reads this as "is the stored value BSON null" — which is not what
            // a Predicate means by it, so the filter stays in memory.
            var query = (LiteDbTabularQuery)people.Query().WhereEquals("name", null);
            List<Dictionary<string, object>> rows = query.ToDictionaries();

            Assert.False(query.LastRunUsedEngine);
            Assert.Single(rows);
            Assert.Null(rows[0]["name"]);
        }

        [Fact]
        public void NotEquals_StillMatchesRowsWithNothingStored()
        {
            var people = People();

            var query = (LiteDbTabularQuery)people.Query().WhereNotEquals("name", "Bob");
            List<Dictionary<string, object>> rows = query.ToDictionaries();

            Assert.True(query.LastRunUsedEngine);
            Assert.Equal(5, rows.Count);
            Assert.Contains(rows, row => row["name"] == null);
        }

        [Fact]
        public void NotEqualsAMissingMarker_IsNotPushedDown()
        {
            var people = People();

            var query = (LiteDbTabularQuery)people.Query().WhereNotEquals("age", double.NaN);
            List<Dictionary<string, object>> rows = query.ToDictionaries();

            Assert.False(query.LastRunUsedEngine);
            Assert.Equal(5, rows.Count);
        }

        [Fact]
        public void InSetContainingNull_IsNotPushedDown()
        {
            var people = People();

            var query = (LiteDbTabularQuery)people.Query().WhereIn("name", new[] { "Bob", null });
            List<Dictionary<string, object>> rows = query.ToDictionaries();

            Assert.False(query.LastRunUsedEngine);
            Assert.Equal(2, rows.Count);
        }

        [Fact]
        public void AnOperandThatCouldNameAnotherType_IsNotPushedDown()
        {
            var codes = Dataset("numeric_text",
                Row("code", "30"),
                Row("code", "abc"));

            // ValueComparison matches a stored number against the string "30"; rather than
            // reproduce every type's invariant formatting inside the engine, this declines.
            var query = (LiteDbTabularQuery)codes.Query().WhereEquals("code", "30");
            Assert.Single(query.ToDictionaries());
            Assert.False(query.LastRunUsedEngine);
        }

        [Fact]
        public void ALambdaFilterIsUnaffectedByPushdown()
        {
            var people = People();

            List<Dictionary<string, object>> rows = people.Query()
                .WhereIsNotNull("age")
                .Where(row => row.Get<double>("age") > 30)
                .ToDictionaries();

            Assert.Equal(2, rows.Count);
        }

        [Fact]
        public void RowsAddedAfterAColumnWasVerified_AreStillFilteredCorrectly()
        {
            var readings = Dataset("evolving",
                Row("value", 1.0),
                Row("value", 2.0));

            var before = (LiteDbTabularQuery)readings.Query().WhereGreaterThan("value", 1.5);
            Assert.Single(before.ToDictionaries());
            Assert.True(before.LastRunUsedEngine);

            readings.AddRow(Row("value", "three"));

            var after = (LiteDbTabularQuery)readings.Query().WhereGreaterThan("value", 1.5);
            Assert.Single(after.ToDictionaries());
            Assert.False(after.LastRunUsedEngine);
        }
    }
}
