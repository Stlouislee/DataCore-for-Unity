using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Algorithms;
using AroAro.DataCore.Algorithms.Tabular;
using AroAro.DataCore.Events;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Tabular;

using Xunit;

namespace DataCore.Tests.Correctness
{
    /// <summary>
    /// Regression tests for defects that used to produce a WRONG ANSWER SILENTLY —
    /// no exception, no log. Each test names the behaviour it pins.
    /// </summary>
    [Collection("LiteDB")]
    public class SilentWrongAnswerTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly LiteDbDataStore _store;

        public SilentWrongAnswerTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"datacore_correctness_{Guid.NewGuid():N}.db");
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

        private static List<IDictionary<string, object>> Rows(params (double id, string name)[] items)
            => items.Select(x => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["id"] = x.id,
                ["name"] = x.name,
            }).ToList();

        // ── 1. AddRow / AddRows must register columns ──────────────────────

        [Fact]
        public void LiteDb_AddRows_RegistersColumns_SoQueriesAreNotBlank()
        {
            var ds = (LiteDbTabularDataset)_store.CreateTabular("addrows");
            ds.AddRows(Rows((1, "a"), (2, "b")));

            Assert.Equal(new[] { "id", "name" }, ds.ColumnNames.ToArray());
            Assert.Equal(2, ds.ColumnCount);

            var dicts = ds.Query().ToDictionaries();
            Assert.Equal(2, dicts.Count);
            Assert.Equal(2, dicts[0].Count);            // used to be 0 keys, silently
            Assert.Equal(1.0, dicts[0]["id"]);
            Assert.Equal("a", dicts[0]["name"]);
        }

        [Fact]
        public void LiteDb_AddRow_RegistersColumns()
        {
            var ds = (LiteDbTabularDataset)_store.CreateTabular("addrow");
            ds.AddRow(new Dictionary<string, object> { ["id"] = 1.0, ["flag"] = true, ["at"] = DateTime.UtcNow });

            Assert.Equal(3, ds.ColumnCount);
            Assert.Equal(ColumnType.Numeric, ds.GetColumnType("id"));
            Assert.Equal(ColumnType.Boolean, ds.GetColumnType("flag"));
            Assert.Equal(ColumnType.DateTime, ds.GetColumnType("at"));
        }

        [Fact]
        public void LiteDb_AddRow_NullFirst_ThenTypedValue_UpgradesColumnType()
        {
            var ds = (LiteDbTabularDataset)_store.CreateTabular("upgrade");
            ds.AddRow(new Dictionary<string, object> { ["v"] = null });
            Assert.Equal(ColumnType.Unknown, ds.GetColumnType("v"));

            ds.AddRow(new Dictionary<string, object> { ["v"] = 1.0 });
            Assert.Equal(ColumnType.Numeric, ds.GetColumnType("v"));
        }

        // ── 2. LambdaFilteredQuery keeps its predicate ─────────────────────

        [Fact]
        public void LambdaFilter_SurvivesOrderByAndLimit()
        {
            var t = new TabularData("lambda");
            t.AddNumericColumn("revenue", new double[] { 100, 5000, 2000, 3000 });
            t.AddStringColumn("region", new[] { "APAC", "APAC", "EMEA", "APAC" });

            var result = t.Query()
                .Where(row => row.Get<double>("revenue") > 1000)
                .Where(row => row.Get<string>("region") == "APAC")
                .OrderBy("revenue", SortDirection.Descending)
                .Limit(1)
                .Execute();

            Assert.Single(result);                       // used to return all 4 rows
            Assert.Equal(5000.0, result[0]["revenue"]);
        }

        [Fact]
        public void LambdaFilter_ToRowIndices_ReturnsDatasetIndices()
        {
            var t = new TabularData("indices");
            t.AddNumericColumn("v", new double[] { 10, 20, 30, 40 });

            var indices = t.Query().Where(row => row.Get<double>("v") >= 30).ToRowIndices();

            // Dataset indices (2, 3) — NOT the positions inside the filtered list (0, 1).
            Assert.Equal(new[] { 2, 3 }, indices);
            Assert.Equal(30.0, t.GetRow(indices[0])["v"]);
        }

        [Fact]
        public void LambdaFilter_PagesAfterFiltering()
        {
            var t = new TabularData("paging");
            t.AddNumericColumn("v", new double[] { 1, 2, 3, 4, 5, 6 });

            var page2 = t.Query()
                .Where(row => row.Get<double>("v") % 2 == 0) // 2, 4, 6
                .OrderBy("v")
                .Page(2, 2)
                .Execute();

            Assert.Single(page2);
            Assert.Equal(6.0, page2[0]["v"]);
        }

        // ── 3. Page is 1-based in both backends ───────────────────────────

        [Fact]
        public void Page_IsOneBased_AndAgreesAcrossBackends()
        {
            var mem = new TabularData("page-mem");
            mem.AddNumericColumn("v", new double[] { 1, 2, 3, 4, 5 });

            var db = (LiteDbTabularDataset)_store.CreateTabular("page-db");
            db.AddNumericColumn("v", new double[] { 1, 2, 3, 4, 5 });

            var memPage1 = mem.Query().OrderBy("v").Page(1, 2).ToDictionaries().Select(d => (double)d["v"]).ToArray();
            var dbPage1 = db.Query().OrderBy("v").Page(1, 2).ToDictionaries().Select(d => (double)d["v"]).ToArray();

            Assert.Equal(new[] { 1.0, 2.0 }, memPage1);
            Assert.Equal(memPage1, dbPage1);

            Assert.Throws<ArgumentOutOfRangeException>(() => mem.Query().Page(0, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => db.Query().Page(0, 2));
        }

        // ── 4. Every QueryOp is implemented or throws ─────────────────────

        [Fact]
        public void EndsWith_Filters_InsteadOfReturningEverything()
        {
            var t = new TabularData("endswith");
            t.AddStringColumn("name", new[] { "alpha", "beta", "gamma" });

            var viaOp = t.Query().Where("name", QueryOp.EndsWith, "a").ToDictionaries();
            Assert.Equal(3, viaOp.Count); // alpha, beta, gamma all end with "a"

            var narrower = t.Query().WhereEndsWith("name", "ta").ToDictionaries();
            Assert.Single(narrower);      // used to return all 3 rows, silently
            Assert.Equal("beta", narrower[0]["name"]);
        }

        [Fact]
        public void IsNullAndIsNotNull_AreReachableThroughQueryOp()
        {
            var t = new TabularData("nulls");
            t.AddNumericColumn("v", new double[] { 1.0, MissingValue.Numeric, 3.0 });

            Assert.Single(t.Query().Where("v", QueryOp.IsNull, null).ToDictionaries());
            Assert.Equal(2, t.Query().Where("v", QueryOp.IsNotNull, null).ToDictionaries().Count);
            Assert.Equal(new[] { 1 }, t.Where("v", QueryOp.IsNull, null));
        }

        [Fact]
        public void StringOperatorOnNumericColumn_Throws_InsteadOfReturningNothing()
        {
            var t = new TabularData("mismatch");
            t.AddNumericColumn("v", new double[] { 1, 2, 3 });

            Assert.Throws<NotSupportedException>(() => t.Where("v", QueryOp.Contains, "1"));
        }

        // ── 5. Equality unified across backends ───────────────────────────

        [Fact]
        public void Equality_IsExact_AndCrossType_InBothBackends()
        {
            var mem = new TabularData("eq-mem");
            mem.AddNumericColumn("id", new double[] { 1000.0, 1000.00005, 30.0 });

            var db = (LiteDbTabularDataset)_store.CreateTabular("eq-db");
            db.AddNumericColumn("id", new double[] { 1000.0, 1000.00005, 30.0 });

            // int 30 must match the stored double 30.0 (in-memory used to never match)
            Assert.Single(mem.Query().WhereEquals("id", 30).ToDictionaries());
            Assert.Single(db.Query().WhereEquals("id", 30).ToDictionaries());

            // …and 1000 must NOT match 1000.00005 (LiteDB used a 1e-4 tolerance)
            Assert.Single(mem.Query().WhereEquals("id", 1000).ToDictionaries());
            Assert.Single(db.Query().WhereEquals("id", 1000).ToDictionaries());

            // tolerance is opt-in
            Assert.Equal(2, mem.Query().WhereApproxEquals("id", 1000, 0.001).ToDictionaries().Count);
            Assert.Equal(2, db.Query().WhereApproxEquals("id", 1000, 0.001).ToDictionaries().Count);
        }

        [Fact]
        public void WhereIn_MatchesAcrossNumericTypes_InBothBackends()
        {
            var mem = new TabularData("in-mem");
            mem.AddNumericColumn("age", new double[] { 30.0, 31.0, 32.0 });

            var db = (LiteDbTabularDataset)_store.CreateTabular("in-db");
            db.AddNumericColumn("age", new double[] { 30.0, 31.0, 32.0 });

            Assert.Equal(2, mem.Query().WhereIn("age", new[] { 30, 32 }).ToDictionaries().Count);
            Assert.Equal(2, db.Query().WhereIn("age", new[] { 30, 32 }).ToDictionaries().Count);
        }

        [Fact]
        public void DateTimeEquality_DoesNotFallThroughToStringComparison()
        {
            var ds = (LiteDbTabularDataset)_store.CreateTabular("dates");
            var when = new DateTime(2024, 5, 17, 8, 30, 0, DateTimeKind.Utc);
            ds.AddRow(new Dictionary<string, object> { ["at"] = when });
            ds.AddRow(new Dictionary<string, object> { ["at"] = when.AddSeconds(1) });

            Assert.Single(ds.Query().WhereEquals("at", when).ToDictionaries());
        }

        // ── 6. Missing-value policy ───────────────────────────────────────

        [Fact]
        public void Aggregates_SkipMissingValues_InBothBackends()
        {
            const string csv = "v\n1\n\n3\n";

            var mem = new TabularData("nan-mem");
            mem.ImportFromCsv(csv);

            var db = (LiteDbTabularDataset)_store.CreateTabular("nan-db");
            db.ImportFromCsv(csv);

            foreach (ITabularDataset ds in new ITabularDataset[] { mem, db })
            {
                Assert.Equal(1, ds.CountMissing("v"));
                Assert.Equal(4.0, ds.Sum("v"));   // used to be NaN (LiteDB) or 4 with a fake 0 (memory)
                Assert.Equal(2.0, ds.Mean("v"));  // used to be NaN / 1.333…
                Assert.Equal(1.0, ds.Min("v"));   // used to be NaN / 0
                Assert.Equal(3.0, ds.Max("v"));
                Assert.Equal(Math.Sqrt(2.0), ds.Std("v"), 10);
            }
        }

        [Fact]
        public void QueryAggregates_SkipMissingValues()
        {
            var t = new TabularData("q-nan");
            t.AddNumericColumn("v", new double[] { 1.0, MissingValue.Numeric, 3.0 });

            Assert.Equal(4.0, t.Query().Sum("v"));
            Assert.Equal(2.0, t.Query().Average("v"));
            Assert.Equal(1.0, t.Query().Min("v"));
            Assert.Equal(3.0, t.Query().Max("v"));
        }

        [Fact]
        public void MinMaxNormalize_DoesNotFlattenAColumnBecauseOfOneBlankCell()
        {
            var t = new TabularData("norm");
            t.AddNumericColumn("v", new double[] { 10, MissingValue.Numeric, 30, 50 });

            var result = new MinMaxNormalizeAlgorithm().Execute(t, AlgorithmContext.Empty);
            Assert.True(result.Success);

            var output = (ITabularDataset)result.OutputDataset;
            var values = output.GetNumericColumnRaw("v");

            Assert.Equal(0.0, values[0], 10);        // used to be rangeMin for EVERY row
            Assert.True(double.IsNaN(values[1]));    // missing stays missing
            Assert.Equal(0.5, values[2], 10);
            Assert.Equal(1.0, values[3], 10);

            Assert.Equal(1, (int)result.Metrics["missingValues"]);
        }

        // ── 7. Main-thread event delivery ─────────────────────────────────

        [Fact]
        public void MainThreadDelivery_IsSynchronousWhenNoMainThreadIsCaptured()
        {
            DataCoreMainThread.Reset(); // no player loop, like edit mode / tests / headless
            Assert.False(DataCoreMainThread.IsCaptured);

            int calls = 0;
            EventHandler<DatasetModifiedEventArgs> handler = (_, __) => calls++;

            DataCoreEventManager.SubscribeDatasetModified(handler, onMainThread: true);
            try
            {
                var ds = (LiteDbTabularDataset)_store.CreateTabular("events");
                ds.AddRow(new Dictionary<string, object> { ["v"] = 1.0 });

                Assert.Equal(1, calls); // delivered inline — nothing is dropped or deferred
            }
            finally
            {
                DataCoreEventManager.UnsubscribeDatasetModified(handler);
            }

            // Unsubscribe must remove the wrapper, not leak it.
            var ds2 = (LiteDbTabularDataset)_store.CreateTabular("events2");
            ds2.AddRow(new Dictionary<string, object> { ["v"] = 1.0 });
            Assert.Equal(1, calls);
        }

        [Fact]
        public void MainThreadDelivery_QueuesWorkRaisedOnABackgroundThread()
        {
            DataCoreMainThread.Reset();
            DataCoreMainThread.Capture(null); // this thread is "main", no SynchronizationContext
            try
            {
                int calls = 0;
                var thread = new System.Threading.Thread(() => DataCoreMainThread.Post(() => calls++));
                thread.Start();
                thread.Join();

                Assert.Equal(0, calls);              // not executed on the background thread
                Assert.Equal(1, DataCoreMainThread.PendingCount);
                Assert.Equal(1, DataCoreMainThread.Pump());
                Assert.Equal(1, calls);              // executed on the captured thread
            }
            finally
            {
                DataCoreMainThread.Reset();
            }
        }

        // ── 8. GetNumericColumnRaw ownership ──────────────────────────────

        [Fact]
        public void GetNumericColumnRaw_IsASnapshot_InBothBackends()
        {
            var mem = new TabularData("own-mem");
            mem.AddNumericColumn("v", new double[] { 1, 2, 3 });

            var db = (LiteDbTabularDataset)_store.CreateTabular("own-db");
            db.AddNumericColumn("v", new double[] { 1, 2, 3 });

            foreach (ITabularDataset ds in new ITabularDataset[] { mem, db })
            {
                var borrowed = ds.GetNumericColumnRaw("v");
                borrowed[0] = 999.0;
                Assert.Equal(1.0, ds.GetNumericColumnRaw("v")[0]);
            }
        }

        [Fact]
        public void MinMaxNormalize_OutputDoesNotShareStorageWithInput()
        {
            var input = new TabularData("share");
            input.AddNumericColumn("keep", new double[] { 1, 2, 3 });
            input.AddNumericColumn("scale", new double[] { 10, 20, 30 });

            var result = new MinMaxNormalizeAlgorithm().Execute(
                input, AlgorithmContext.Create().WithParameter("columns", new[] { "scale" }).Build());
            Assert.True(result.Success);

            var output = (TabularData)result.OutputDataset;
            output.GetNumericColumnBuffer("keep")[0] = 999.0;

            Assert.Equal(1.0, input.GetNumericColumnRaw("keep")[0]);
        }
    }
}
