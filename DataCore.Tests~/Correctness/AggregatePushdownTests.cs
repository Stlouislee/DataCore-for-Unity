using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Query;
using Xunit;

namespace DataCore.Tests.Correctness
{
    /// <summary>
    /// Proves that a grouped aggregation answered by LiteDB is the same answer
    /// <see cref="InMemoryAggregateQuery"/> gives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every test runs one query twice — once through the reference implementation, once through
    /// <see cref="LiteDbTabularDataset.TryAggregate"/> — and compares the results value by value,
    /// type included. The in-memory implementation is the oracle: a disagreement is a pushdown
    /// bug, never an oracle bug.
    /// </para>
    /// <para>
    /// The datasets deliberately include the cases that break naive pushdowns: missing keys, NaN
    /// measurements, a column with two different types in it, a measure with nothing to measure,
    /// repeated keys, keys that differ only in case, and no rows at all.
    /// </para>
    /// <para>
    /// Group order is only defined when the query asks for one, so unordered comparisons are made
    /// as multisets and ordered ones position by position. Orderings used here have no ties, since
    /// neither implementation promises a tie-break.
    /// </para>
    /// </remarks>
    [Collection("LiteDB")]
    public class AggregatePushdownTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly LiteDbDataStore _store;

        public AggregatePushdownTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"datacore_pushdown_{Guid.NewGuid():N}.db");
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

        // ── datasets ──────────────────────────────────────────────────────

        private LiteDbTabularDataset Dataset(string name, params IDictionary<string, object>[] rows)
        {
            var dataset = (LiteDbTabularDataset)_store.CreateTabular(name);
            dataset.AddRows(rows);
            return dataset;
        }

        private static IDictionary<string, object> Row(params object[] pairs)
        {
            var row = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                row[(string)pairs[i]] = pairs[i + 1];
            }

            return row;
        }

        /// <summary>Repeated keys, a missing key, and a measurement that is missing.</summary>
        private LiteDbTabularDataset Sales(string name = "sales") => Dataset(name,
            Row("region", "north", "revenue", 10.0, "units", 1.0),
            Row("region", "south", "revenue", 20.5, "units", 2.0),
            Row("region", "north", "revenue", 30.25, "units", 3.0),
            Row("region", "east", "revenue", MissingValue.Numeric, "units", 4.0),
            Row("region", null, "revenue", 40.0, "units", 5.0),
            Row("region", "south", "revenue", 0.1, "units", 6.0),
            Row("region", "north", "revenue", 0.2, "units", 7.0));

        // ── comparison ────────────────────────────────────────────────────

        private void AssertSameAnswer(
            LiteDbTabularDataset dataset,
            IEnumerable<GroupKey> keys,
            IEnumerable<AggregateSpec> measures,
            Func<IAggregateQuery, IAggregateQuery> configure = null,
            bool orderSensitive = false,
            bool? expectPushdown = null,
            bool expectEngineRun = true)
        {
            var keyList = keys.ToList();
            var measureList = measures.ToList();

            IAggregateQuery reference = new InMemoryAggregateQuery(
                () => dataset.EnumerateRows(), keyList, measureList);
            IAggregateQuery pushed = dataset.Aggregate(keyList, measureList);

            if (expectPushdown != null)
            {
                Assert.Equal(expectPushdown.Value, pushed is LiteDbAggregateQuery);
            }

            if (configure != null)
            {
                reference = configure(reference);
                pushed = configure(pushed);
            }

            List<Dictionary<string, object>> expected = reference.ToDictionaries();
            List<Dictionary<string, object>> actual = pushed.ToDictionaries();

            Assert.Equal(Describe(expected, orderSensitive), Describe(actual, orderSensitive));

            // Without this the comparison would still pass if the pushdown quietly stopped
            // happening and both sides ran the same in-memory code.
            if (pushed is LiteDbAggregateQuery engineQuery)
            {
                Assert.Equal(expectEngineRun, engineQuery.LastRunUsedEngine);
            }

            // CountGroups applies WHERE and HAVING but not the limit, so it is a separate claim.
            IAggregateQuery referenceCount = new InMemoryAggregateQuery(
                () => dataset.EnumerateRows(), keyList, measureList);
            IAggregateQuery pushedCount = dataset.Aggregate(keyList, measureList);
            if (configure != null)
            {
                referenceCount = configure(referenceCount);
                pushedCount = configure(pushedCount);
            }

            Assert.Equal(referenceCount.CountGroups(), pushedCount.CountGroups());
        }

        /// <summary>
        /// Renders a result so that a mismatch reads as a diff rather than as "false != true".
        /// Values carry their type, so a <c>1</c> that should have been <c>1.0</c> is visible.
        /// </summary>
        private static string Describe(List<Dictionary<string, object>> groups, bool orderSensitive)
        {
            IEnumerable<string> lines = groups.Select(group => string.Join(", ",
                group.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => entry.Key + "=" + Describe(entry.Value))));

            if (!orderSensitive)
            {
                lines = lines.OrderBy(line => line, StringComparer.Ordinal);
            }

            return string.Join("\n", lines);
        }

        private static string Describe(object value)
        {
            if (value == null)
            {
                return "null";
            }

            string text;
            switch (value)
            {
                // Round-trip formatting, so two doubles that differ in the last bit do not read
                // as the same value.
                case double number:
                    text = number.ToString("R", CultureInfo.InvariantCulture);
                    break;

                case float number:
                    text = number.ToString("R", CultureInfo.InvariantCulture);
                    break;

                case IFormattable formattable:
                    text = formattable.ToString(null, CultureInfo.InvariantCulture);
                    break;

                default:
                    text = value.ToString();
                    break;
            }

            return value.GetType().Name + "(" + text + ")";
        }

        // ── the pushed-down shapes ────────────────────────────────────────

        [Fact]
        public void CountByTextKey_IsPushedDownAndMatchesTheOracle()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                expectPushdown: true);
        }

        [Fact]
        public void CountByNumericKey_IsPushedDownAndMatchesTheOracle()
        {
            var readings = Dataset("readings",
                Row("bucket", 1.0, "value", 5.0),
                Row("bucket", 2.0, "value", 6.0),
                Row("bucket", 1.0, "value", 7.0),
                Row("bucket", null, "value", 8.0));

            AssertSameAnswer(readings,
                new[] { GroupKey.Of("bucket") },
                new[] { AggregateSpec.Count() },
                expectPushdown: true);
        }

        [Fact]
        public void MinAndMax_OverACompleteColumn_ArePushedDown()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count(), AggregateSpec.Min("units"), AggregateSpec.Max("units") },
                expectPushdown: true);
        }

        [Fact]
        public void WholeDatasetCount_NeedsNoGroupingAndIsPushedDown()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                Array.Empty<GroupKey>(),
                new[] { AggregateSpec.Count() },
                expectPushdown: true);
        }

        [Fact]
        public void EmptyDataset_ProducesNoGroupsOnEitherPath()
        {
            var empty = (LiteDbTabularDataset)_store.CreateTabular("empty");
            empty.AddStringColumn("region", Array.Empty<string>());
            empty.AddNumericColumn("revenue", Array.Empty<double>());

            AssertSameAnswer(empty,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                expectPushdown: true);

            AssertSameAnswer(empty,
                Array.Empty<GroupKey>(),
                new[] { AggregateSpec.Count() },
                expectPushdown: true);
        }

        [Fact]
        public void FilteredGrouping_RunsTheFilterInTheEngine()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.GreaterThan("revenue", 10.0)),
                expectPushdown: true);
        }

        [Fact]
        public void FilterOnAMissingMeasurement_MatchesTheOracle()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.IsNull("revenue")),
                expectPushdown: true);

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.IsNotNull("revenue")),
                expectPushdown: true);
        }

        [Fact]
        public void HavingOrderByAndLimit_AreAppliedTheSameWay()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count("n") },
                query => query.Having(Predicate.GreaterOrEqual("n", 2)).OrderBy("n", SortDirection.Descending),
                orderSensitive: true,
                expectPushdown: true);

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count("n") },
                query => query.OrderBy("region").Limit(2),
                orderSensitive: true,
                expectPushdown: true);
        }

        [Fact]
        public void InFilter_MatchesTheOracle()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.In("region", new object[] { "north", "south" })),
                expectPushdown: true);
        }

        [Fact]
        public void NotAndOrCombinations_MatchTheOracle()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Or(
                    Predicate.Equal("region", "north"),
                    Predicate.GreaterThan("revenue", 20.0))),
                expectPushdown: true);

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Not(Predicate.Equal("region", "north"))),
                expectPushdown: true);
        }

        [Fact]
        public void EqualityAndInequalityOnText_MatchTheOracle()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Equal("region", "north")),
                expectPushdown: true);

            // Not-equal must leave out the row with no region at all, the way the reference does.
            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.NotEqual("region", "north")),
                expectPushdown: true);

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Compare("region", QueryOp.Contains, "out")),
                expectPushdown: true);
        }

        [Fact]
        public void EqualityAcrossTypes_FollowsValueComparisonsLenientRule()
        {
            // ValueComparison compares a number and a string by their invariant text, so the
            // stored string "30" and the stored number 30 both equal the query value 30.
            var mixed = Dataset("lenient",
                Row("group", "a", "value", 30.0),
                Row("group", "a", "value", "30"),
                Row("group", "b", "value", "30.0"),
                Row("group", "b", "value", 7),
                Row("group", "b", "value", "seven"));

            AssertSameAnswer(mixed,
                new[] { GroupKey.Of("group") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Equal("value", 30)),
                expectPushdown: true);

            AssertSameAnswer(mixed,
                new[] { GroupKey.Of("group") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Equal("value", 7.0)),
                expectPushdown: true);
        }

        [Fact]
        public void AMissingMarkerAsTheOperand_StillMatchesACellThatSpellsIt()
        {
            var codes = Dataset("nan_text",
                Row("group", "a", "code", "NaN"),
                Row("group", "a", "code", "3"),
                Row("group", "b", "code", "x"));

            AssertSameAnswer(codes,
                new[] { GroupKey.Of("group") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.Equal("code", double.NaN)),
                expectPushdown: true);
        }

        // ── the shapes that must decline ──────────────────────────────────

        [Fact]
        public void MixedTypesInAKeyColumn_DeclinesRatherThanRegroup()
        {
            // LiteDB compares 1 and 1.0 as the same key; the reference keeps an Int32 and a Double
            // apart. Both answers are defensible, only one is the contract.
            var mixed = Dataset("mixed",
                Row("key", "1", "value", 1.0),
                Row("key", 1.0, "value", 2.0),
                Row("key", 1, "value", 3.0),
                Row("key", true, "value", 4.0));

            AssertSameAnswer(mixed,
                new[] { GroupKey.Of("key") },
                new[] { AggregateSpec.Count() },
                expectPushdown: false);
        }

        [Fact]
        public void KeysDifferingOnlyInCase_DeclineUnlessTheCollationKeepsThemApart()
        {
            // The default collation is culture-aware and case-insensitive, so the engine can group
            // "USA" and "usa" together — or split one of them in two. Either way the answer must
            // still be the reference's.
            var countries = Dataset("countries",
                Row("country", "USA", "value", 1.0),
                Row("country", "usa", "value", 2.0),
                Row("country", "USA", "value", 3.0),
                Row("country", "Usa", "value", 4.0),
                Row("country", "canada", "value", 5.0));

            AssertSameAnswer(countries,
                new[] { GroupKey.Of("country") },
                new[] { AggregateSpec.Count() },
                expectPushdown: true,
                expectEngineRun: false);
        }

        [Fact]
        public void NonFiniteMeasurements_MakeMinAndMaxDecline()
        {
            var sales = Sales();

            // revenue has one NaN, so MIN would come back as the missing marker rather than the
            // smallest measurement.
            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Min("revenue"), AggregateSpec.Max("revenue") },
                expectPushdown: false);
        }

        [Fact]
        public void AnAllMissingMeasure_ReportsMissingRatherThanZero()
        {
            var readings = Dataset("allmissing",
                Row("sensor", "a", "value", MissingValue.Numeric),
                Row("sensor", "a", "value", MissingValue.Numeric),
                Row("sensor", "b", "value", MissingValue.Numeric));

            AssertSameAnswer(readings,
                new[] { GroupKey.Of("sensor") },
                new[] { AggregateSpec.Sum("value"), AggregateSpec.Average("value") },
                expectPushdown: false);

            List<Dictionary<string, object>> groups = readings
                .Aggregate(GroupKey.Of("sensor"), AggregateSpec.Sum("value"))
                .ToDictionaries();

            Assert.All(groups, group => Assert.True(double.IsNaN((double)group["sum_value"])));
        }

        [Fact]
        public void SumAverageAndStdDev_Decline()
        {
            var sales = Sales();

            foreach (AggregateSpec measure in new[]
                     {
                         AggregateSpec.Sum("units"),
                         AggregateSpec.Average("units"),
                         new AggregateSpec(AggregateFunc.StdDev, "units")
                     })
            {
                AssertSameAnswer(sales,
                    new[] { GroupKey.Of("region") },
                    new[] { measure },
                    expectPushdown: false);
            }
        }

        [Fact]
        public void MedianAndCountDistinct_Decline()
        {
            var sales = Sales();

            foreach (AggregateSpec measure in new[]
                     {
                         new AggregateSpec(AggregateFunc.Median, "units"),
                         new AggregateSpec(AggregateFunc.CountDistinct, "region")
                     })
            {
                AssertSameAnswer(sales,
                    new[] { GroupKey.Of("region") },
                    new[] { measure },
                    expectPushdown: false);
            }
        }

        [Fact]
        public void MultipleKeys_Decline()
        {
            var sales = Sales();

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("region"), GroupKey.Of("units") },
                new[] { AggregateSpec.Count() },
                expectPushdown: false);
        }

        [Fact]
        public void DateTruncationAndBinning_Decline()
        {
            var events = Dataset("events",
                Row("at", new DateTime(2024, 3, 15, 13, 45, 0, DateTimeKind.Utc), "size", 3.0),
                Row("at", new DateTime(2024, 3, 20, 1, 0, 0, DateTimeKind.Utc), "size", 7.0),
                Row("at", new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc), "size", 12.0));

            AssertSameAnswer(events,
                new[] { GroupKey.ByDate("at", DatePart.Month) },
                new[] { AggregateSpec.Count() },
                expectPushdown: false);

            AssertSameAnswer(events,
                new[] { GroupKey.Binned("size", 5.0) },
                new[] { AggregateSpec.Count() },
                expectPushdown: false);
        }

        [Fact]
        public void AFilterTheCompilerDeclines_StillAnswersCorrectly()
        {
            var events = Dataset("filtered",
                Row("region", "north", "at", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                Row("region", "south", "at", new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc)));

            // A date operand cannot be bound faithfully, so the grouping is accepted but the
            // filter sends the whole query back to the reference implementation.
            AssertSameAnswer(events,
                new[] { GroupKey.Of("region") },
                new[] { AggregateSpec.Count() },
                query => query.Where(Predicate.GreaterThan("at", new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc))),
                expectPushdown: true,
                expectEngineRun: false);
        }

        [Fact]
        public void GroupingByAColumnWithSpacesInItsName_MatchesTheOracle()
        {
            var sales = Dataset("spaced",
                Row("sales region", "north", "value", 1.0),
                Row("sales region", "south", "value", 2.0),
                Row("sales region", "north", "value", 3.0));

            AssertSameAnswer(sales,
                new[] { GroupKey.Of("sales region", "region") },
                new[] { AggregateSpec.Count() },
                expectPushdown: true);
        }

        [Fact]
        public void WritingToTheDatasetInvalidatesWhatWasVerifiedAboutIt()
        {
            var readings = Dataset("evolving",
                Row("key", 1.0, "value", 1.0),
                Row("key", 2.0, "value", 2.0));

            AssertSameAnswer(readings,
                new[] { GroupKey.Of("key") },
                new[] { AggregateSpec.Count() },
                expectPushdown: true);

            // The key column is no longer all-doubles, so the same query must stop pushing down.
            readings.AddRow(Row("key", "two", "value", 3.0));

            AssertSameAnswer(readings,
                new[] { GroupKey.Of("key") },
                new[] { AggregateSpec.Count() },
                expectPushdown: false);
        }
    }
}
