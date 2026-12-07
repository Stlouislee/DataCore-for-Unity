using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using Microsoft.Data.Sqlite;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// CHECKLIST P9 9B-02…9B-07: the SQL connector against real PostgreSQL 16, MySQL 8 and SQL Server 2022
/// (and SQLite, in-process). One suite, one subclass per database. Server databases are reached through
/// connection strings in <c>DATACORE_TEST_PG</c>, <c>DATACORE_TEST_MYSQL</c>, <c>DATACORE_TEST_MSSQL</c>
/// (CI starts them as service containers); without the variable the tests are reported as skipped,
/// naming the variable.
/// </summary>
public abstract class RealDatabaseSuite : IDisposable
{
    protected abstract string EnvVar { get; }
    protected abstract SqlDialect Dialect { get; }
    protected abstract DbConnection Connect();

    /// <summary>DDL for a view that takes ~30 s to produce its first row.</summary>
    protected abstract string SlowView(string name);

    /// <summary>DDL for a table with a column DataCore cannot map (null: the database maps everything, e.g. SQLite).</summary>
    protected abstract string UnsupportedColumnTable(string name);

    /// <summary>A native JSON column type.</summary>
    protected abstract string JsonType { get; }

    /// <summary>A NOT NULL integer version column with default 1.</summary>
    protected virtual string VersionColumn => "version BIGINT NOT NULL DEFAULT 1";

    /// <summary>The driver's <c>DbCommand.Cancel</c> stops a running statement.</summary>
    protected virtual bool StatementCancel => true;

    /// <summary>The driver enforces <c>CommandTimeout</c> on a running statement.</summary>
    protected virtual bool StatementTimeouts => true;

    /// <summary>Which DataCore type a column of each type reads back as, where the database has no exact counterpart.</summary>
    protected virtual DataTypeKind ReadsBackAs(DataTypeKind written) => written == DataTypeKind.Categorical ? DataTypeKind.String : written;

    protected virtual string ConnectionString => Environment.GetEnvironmentVariable(EnvVar);

    private readonly string _prefix = "dc" + Guid.NewGuid().ToString("N").Substring(0, 8) + "_";
    private readonly List<string> _created = new();
    private readonly List<string> _views = new();
    protected readonly DataContext Ctx = DataContext.Create();

    protected void Require() => Skip.If(string.IsNullOrEmpty(ConnectionString),
        $"{EnvVar} is not set: no {Dialect.Name} server to test against (CI provides one; see .github/workflows/test.yml).");

    protected string Q(string id) => Dialect.Quote(id);

    protected string Table(string name) { var t = _prefix + name; _created.Insert(0, t); return t; }
    protected string View(string name) { var t = _prefix + name; _views.Add(t); return t; }

    protected void Exec(string sql)
    {
        using var c = Connect();
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    protected object Scalar(string sql)
    {
        using var c = Connect();
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    /// <summary>What a command looked like when it ran (drivers may reuse command objects afterwards).</summary>
    protected sealed record Cmd(string Text, int Parameters, int Timeout);

    protected static List<Cmd> Log(SqlConnector sql)
    {
        var log = new List<Cmd>();
        sql.Executing += c => { lock (log) log.Add(new Cmd(c.CommandText, c.Parameters.Count, c.CommandTimeout)); };
        return log;
    }

    protected string DecimalDdl => Dialect.ColumnTypes.ContainsKey(DataTypeKind.Decimal) ? Dialect.ColumnType(DataType.Decimal) : "NUMERIC";

    protected SqlConnector Connector(ConnectionOptions options = null)
    {
        var sql = new SqlConnector(Connect, Dialect);
        sql.ConnectAsync(options ?? new ConnectionOptions(), default).GetAwaiter().GetResult();
        return sql;
    }

    public virtual void Dispose()
    {
        Ctx.Dispose();
        if (string.IsNullOrEmpty(ConnectionString)) return;
        foreach (var v in _views) try { Exec($"DROP VIEW {Q(v)}"); } catch (DbException) { }
        foreach (var t in _created) try { Exec($"DROP TABLE {Q(t)}"); } catch (DbException) { }
    }

    private static string Canon(object v) => v switch
    {
        null => "∅",
        byte[] b => Convert.ToHexString(b),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.'),
        _ => DataValues.ToCanonicalString(v)
    };

    // ── 9B-02 discovery ──────────────────────────────────────────

    [SkippableFact]
    public async Task Discovery_Reads_Tables_Columns_Primary_And_Foreign_Keys_From_The_Catalog()
    {
        Require();
        var parent = Table("parent");
        var pair = Table("pair");
        var child = Table("child");
        Exec($"CREATE TABLE {Q(parent)} ({Q("id")} INTEGER NOT NULL PRIMARY KEY, {Q("name")} {Dialect.ColumnType(DataType.String)} NOT NULL)");
        Exec($"CREATE TABLE {Q(pair)} ({Q("a")} INTEGER NOT NULL, {Q("b")} INTEGER NOT NULL, PRIMARY KEY ({Q("b")}, {Q("a")}))");
        Exec($"CREATE TABLE {Q(child)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q("parent_id")} INTEGER NOT NULL, " +
             $"{Q("pa")} INTEGER, {Q("pb")} INTEGER, {Q("amount")} {DecimalDdl}, {Q("note")} {Dialect.ColumnType(DataType.String)}, " +
             $"FOREIGN KEY ({Q("parent_id")}) REFERENCES {Q(parent)} ({Q("id")}), " +   // table-level: MySQL ignores column-level REFERENCES
             $"FOREIGN KEY ({Q("pb")}, {Q("pa")}) REFERENCES {Q(pair)} ({Q("b")}, {Q("a")}))");
        var sql = Connector();

        var names = (await sql.DiscoverAsync(default)).Select(d => d.Dataset.Path).ToList();
        Assert.Contains(parent, names);
        Assert.Contains(child, names);

        var s = await sql.GetSchemaAsync(new DatasetRef(child), default);
        Assert.Equal(new[] { "id", "parent_id", "pa", "pb", "amount", "note" }, s.Fields.Select(f => f.Name));
        Assert.Equal(new[] { "id" }, s.PrimaryKey);
        Assert.Equal(DataTypeKind.Int64, s["id"].Type.Kind);
        Assert.Equal(Dialect.IntegerIs64Bit ? DataTypeKind.Int64 : DataTypeKind.Int32, s["parent_id"].Type.Kind);
        Assert.Equal(DataTypeKind.Decimal, s["amount"].Type.Kind);
        Assert.Equal(DataTypeKind.String, s["note"].Type.Kind);
        Assert.False(s["id"].Nullable);
        Assert.False(s["parent_id"].Nullable);
        Assert.True(s["note"].Nullable);

        var single = Assert.Single(s.ForeignKeys, k => k.ReferencedDataset == parent);
        Assert.Equal(new[] { "parent_id" }, single.Fields);
        Assert.Equal(new[] { "id" }, single.ReferencedFields);
        var composite = Assert.Single(s.ForeignKeys, k => k.ReferencedDataset == pair);
        Assert.Equal(new[] { "pb", "pa" }, composite.Fields);
        Assert.Equal(new[] { "b", "a" }, composite.ReferencedFields);

        Assert.Equal(new[] { "b", "a" }, (await sql.GetSchemaAsync(new DatasetRef(pair), default)).PrimaryKey);   // key order, not column order
        Assert.Empty((await sql.GetSchemaAsync(new DatasetRef(parent), default)).ForeignKeys);

        // A source registered on the table gets the catalog schema.
        Ctx.Sources.Register("child", sql, new SourceOptions { Dataset = child });
        Assert.Equal(DataTypeKind.Decimal, Ctx.Queries.Validate(Query.From("child").Plan)["amount"].Type.Kind);
    }

    // ── 9B-03 type round trip ────────────────────────────────────

    private static readonly Dictionary<DataTypeKind, object[]> Samples = new()
    {
        [DataTypeKind.Bool] = new object[] { true, false },
        [DataTypeKind.Int32] = new object[] { int.MaxValue, int.MinValue },
        [DataTypeKind.Int64] = new object[] { long.MaxValue, long.MinValue },
        [DataTypeKind.UInt32] = new object[] { uint.MaxValue, 0u },
        [DataTypeKind.UInt64] = new object[] { ulong.MaxValue, 0ul },
        [DataTypeKind.Float32] = new object[] { 1.5f, -3.25e10f },
        [DataTypeKind.Float64] = new object[] { Math.PI, -1e300 },
        [DataTypeKind.Decimal] = new object[] { 1234567890.123456789012345678m, -0.000000000000000001m },
        [DataTypeKind.String] = new object[] { "汉字・テスト・한국어 ✓ 😀", "O'Brien \"q\" `b` [x] \\ %_ ; --" },
        [DataTypeKind.Categorical] = new object[] { "红", "" },
        [DataTypeKind.Date] = new object[] { DcDate.FromDateTime(new DateTime(2024, 2, 29)), DcDate.FromDateTime(new DateTime(1900, 1, 1)) },
        [DataTypeKind.Time] = new object[] { new DcTime(13, 45, 30, 123), new DcTime(0) },
        [DataTypeKind.Timestamp] = new object[] { new DateTimeOffset(2024, 3, 10, 8, 30, 15, 123, TimeSpan.FromHours(8)).ToUniversalTime(), new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero) },
        [DataTypeKind.Duration] = new object[] { new TimeSpan(3, 4, 5, 6, 789), TimeSpan.Zero },
        [DataTypeKind.Uuid] = new object[] { Guid.Parse("8f14e45f-ceea-467f-a0b4-5a4d2e7b9c01"), Guid.Empty },
        [DataTypeKind.Binary] = new object[] { new byte[] { 0, 1, 2, 254, 255, 0 }, new byte[] { 0x7f } },
    };

    private static DataType TypeOf(DataTypeKind k) => k switch
    {
        DataTypeKind.Bool => DataType.Bool, DataTypeKind.Int32 => DataType.Int32, DataTypeKind.Int64 => DataType.Int64,
        DataTypeKind.UInt32 => DataType.UInt32, DataTypeKind.UInt64 => DataType.UInt64, DataTypeKind.Float32 => DataType.Float32,
        DataTypeKind.Float64 => DataType.Float64, DataTypeKind.Decimal => DataType.Decimal, DataTypeKind.String => DataType.String,
        DataTypeKind.Categorical => DataType.Categorical, DataTypeKind.Date => DataType.Date, DataTypeKind.Time => DataType.Time,
        DataTypeKind.Timestamp => DataType.Timestamp, DataTypeKind.Duration => DataType.Duration, DataTypeKind.Uuid => DataType.Uuid,
        DataTypeKind.Binary => DataType.Binary, _ => throw new ArgumentOutOfRangeException(nameof(k))
    };

    [SkippableFact]
    public async Task Every_Supported_DataType_Round_Trips_And_The_Rest_Are_Refused_Clearly()
    {
        Require();
        var kinds = Samples.Keys.Where(k => Dialect.ColumnTypes.ContainsKey(k)).ToList();
        var refused = Samples.Keys.Except(kinds).ToList();
        var t = Table("types");
        Exec($"CREATE TABLE {Q(t)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {string.Join(", ", kinds.Select(k => $"{Q("c_" + k)} {Dialect.ColumnType(TypeOf(k))}"))})");
        var b = Schema.Builder().Add("id", DataType.Int64, false);
        foreach (var k in kinds) b.Add("c_" + k, TypeOf(k));
        var schema = b.PrimaryKey("id").Build();
        var rows = new List<object[]>
        {
            new object[] { 1L }.Concat(kinds.Select(k => Samples[k][0])).ToArray(),
            new object[] { 2L }.Concat(kinds.Select(k => Samples[k][1])).ToArray(),
            new object[] { 3L }.Concat(kinds.Select(_ => (object)null)).ToArray(),
        };
        var sql = Connector();
        Assert.Equal(3, (await sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, rows), default)).Written);

        var read = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)), default);
        var byId = read.Rows.ToDictionary(r => (long)r[0]);
        foreach (var k in kinds)
        {
            int i = read.Schema.IndexOf("c_" + k);
            Assert.True(ReadsBackAs(k) == read.Schema.Fields[i].Type.Kind, $"{k} column read back as {read.Schema.Fields[i].Type.Kind}, expected {ReadsBackAs(k)}");
            for (int r = 0; r < 2; r++)
            {
                var got = DataValues.Cast(byId[r + 1][i], TypeOf(k));
                var want = Samples[k][r];
                Assert.True(Equals(Canon(want), Canon(got)), $"{Dialect.Name} {k}: wrote {Canon(want)}, read {Canon(got)}");
            }
            Assert.Null(byId[3][i]);
        }

        // Types the database cannot hold: a clear refusal naming the database, not a driver error or silent change.
        foreach (var k in refused.Select(TypeOf).Concat(new[] { DataType.ListOf(DataType.Int64), DataType.Geometry, DataType.EntityId }))
        {
            var ex = Assert.Throws<CapabilityNotSupportedException>(() => Dialect.ColumnType(k));
            Assert.Contains(Dialect.Name, ex.Message);
        }
        var listSchema = Schema.Builder().Add("id", DataType.Int64).Add("c_" + DataTypeKind.Int64, DataType.ListOf(DataType.Int64)).Build();
        var listEx = await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, listSchema,
            new List<object[]> { new object[] { 9L, new List<object> { 1L } } }), default));
        Assert.Contains("convert it to a scalar", listEx.Message);
        Assert.Equal(3L, Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {Q(t)}")));

        var ddl = UnsupportedColumnTable(Table("odd"));
        if (ddl != null)
        {
            Exec(ddl);
            var odd = _prefix + "odd";
            var oddEx = await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => sql.GetSchemaAsync(new DatasetRef(odd), default));
            Assert.Contains($"'{odd}.shape'", oddEx.Message);
            Assert.Contains("view that casts", oddEx.Message);
            await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => sql.ReadAsync(new ReadRequest(new DatasetRef(odd)), default));
            Assert.Single((await sql.ReadAsync(new ReadRequest(new DatasetRef(odd)) { Fields = new[] { "id" } }, default)).Rows);   // the other columns stay readable
        }
    }

    [SkippableFact]
    public async Task Json_Columns_Round_Trip_As_Text_Marked_Json()
    {
        Require();
        var t = Table("docs");
        Exec($"CREATE TABLE {Q(t)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q("doc")} {JsonType})");
        const string json = "{\"name\":\"名前\",\"list\":[1,2.5,null],\"nested\":{\"ok\":true}}";
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("doc", DataType.String).Build();
        var sql = Connector();
        await sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, new List<object[]> { new object[] { 1L, json } }), default);
        var r = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)), default);
        Assert.Equal(DataTypeKind.String, r.Schema["doc"].Type.Kind);
        if (JsonType != "TEXT" && JsonType != "nvarchar(max)") Assert.Equal("json", r.Schema["doc"].SemanticType);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(json), System.Text.Json.Nodes.JsonNode.Parse((string)r.Rows[0][1])),
            "JSON changed: " + r.Rows[0][1]);
    }

    // ── 9B-04 pushdown consistency and paging ────────────────────

    private string Trips()
    {
        var t = Table("trips");
        Exec($"CREATE TABLE {Q(t)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q("city")} {Dialect.ColumnType(DataType.String)} NOT NULL, {Q("km")} {Dialect.ColumnType(DataType.Float64)}, " +
             $"{Q("fare")} {DecimalDdl}, {Q("paid")} {Dialect.ColumnType(DataType.Bool)}, " +
             $"{Q("day")} {Dialect.ColumnType(DataType.Date)}, {Q("note")} {Dialect.ColumnType(DataType.String)})");
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("city", DataType.String).Add("km", DataType.Float64).Add("fare", DataType.Decimal)
            .Add("paid", DataType.Bool).Add("day", DataType.Date).Add("note", DataType.String).Build();
        var cities = new[] { "Oslo", "oslo", "Bergen", "Ålesund", "東京" };
        var rows = Enumerable.Range(1, 60).Select(i => new object[]
        {
            (long)i, cities[i % cities.Length], i * 0.75, Dialect.Name == "sqlite" ? (object)(decimal)(i * 0.5) : i * 1.25m + 0.01m, i % 3 == 0,
            DcDate.FromDateTime(new DateTime(2024, 1, 1).AddDays(i % 7)), i % 4 == 0 ? null : "n" + i
        }).ToList();
        Connector().WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, rows), default).GetAwaiter().GetResult();
        return t;
    }

    private static readonly (string Name, bool Ordered, Func<Query, Query> Make)[] Corpus =
    {
        ("all", false, q => q),
        ("number >", false, q => q.Where("km", Greater, 10.0)),
        ("number <= and >=", false, q => q.Where("km", LessOrEqual, 30.0).Where("km", GreaterOrEqual, 7.5)),
        ("string = (case)", false, q => q.Where("city", Equal, "Oslo")),
        ("string = lower", false, q => q.Where("city", Equal, "oslo")),
        ("string = non-ASCII", false, q => q.Where("city", Equal, "東京")),
        ("string <>", false, q => q.Where("city", NotEqual, "Bergen")),
        ("string range (not pushed)", false, q => q.Where("city", Less, "P")),
        ("in", false, q => q.WhereIn("id", 1L, 2L, 3L, 99L)),
        ("not in", false, q => q.Where(new InExpr(new ColumnExpr("id"), new ScalarExpr[] { new LiteralExpr(1L), new LiteralExpr(5L) }, negated: true))),
        ("bool", false, q => q.Where("paid", Equal, true)),
        ("not", false, q => q.Where(new UnaryExpr(UnaryOperator.Not, new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("paid"), new LiteralExpr(true))))),
        ("is null", false, q => q.WhereNull("note")),
        ("is not null", false, q => q.WhereNotNull("note")),
        ("and/or", false, q => q.Where(new BinaryExpr(BinaryOperator.And, new BinaryExpr(BinaryOperator.GreaterOrEqual, new ColumnExpr("km"), new LiteralExpr(5.0)),
                                   new BinaryExpr(BinaryOperator.Or, new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("city"), new LiteralExpr("Oslo")), new BinaryExpr(BinaryOperator.Less, new ColumnExpr("id"), new LiteralExpr(10L)))))),
        ("decimal >", false, q => q.Where("fare", Greater, 30m)),
        ("date =", false, q => q.Where("day", Equal, DcDate.FromDateTime(new DateTime(2024, 1, 3)))),
        ("order desc + limit", true, q => q.OrderByDescending("km").Limit(5)),
        ("filter + order + limit", true, q => q.Where("km", Greater, 3.0).OrderBy("id").Limit(7)),
        ("group + aggregate", false, q => q.GroupBy("city").Aggregate(Agg.Count("id", "n"), Agg.Sum("km", "total"), Agg.Max("fare", "top"))),
        ("projection", false, q => q.Where("id", Less, 20L).Select("id", "city")),
    };

    [SkippableFact]
    public void Query_Corpus_Gives_The_Same_Answers_In_Import_And_Reference_Mode()
    {
        Require();
        var t = Trips();
        var sql = Connector();
        var log = Log(sql);
        Ctx.Sources.Register("local", Connector(), new SourceOptions { Mode = SourceMode.Import, Dataset = t, Target = "local" });
        Ctx.Sources.Register("remote", sql, new SourceOptions { Mode = SourceMode.Reference, Dataset = t });
        int pushed = 0;
        foreach (var (name, ordered, make) in Corpus)
        {
            log.Clear();
            var a = Ctx.Queries.Execute(make(Query.From("local")).Plan);
            var b = Ctx.Queries.Execute(make(Query.From("remote")).Plan);
            Assert.Equal(a.Schema.Fields.Select(f => f.Name), b.Schema.Fields.Select(f => f.Name));
            var ra = a.Rows.Select(r => string.Join("|", r.Select(Canon))).ToList();
            var rb = b.Rows.Select(r => string.Join("|", r.Select(Canon))).ToList();
            if (!ordered) { ra.Sort(StringComparer.Ordinal); rb.Sort(StringComparer.Ordinal); }
            Assert.True(ra.SequenceEqual(rb), $"{Dialect.Name} '{name}': import [{string.Join("; ", ra)}] vs reference [{string.Join("; ", rb)}]");
            Assert.NotEmpty(log);
            if (log.Any(c => c.Text.Contains(" WHERE "))) pushed++;
        }
        Assert.True(pushed >= 8, $"only {pushed} corpus queries filtered in the database");
    }

    [SkippableFact]
    public void Paging_Uses_The_Dialect_Syntax_And_Reads_Every_Row_Once()
    {
        Require();
        var t = Trips();
        var options = new ConnectionOptions(); options["page_size"] = "25";
        var sql = Connector(options);
        var log = Log(sql);
        Ctx.Sources.Register("remote", sql, new SourceOptions { Mode = SourceMode.Reference, Dataset = t, Connection = options });
        var all = Ctx.Queries.Execute(Query.From("remote").Plan);
        Assert.Equal(Enumerable.Range(1, 60).Select(i => (long)i), all.Column<long>("id").OrderBy(x => x));
        var pages = log.Select(c => c.Text).Where(s => s.StartsWith("SELECT * FROM", StringComparison.Ordinal) || s.StartsWith("SELECT TOP", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, pages.Count);
        if (Dialect.LimitStyle == "top")
        {
            Assert.StartsWith("SELECT TOP (26) * FROM", pages[0]);
            Assert.EndsWith($"ORDER BY {Q("id")} OFFSET 25 ROWS FETCH NEXT 26 ROWS ONLY", pages[1]);
            Assert.EndsWith($"ORDER BY {Q("id")} OFFSET 50 ROWS FETCH NEXT 26 ROWS ONLY", pages[2]);
        }
        else
        {
            Assert.EndsWith($"ORDER BY {Q("id")} LIMIT 26", pages[0]);
            Assert.EndsWith($"ORDER BY {Q("id")} LIMIT 26 OFFSET 25", pages[1]);
            Assert.EndsWith($"ORDER BY {Q("id")} LIMIT 26 OFFSET 50", pages[2]);
        }
        log.Clear();
        Assert.Equal(4, Ctx.Queries.Execute(Query.From("remote").Where("km", Greater, 10.0).Limit(4).Plan).Count);
        Assert.Contains(log, c => c.Text.Contains(Dialect.LimitStyle == "top" ? "SELECT TOP (5)" : "LIMIT 5"));
    }

    // ── 9B-05 injection ──────────────────────────────────────────

    public static readonly string[] Nasty =
    {
        "'; DROP TABLE canary; --", "' OR '1'='1", "\" OR \"\"=\"", "`; DROP TABLE canary; --`", "]; DROP TABLE canary; --",
        "\\'; DROP TABLE canary; --", "%", "_", "a' + 'b", "1; SELECT 1", "Robert'); DELETE FROM canary;--", "$$; DROP TABLE canary; $$", "’ OR 1=1 --",
    };

    [SkippableFact]
    public async Task Values_Are_Always_Parameters_And_Identifiers_Are_Quoted()
    {
        Require();
        var canary = Table("canary");
        Exec($"CREATE TABLE {Q(canary)} ({Q("id")} INTEGER NOT NULL PRIMARY KEY)");
        Exec($"INSERT INTO {Q(canary)} ({Q("id")}) VALUES (1)");
        // Every quoting character of every dialect in the table and column names.
        var t = _prefix + "inj ' \" ` ] [ ; --";
        _created.Insert(0, t);
        const string col = "va'l \" ` ] [ ; --";
        Exec($"CREATE TABLE {Q(t)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q(col)} {Dialect.ColumnType(DataType.String)})");
        var schema = Schema.Builder().Add("id", DataType.Int64).Add(col, DataType.String).Build();
        var sql = Connector();
        var log = Log(sql);
        await sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, Nasty.Select((v, i) => new object[] { (long)i, v }).ToList()), default);

        var src = Ctx.Sources.Register("inj", sql, new SourceOptions { Dataset = t });
        Assert.Equal(Nasty.Length, Ctx.Queries.Execute(Query.From("inj").Plan).Count);
        Assert.Contains(t, (await sql.DiscoverAsync(default)).Select(d => d.Dataset.Path));
        Assert.Equal(new[] { "id", col }, (await sql.GetSchemaAsync(new DatasetRef(t), default)).Fields.Select(f => f.Name));
        for (int i = 0; i < Nasty.Length; i++)
        {
            var hit = Ctx.Queries.Execute(Query.From("inj").Where(col, Equal, Nasty[i]).Plan);
            Assert.Equal(new[] { (long)i }, hit.Column<long>("id"));
        }
        Assert.Equal(3, Ctx.Queries.Execute(Query.From("inj").WhereIn(col, Nasty[0], Nasty[1], Nasty[4], "absent").Plan).Count);
        Assert.Equal(Nasty.Length - 1, Ctx.Queries.Execute(Query.From("inj").Where(col, NotEqual, Nasty[2]).Plan).Count);

        Assert.Equal(1L, Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {Q(canary)}")));   // nothing was executed as SQL
        Assert.NotEmpty(log);
        foreach (var c in log)
            foreach (var v in Nasty.Where(v => v.Length > 2))
                Assert.DoesNotContain(v, c.Text);
        Assert.Contains(log, c => c.Parameters > 0 && c.Text.Contains(Q(col)));

        // The quoting itself: closing characters are doubled, so an identifier cannot end early.
        Assert.Equal(Dialect.QuoteOpen + "a" + Dialect.QuoteClose + Dialect.QuoteClose + "b" + Dialect.QuoteClose, Dialect.Quote("a" + Dialect.QuoteClose + "b"));
    }

    // ── 9B-06 write-back ─────────────────────────────────────────

    private (string Table, DataSource Source) Items(string target)
    {
        var t = Table("items_" + target);
        Exec($"CREATE TABLE {Q(t)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q("name")} {Dialect.ColumnType(DataType.String)} NOT NULL, " +
             $"{Q("qty")} BIGINT NOT NULL CHECK ({Q("qty")} >= 0), {VersionColumn})");
        foreach (var (id, name) in new[] { (1, "bolt"), (2, "nut"), (3, "gear") })
            Exec($"INSERT INTO {Q(t)} ({Q("id")}, {Q("name")}, {Q("qty")}) VALUES ({id}, '{name}', 10)");
        var options = new ConnectionOptions(); options["version_field"] = "version";
        var src = Ctx.Sources.Register(target, Connector(options), new SourceOptions { Mode = SourceMode.Synchronization, Dataset = t, Target = target, Key = new[] { "id" }, AllowWrite = true, Connection = options });
        return (t, src);
    }

    private Dictionary<long, (string Name, long Qty, long Version)> Remote(string t)
    {
        using var c = Connect();
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {Q("id")}, {Q("name")}, {Q("qty")}, {Q("version")} FROM {Q(t)}";
        var d = new Dictionary<long, (string, long, long)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) d[Convert.ToInt64(r.GetValue(0))] = (r.GetString(1), Convert.ToInt64(r.GetValue(2)), Convert.ToInt64(r.GetValue(3)));
        return d;
    }

    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    [SkippableFact]
    public async Task Write_Back_Applies_Inserts_Updates_And_Deletes_In_One_Transaction()
    {
        Require();
        var (t, src) = Items("wb_ok");
        var local = Ctx.Datasets.GetTable("wb_ok");
        local.Insert(R(("id", 4L), ("name", "spring 弹簧"), ("qty", 3L), ("version", 1L)));
        local.Patch(1L, R(("qty", 7L)));
        local.Delete(2L);
        Assert.Equal(3, src.PendingChanges);
        Assert.Equal(3, (await src.PushChangesAsync()).Written);
        Assert.Equal(0, src.PendingChanges);
        var db = Remote(t);
        Assert.Equal(new long[] { 1, 3, 4 }, db.Keys.OrderBy(k => k));
        Assert.Equal(("bolt", 7L, 2L), db[1]);                 // updated, version incremented
        Assert.Equal(("gear", 10L, 1L), db[3]);                // untouched
        Assert.Equal(("spring 弹簧", 3L, 1L), db[4]);

        // After a refresh the local versions match again and the next edit goes through.
        await src.RefreshAsync();
        local.Patch(1L, R(("qty", 8L)));
        await src.PushChangesAsync();
        Assert.Equal(("bolt", 8L, 3L), Remote(t)[1]);
    }

    [SkippableFact]
    public async Task Write_Back_Detects_A_Version_Conflict_And_Applies_Nothing()
    {
        Require();
        var (t, src) = Items("wb_conflict");
        var local = Ctx.Datasets.GetTable("wb_conflict");
        Exec($"UPDATE {Q(t)} SET {Q("qty")} = 99, {Q("version")} = {Q("version")} + 1 WHERE {Q("id")} = 3");   // someone else
        local.Insert(R(("id", 5L), ("name", "washer"), ("qty", 1L), ("version", 1L)));
        local.Patch(3L, R(("name", "gear-2")));
        var ex = await Assert.ThrowsAsync<WriteConflictException>(() => src.PushChangesAsync());
        Assert.Equal("version_conflict", ex.Code);
        Assert.Equal(new object[] { 3L }, ex.Key);
        var db = Remote(t);
        Assert.False(db.ContainsKey(5));                        // the insert in the same push was rolled back
        Assert.Equal(("gear", 99L, 2L), db[3]);                 // the other writer's change stands
        Assert.Equal(2, src.PendingChanges);                    // nothing is lost locally

        Exec($"DELETE FROM {Q(t)} WHERE {Q("id")} = 1");        // removed remotely, edited locally
        await src.RefreshAsync();                               // (refresh is a source write: not tracked)
        local.Patch(2L, R(("qty", 1L)));
        Exec($"DELETE FROM {Q(t)} WHERE {Q("id")} = 2");
        var gone = await Assert.ThrowsAsync<WriteConflictException>(() => src.PushChangesAsync());
        Assert.Contains("deleted", gone.Message);
    }

    [SkippableFact]
    public async Task Write_Back_Rolls_Back_Everything_When_One_Row_Fails()
    {
        Require();
        var (t, src) = Items("wb_partial");
        var local = Ctx.Datasets.GetTable("wb_partial");
        local.Insert(R(("id", 6L), ("name", "cog"), ("qty", 2L), ("version", 1L)));
        local.Patch(2L, R(("name", "nut-2")));
        local.Patch(1L, R(("qty", -1L)));                       // violates the database CHECK
        await Assert.ThrowsAnyAsync<DbException>(() => src.PushChangesAsync());
        var db = Remote(t);
        Assert.False(db.ContainsKey(6));
        Assert.Equal(("nut", 10L, 1L), db[2]);
        Assert.Equal(("bolt", 10L, 1L), db[1]);
        Assert.Equal(3, src.PendingChanges);

        local.Patch(1L, R(("qty", 5L)));                        // fix locally, push again
        Assert.Equal(3, (await src.PushChangesAsync()).Written);
        db = Remote(t);
        Assert.True(db.ContainsKey(6));
        Assert.Equal(("nut-2", 10L, 2L), db[2]);
        Assert.Equal(("bolt", 5L, 2L), db[1]);
    }

    // ── 9B-07 cancellation and timeout ───────────────────────────

    [SkippableFact]
    public async Task Cancellation_Reaches_The_Driver_And_Stops_A_Running_Statement()
    {
        Require();
        var v = View("slow_cancel");
        Exec(SlowView(v));
        var sql = Connector();
        using (var already = new CancellationTokenSource())
        {
            already.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sql.ReadAsync(new ReadRequest(new DatasetRef(v)), already.Token));
        }
        Skip.IfNot(StatementCancel, $"{Dialect.Name}: the driver's DbCommand.Cancel does not interrupt a running statement");
        var commands = Log(sql);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sql.ReadAsync(new ReadRequest(new DatasetRef(v)), cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"the statement ran {sw.Elapsed} after cancellation");
        Assert.Contains(commands, c => c.Text.Contains(Q(v)));
        // The connection is usable again afterwards.
        Assert.NotNull(await sql.DiscoverAsync(default));
    }

    [SkippableFact]
    public async Task Command_Timeout_Is_Passed_To_The_Driver()
    {
        Require();
        var v = View("slow_timeout");
        Exec(SlowView(v));
        var sql = Connector(new ConnectionOptions { Timeout = TimeSpan.FromSeconds(2) });
        var commands = Log(sql);
        await sql.DiscoverAsync(default);
        Assert.All(commands, c => Assert.Equal(2, c.Timeout));
        var options = new ConnectionOptions(); options["command_timeout"] = "7";
        var other = Connector(options);
        other.Executing += c => Assert.Equal(7, c.CommandTimeout);
        await other.DiscoverAsync(default);
        if (!StatementTimeouts) return;
        var sw = Stopwatch.StartNew();
        var ex = await Record.ExceptionAsync(() => sql.ReadAsync(new ReadRequest(new DatasetRef(v)), default));
        Assert.NotNull(ex);
        Assert.IsNotType<OperationCanceledException>(ex);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"the 2 s timeout took {sw.Elapsed}");
    }
}

public sealed class PostgreSqlDatabaseTests : RealDatabaseSuite
{
    protected override string EnvVar => "DATACORE_TEST_PG";
    protected override SqlDialect Dialect => SqlDialect.PostgreSql;
    protected override DbConnection Connect() => new Npgsql.NpgsqlConnection(ConnectionString);
    protected override string SlowView(string name) => $"CREATE VIEW {Q(name)} AS SELECT 1 AS id FROM pg_sleep(30)";
    protected override string UnsupportedColumnTable(string name) => $"CREATE TABLE {Q(name)} (id BIGINT PRIMARY KEY, shape INTEGER[]); INSERT INTO {Q(name)} VALUES (1, ARRAY[1,2])";
    protected override string JsonType => "jsonb";
    protected override DataTypeKind ReadsBackAs(DataTypeKind k) => k switch
    {
        DataTypeKind.UInt32 => DataTypeKind.Int64, DataTypeKind.UInt64 => DataTypeKind.Decimal, _ => base.ReadsBackAs(k)
    };
}

public sealed class MySqlDatabaseTests : RealDatabaseSuite
{
    protected override string EnvVar => "DATACORE_TEST_MYSQL";
    protected override SqlDialect Dialect => SqlDialect.MySql;
    protected override DbConnection Connect() => new MySqlConnector.MySqlConnection(ConnectionString);
    protected override string SlowView(string name) => $"CREATE VIEW {Q(name)} AS SELECT 1 AS id, SLEEP(30) AS s";
    protected override string UnsupportedColumnTable(string name) => $"CREATE TABLE {Q(name)} (id BIGINT PRIMARY KEY, shape POINT); INSERT INTO {Q(name)} VALUES (1, POINT(1, 2))";
    protected override string JsonType => "JSON";
}

public sealed class SqlServerDatabaseTests : RealDatabaseSuite
{
    protected override string EnvVar => "DATACORE_TEST_MSSQL";
    protected override SqlDialect Dialect => SqlDialect.SqlServer;
    protected override DbConnection Connect() => new Microsoft.Data.SqlClient.SqlConnection(ConnectionString);
    protected override string SlowView(string name) => $"CREATE VIEW {Q(name)} AS SELECT COUNT_BIG(*) AS id FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c CROSS JOIN sys.all_objects d";
    protected override string UnsupportedColumnTable(string name) => $"CREATE TABLE {Q(name)} (id BIGINT PRIMARY KEY, shape GEOGRAPHY); INSERT INTO {Q(name)} VALUES (1, geography::Point(47.6, -122.3, 4326))";
    protected override string JsonType => "nvarchar(max)";
    protected override DataTypeKind ReadsBackAs(DataTypeKind k) => k switch
    {
        DataTypeKind.UInt32 => DataTypeKind.Int64, DataTypeKind.UInt64 => DataTypeKind.Decimal, _ => base.ReadsBackAs(k)
    };
}

/// <summary>The same suite in-process on SQLite (never skipped).</summary>
public sealed class SqliteDatabaseTests : RealDatabaseSuite
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "dc-real-" + Guid.NewGuid().ToString("N") + ".sqlite");
    protected override string EnvVar => "DATACORE_TEST_SQLITE_UNUSED";
    protected override SqlDialect Dialect => SqlDialect.Sqlite;
    protected override DbConnection Connect() => new SqliteConnection($"Data Source={_file};Foreign Keys=True");
    protected override string ConnectionString => _file;
    protected override string SlowView(string name) => $"CREATE VIEW {Q(name)} AS WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 1000) SELECT COUNT(*) AS id FROM c";
    protected override string UnsupportedColumnTable(string name) => null;
    protected override string JsonType => "TEXT";
    protected override bool StatementTimeouts => false;   // Microsoft.Data.Sqlite's CommandTimeout only bounds lock waits
    protected override bool StatementCancel => false;     // Microsoft.Data.Sqlite's Cancel does not interrupt sqlite3_step
    public override void Dispose()
    {
        base.Dispose();
        SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch (IOException) { }
    }
}
