using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using DuckDB.NET.Data;
using Xunit;
using Xunit.Abstractions;
using DcSchema = AroAro.DataCore.Model.Schema;
using Query = AroAro.DataCore.Plan.Query;
using Field = Apache.Arrow.Field;

namespace DataCore.Tests.Compute;

/// <summary>
/// CHECKLIST 9D-03: the DuckDB provider's SQL for the conformance corpus, run in a native DuckDB
/// (DuckDB.NET, test-only) behind the same worker frames DuckDB-Wasm gets in WebGL; results equal
/// the managed engine's.
/// </summary>
public class DuckDbProviderTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly DataContext _ctx = DataContext.Create();
    private readonly NativeDuckDbWorker _worker = new NativeDuckDbWorker();
    private readonly DuckDbExecutionProvider _provider;

    public DuckDbProviderTests(ITestOutputHelper output)
    {
        _out = output;
        ProviderConformance.CreateData(_ctx);
        _provider = new DuckDbExecutionProvider(_ctx, new ArrowWorkerExecutor("duckdb-native", _worker));
    }

    public void Dispose() { _ctx.Dispose(); _worker.Dispose(); }

    /// <summary>
    /// What the jslib's <c>duckdb.query</c> does with DuckDB-Wasm, natively: load each Arrow input as a
    /// table, run the SQL, return the result as Arrow without DataCore metadata (as DuckDB writes it).
    /// </summary>
    internal sealed class NativeDuckDbWorker : IWorkerChannel, IDisposable
    {
        private readonly DuckDBConnection _db = new DuckDBConnection("DataSource=:memory:");
        public readonly List<string> Statements = new();
        public NativeDuckDbWorker() { _db.Open(); }
        public void Dispose() => _db.Dispose();

        public Task<byte[]> SendAsync(byte[] request, CancellationToken ct)
        {
            var frame = WorkerFrame.Parse(request);
            if (frame.Header.Required("op").AsString() != DuckDbExecutionProvider.OperatorName) return Task.FromResult(WorkerFrame.Error("unknown_operator", "only duckdb.query").ToBytes());
            string sql = frame.Header["params"]["sql"].AsString();
            Statements.Add(sql);
            try
            {
                lock (_db)
                {
                    var inputs = frame.Values();
                    foreach (var kv in inputs) Load(kv.Key, kv.Value.Table);
                    try { return Task.FromResult(Reply(Run(sql))); }
                    finally { foreach (var name in inputs.Keys) Exec($"DROP TABLE IF EXISTS \"{name}\""); }
                }
            }
            catch (Exception ex) { return Task.FromResult(WorkerFrame.Error("duckdb", ex.Message).ToBytes()); }
        }

        private void Exec(string sql) { using var c = _db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }

        /// <summary>Runs SQL directly in the native DuckDB (what DuckDB itself answers).</summary>
        public List<object[]> Raw(string sql) { lock (_db) return Run(sql).Rows; }

        private void Load(string name, RowSet t)
        {
            string Type(AroAro.DataCore.Model.DataType d) => d.Kind switch
            {
                DataTypeKind.Bool => "BOOLEAN", DataTypeKind.Int32 => "INTEGER", DataTypeKind.Int64 => "BIGINT", DataTypeKind.Float64 => "DOUBLE", DataTypeKind.String => "VARCHAR",
                _ => throw new NotSupportedException(d.ToString())
            };
            Exec($"CREATE TABLE \"{name}\" ({string.Join(", ", t.Schema.Fields.Select(f => $"\"{f.Name}\" {Type(f.Type)}"))})");
            using var app = _db.CreateAppender(name);
            foreach (var r in t.Rows)
            {
                var row = app.CreateRow();
                foreach (var v in r)
                    switch (v)
                    {
                        case null: row.AppendNullValue(); break;
                        case bool b: row.AppendValue(b); break;
                        case int i: row.AppendValue(i); break;
                        case long l: row.AppendValue(l); break;
                        case double d: row.AppendValue(d); break;
                        case string s: row.AppendValue(s); break;
                        default: throw new NotSupportedException(v.GetType().Name);
                    }
                row.EndRow();
            }
        }

        private (List<(string Name, Type Type)> Fields, List<object[]> Rows) Run(string sql)
        {
            using var c = _db.CreateCommand();
            c.CommandText = sql;
            using var r = c.ExecuteReader();
            var fields = Enumerable.Range(0, r.FieldCount).Select(i => (r.GetName(i), r.GetFieldType(i))).ToList();
            var rows = new List<object[]>();
            while (r.Read()) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetValue(i)).ToArray());
            return (fields, rows);
        }

        private static byte[] Reply((List<(string Name, Type Type)> Fields, List<object[]> Rows) result)
        {
            var fields = new List<Field>();
            var arrays = new List<IArrowArray>();
            for (int c = 0; c < result.Fields.Count; c++)
            {
                var (name, type) = result.Fields[c];
                var col = result.Rows.Select(r => r[c]).ToList();
                if (type == typeof(long)) { var b = new Int64Array.Builder(); foreach (var v in col) { if (v == null) b.AppendNull(); else b.Append((long)v); } arrays.Add(b.Build()); fields.Add(new Field(name, Apache.Arrow.Types.Int64Type.Default, true)); }
                else if (type == typeof(int)) { var b = new Int32Array.Builder(); foreach (var v in col) { if (v == null) b.AppendNull(); else b.Append((int)v); } arrays.Add(b.Build()); fields.Add(new Field(name, Apache.Arrow.Types.Int32Type.Default, true)); }
                else if (type == typeof(double)) { var b = new DoubleArray.Builder(); foreach (var v in col) { if (v == null) b.AppendNull(); else b.Append((double)v); } arrays.Add(b.Build()); fields.Add(new Field(name, Apache.Arrow.Types.DoubleType.Default, true)); }
                else if (type == typeof(bool)) { var b = new BooleanArray.Builder(); foreach (var v in col) { if (v == null) b.AppendNull(); else b.Append((bool)v); } arrays.Add(b.Build()); fields.Add(new Field(name, Apache.Arrow.Types.BooleanType.Default, true)); }
                else if (type == typeof(string)) { var b = new StringArray.Builder(); foreach (var v in col) { if (v == null) b.AppendNull(); else b.Append((string)v); } arrays.Add(b.Build()); fields.Add(new Field(name, Apache.Arrow.Types.StringType.Default, true)); }
                else throw new NotSupportedException($"DuckDB returned {type} for '{name}'");
            }
            var schema = new Apache.Arrow.Schema(fields, null);
            var ms = new System.IO.MemoryStream();
            using (var w = new ArrowStreamWriter(ms, schema, leaveOpen: true))
            {
                // Always one batch, empty or not: a stream with no batch would carry no schema.
                w.WriteRecordBatch(new RecordBatch(schema, arrays, result.Rows.Count));
                w.WriteEnd();
            }
            var frame = new WorkerFrame(JsonNode.Object().Set("outputs", JsonNode.Array(new[] { JsonNode.Object().Set("port", "result").Set("kind", "table").Set("bytes", ms.Length) })).Set("metrics", JsonNode.Object()),
                new[] { ms.ToArray() });
            return frame.ToBytes();
        }
    }

    [Fact]
    public async Task The_Conformance_Corpus_Runs_In_DuckDB_With_The_Managed_Results()
    {
        var corpus = ProviderConformance.Corpus();
        Assert.True(corpus.Count >= 40);
        foreach (var (name, plan, ps) in corpus)
        {
            Assert.True(_provider.Compile(plan, ps, out var sql, out var reason), $"{name}: {reason}");
            var managed = _ctx.Queries.Execute(plan, ps);
            var duck = await _provider.QueryAsync(plan, ps);
            var diff = ProviderConformance.Compare(managed.Schema, managed.Rows, duck.Schema, duck.Rows);
            _out.WriteLine($"{name,-24} {managed.Count,4} rows  {(diff == null ? "equal" : "DIFFERENT: " + diff)}");
            Assert.True(diff == null, $"{name}: {diff}\n{sql.Sql}");
        }
        Assert.Equal(corpus.Count, _worker.Statements.Count);
        _out.WriteLine("\nSQL for join-aggregate-sort:\n" + _worker.Statements[corpus.ToList().FindIndex(c => c.Name == "join-aggregate-sort")]);
    }

    /// <summary>
    /// Review of #186: plans whose DuckDB result differs from the managed engine's are declined; and the
    /// engines really do disagree on them (shown on the native DuckDB).
    /// </summary>
    [Fact]
    public void Plans_Where_The_Engines_Disagree_Are_Declined()
    {
        foreach (var (name, plan, reason) in ProviderConformance.Declined())
        {
            Assert.False(_provider.Compile(plan, ParameterValues.None, out _, out var why), $"{name} was translated");
            Assert.Contains(reason, why);
            Assert.False(_provider.CanExecute(plan), name);
        }
        // Text order: .NET (UTF-16 units) puts U+1F600 first, DuckDB (UTF-8 bytes) puts U+FF61 first.
        Assert.True(string.CompareOrdinal("\uFF61", "\U0001F600") > 0);
        Assert.Equal("\uFF61", _worker.Raw("SELECT v FROM (VALUES ('\uFF61'), ('\U0001F600')) t(v) ORDER BY v")[0][0]);
        // Length: 2 UTF-16 units, 1 code point.
        Assert.Equal(2, "\U0001F600".Length);
        Assert.Equal(1L, _worker.Raw("SELECT CAST(length('\U0001F600') AS BIGINT)")[0][0]);
        // Float modulo: .NET -1; DuckDB's fmod (what the translation used) 2.
        Assert.Equal(-1.0, (0.0 - 4) % 3.0);
        Assert.Equal(2.0, _worker.Raw("SELECT fmod(CAST(-4 AS DOUBLE), CAST(3 AS DOUBLE))")[0][0]);
        // Integer vs float: DuckDB compares as DOUBLE, the managed engine exactly.
        Assert.Equal(true, _worker.Raw("SELECT CAST(9007199254740993 AS BIGINT) = CAST(9007199254740992 AS DOUBLE)")[0][0]);
        var managed = _ctx.Queries.Execute(Query.From(ProviderConformance.Edge).Where(Query.Col("n").Eq(9007199254740992.0)).Plan);
        Assert.Single(managed.Rows);   // only the row that is exactly 2^53
    }

    [Fact]
    public void Registered_It_Runs_Whole_Plans_For_The_Engine()
    {
        _ctx.Queries.RegisterProvider(_provider);
        var plan = Query.From(ProviderConformance.Orders).Where(Query.Col("qty") > 3L).GroupBy("status").Aggregate(Agg.Count("n"), Agg.Sum("amount", "total")).Plan;
        var viaDuck = _ctx.Queries.Execute(plan);
        Assert.Contains("duckdb", _ctx.Queries.Explain(plan));
        Assert.Equal(1, _provider.Statements);
        var managed = _ctx.Queries.Execute(plan, null, new QueryOptions { AllowPushdown = false });
        Assert.DoesNotContain("duckdb", _ctx.Queries.Explain(plan, null, new QueryOptions { AllowPushdown = false }));
        Assert.Null(ProviderConformance.Compare(managed.Schema, managed.Rows, viaDuck.Schema, viaDuck.Rows));
        Assert.Contains(ProviderConformance.Orders, viaDuck.DatasetVersions.Keys);   // reads are still tracked (views stay reactive)

        // Plans it cannot translate run in the managed engine, unchanged.
        var window = Query.From(ProviderConformance.Orders).Window(Win.RowNumber("rn", orderBy: new[] { new SortKey(Query.Col("id")) })).Plan;
        Assert.False(_provider.CanExecute(window));
        Assert.Equal(400, _ctx.Queries.Execute(window).Count);
        Assert.Equal(1, _provider.Statements);
    }

    [Fact]
    public void It_Declines_What_It_Cannot_Translate_With_The_Same_Meaning()
    {
        var ts = _ctx.Datasets.CreateTable("ts", DcSchema.Builder().Add("at", AroAro.DataCore.Model.DataType.Timestamp).Build());
        string Why(PlanNode p) => _provider.Compile(p, ParameterValues.None, out _, out var r) ? null : r;
        Assert.Contains("timestamp", Why(Query.From("ts").Plan), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("round", Why(Query.From(ProviderConformance.Orders).Select(new NamedExpr("r", ScalarExpr.Call("round", Query.Col("amount")))).Plan));
        Assert.Contains("float64", Why(Query.From(ProviderConformance.Orders).GroupBy("amount").Aggregate(Agg.Count("n")).Plan));
        Assert.Contains("parameter", Why(Query.From(ProviderConformance.Orders).Where(Query.Col("qty") > Query.Param("q")).Plan));
        Assert.Contains("set", Why(Query.From(ProviderConformance.Orders).Union(Query.From(ProviderConformance.Orders)).Plan));

        // Sensitive fields the caller may not read stay masked: such a plan is not sent anywhere.
        _ctx.Datasets.CreateTable("staff", DcSchema.Builder().Add("name", AroAro.DataCore.Model.DataType.String)
            .Add(new AroAro.DataCore.Model.Field("salary", AroAro.DataCore.Model.DataType.Float64).WithRole(FieldRoles.Sensitive)).Build());
        _ctx.Security.AddPolicy(new AroAro.DataCore.Security.RolePolicy().Grant("reader", AroAro.DataCore.Security.DataAction.Read).GrantAll("application"));
        using (_ctx.Security.As(new AroAro.DataCore.Security.DataPrincipal("r", new[] { "reader" })))
            Assert.Contains("masked", Why(Query.From("staff").Plan));
        Assert.Null(Why(Query.From("staff").Plan));   // the application may read it
    }

    [Fact]
    public async Task Without_Threads_Synchronous_Queries_Stay_Managed_And_QueryAsync_Uses_DuckDB()
    {
        using var ctx = SlicedOperatorTests.Threadless();
        ProviderConformance.CreateData(ctx, 50);
        var provider = new DuckDbExecutionProvider(ctx, new ArrowWorkerExecutor("duckdb-native", _worker));
        Assert.False(provider.AllowBlocking);
        ctx.Queries.RegisterProvider(provider);
        var plan = Query.From(ProviderConformance.Orders).OrderBy("amount").Plan;
        Assert.False(provider.CanExecute(plan));   // a synchronous query cannot wait for a worker on one thread
        Assert.DoesNotContain("duckdb", ctx.Queries.Explain(plan));
        var managed = ctx.Queries.Execute(plan);
        var duck = await provider.QueryAsync(plan);
        Assert.Null(ProviderConformance.Compare(managed.Schema, managed.Rows, duck.Schema, duck.Rows));
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => provider.QueryAsync(Query.From(ProviderConformance.Orders).Union(Query.From(ProviderConformance.Orders)).Plan));
    }

    [Fact]
    public async Task DuckDB_Errors_Surface_As_Operator_Errors()
    {
        // Integer overflow is an error in both engines.
        var t = _ctx.Datasets.CreateTable("big", DcSchema.Builder().Add("v", AroAro.DataCore.Model.DataType.Int64).Build());
        t.Insert(new Dictionary<string, object> { ["v"] = long.MaxValue });
        var plan = Query.From("big").Select(new NamedExpr("w", Query.Col("v") + 1L)).Plan;
        Assert.ThrowsAny<QueryExecutionException>(() => _ctx.Queries.Execute(plan));
        var ex = await Assert.ThrowsAsync<OperatorException>(() => _provider.QueryAsync(plan));
        Assert.Contains("duckdb", ex.Message);
    }
}
