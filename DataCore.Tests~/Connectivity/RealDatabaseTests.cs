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
        foreach (var sql in Cleanup) try { Exec(sql); } catch (DbException) { }
    }

    /// <summary>Statements run after the tables are dropped (e.g. DROP TYPE).</summary>
    protected readonly List<string> Cleanup = new();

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
        var pages = log.Select(c => c.Text).Where(s => s.Contains($" FROM {Q(t)}") && !s.Contains("COUNT(")).ToList();
        Assert.Equal(3, pages.Count);
        if (Dialect.LimitStyle == "top")
        {
            Assert.StartsWith("SELECT TOP (26) ", pages[0]);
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

        // The local copy takes the new versions from the push: the next edit goes through without a refresh.
        Assert.Equal(2L, local.Find(1L)["version"]);
        Assert.Equal(1L, local.Find(4L)["version"]);
        Assert.Equal(0, src.PendingChanges);                   // following the versions is not a local edit
        local.Patch(1L, R(("qty", 8L)));
        await src.PushChangesAsync();
        Assert.Equal(("bolt", 8L, 3L), Remote(t)[1]);
        Assert.Equal(3L, local.Find(1L)["version"]);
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

        // Edited locally, removed remotely.
        var (t2, src2) = Items("wb_conflict2");
        Ctx.Datasets.GetTable("wb_conflict2").Patch(2L, R(("qty", 1L)));
        Exec($"DELETE FROM {Q(t2)} WHERE {Q("id")} = 2");
        var gone = await Assert.ThrowsAsync<WriteConflictException>(() => src2.PushChangesAsync());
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

    [SkippableFact]
    public async Task Write_Back_Checks_The_Version_Of_Deletes()
    {
        Require();
        var (t, src) = Items("wb_delete");
        var local = Ctx.Datasets.GetTable("wb_delete");
        Exec($"UPDATE {Q(t)} SET {Q("qty")} = 42, {Q("version")} = {Q("version")} + 1 WHERE {Q("id")} = 3");   // edited remotely
        local.Delete(3L);                                       // deleted locally from the stale copy
        local.Delete(2L);                                       // a clean delete in the same push
        var ex = await Assert.ThrowsAsync<WriteConflictException>(() => src.PushChangesAsync());
        Assert.Equal(new object[] { 3L }, ex.Key);
        var db = Remote(t);
        Assert.Equal(("gear", 42L, 2L), db[3]);                 // the remote edit is not lost
        Assert.True(db.ContainsKey(2));                         // and the other delete was rolled back
        Assert.Equal(2, src.PendingChanges);

        // Edited, then deleted locally: still checked against the version that was read.
        var (t2, src2) = Items("wb_delete2");
        var local2 = Ctx.Datasets.GetTable("wb_delete2");
        local2.Patch(1L, R(("qty", 1L)));
        local2.Delete(1L);
        Exec($"UPDATE {Q(t2)} SET {Q("version")} = 7 WHERE {Q("id")} = 1");
        await Assert.ThrowsAsync<WriteConflictException>(() => src2.PushChangesAsync());
        Exec($"UPDATE {Q(t2)} SET {Q("version")} = 1 WHERE {Q("id")} = 1");
        Assert.Equal(1, (await src2.PushChangesAsync()).Written);
        Assert.False(Remote(t2).ContainsKey(1));
    }

    // ── review fixes: decimals, paging ───────────────────────────

    /// <summary>Native types for a column with more fractional digits than .NET's decimal, and one with a larger magnitude (null: not applicable).</summary>
    protected virtual (string Fraction, string Large, string LargeValue)? WideDecimals => null;

    [SkippableFact]
    public async Task Decimals_That_Do_Not_Fit_Are_Refused_And_Wide_Ones_Read_Clearly()
    {
        Require();
        Skip.If(Dialect.TypeAffinity, "SQLite has no fixed-point decimal column");
        var t = Table("money");
        Exec($"CREATE TABLE {Q(t)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q("amount")} DECIMAL(10,2))");
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("amount", DataType.Decimal).Build();
        var sql = Connector();
        Task Write(long id, decimal v) => sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, new List<object[]> { new object[] { id, v } }), default);
        await Write(1, 12.50m);                                // trailing zeros are not extra places
        await Write(2, 12345678.99m);                          // exactly 8 + 2 digits
        var scale = await Assert.ThrowsAsync<ConstraintViolationException>(() => Write(3, 1.234m));
        Assert.Contains("would round", scale.Message);
        var size = await Assert.ThrowsAsync<ConstraintViolationException>(() => Write(4, 123456789.5m));
        Assert.Contains("integer digits", size.Message);
        Assert.Equal(2L, Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {Q(t)}")));
        var read = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)), default);
        Assert.Equal(new[] { 12.5m, 12345678.99m }, read.Rows.OrderBy(r => (long)r[0]).Select(r => (decimal)r[1]));

        if (WideDecimals is not (var frac, var large, var largeValue)) return;
        var w = Table("wide");
        Exec($"CREATE TABLE {Q(w)} ({Q("id")} BIGINT NOT NULL PRIMARY KEY, {Q("frac")} {frac}, {Q("big")} {large})");
        Exec($"INSERT INTO {Q(w)} ({Q("id")}, {Q("frac")}, {Q("big")}) VALUES (1, 1.123456789012345678901234567890, {largeValue})");
        var fracOnly = await sql.ReadAsync(new ReadRequest(new DatasetRef(w)) { Fields = new[] { "id", "frac" } }, default);
        Assert.Equal(decimal.Parse("1.123456789012345678901234567890", CultureInfo.InvariantCulture), fracOnly.Rows[0][1]);   // rounded to the nearest decimal
        var bigEx = await Assert.ThrowsAsync<ConnectorException>(() => sql.ReadAsync(new ReadRequest(new DatasetRef(w)), default));
        Assert.Contains($"'{w}.big'", bigEx.Message);
        Assert.Contains("outside the range of a .NET decimal", bigEx.Message);
    }

    [SkippableFact]
    public void Paging_Without_A_Key_Or_With_Cursor_Ties_Reads_Every_Row_Exactly_Once()
    {
        Require();
        var t = Table("nokey");
        Exec($"CREATE TABLE {Q(t)} ({Q("grp")} INTEGER NOT NULL, {Q("label")} {Dialect.ColumnType(DataType.String)} NOT NULL)");
        var expected = new List<string>();
        for (int i = 0; i < 30; i++)
        {
            var label = "r" + (i % 7);                          // duplicates in every column
            Exec($"INSERT INTO {Q(t)} ({Q("grp")}, {Q("label")}) VALUES ({i % 3}, '{label}')");
            expected.Add((i % 3) + "|" + label);
        }
        expected.Sort(StringComparer.Ordinal);
        List<string> ReadAll(ConnectionOptions o)
        {
            var sql = Connector(o);
            var rows = new List<string>();
            string token = null;
            int pages = 0;
            do
            {
                var page = sql.ReadAsync(new ReadRequest(new DatasetRef(t)) { PageToken = token }, default).GetAwaiter().GetResult();
                rows.AddRange(page.Rows.Select(r => Convert.ToInt64(r[0]) + "|" + r[1]));
                token = page.NextPageToken;
                Assert.True(++pages < 50, "paging did not end");
            } while (token != null);
            rows.Sort(StringComparer.Ordinal);
            return rows;
        }
        var plain = new ConnectionOptions(); plain["page_size"] = "4";
        Assert.Equal(expected, ReadAll(plain));
        var cursor = new ConnectionOptions(); cursor["page_size"] = "4"; cursor["cursor_field"] = "grp";
        Assert.Equal(expected, ReadAll(cursor));

        var zero = new ConnectionOptions(); zero["page_size"] = "0";
        var ex = Assert.Throws<ArgumentException>(() => Connector(zero).ReadAsync(new ReadRequest(new DatasetRef(t)), default).GetAwaiter().GetResult());
        Assert.Contains("page_size", ex.Message);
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
    protected override (string, string, string)? WideDecimals => ("numeric", "numeric", "1e40");
    protected override DataTypeKind ReadsBackAs(DataTypeKind k) => k switch
    {
        DataTypeKind.UInt32 => DataTypeKind.Int64, DataTypeKind.UInt64 => DataTypeKind.Decimal, _ => base.ReadsBackAs(k)
    };

    [SkippableFact]
    public async Task User_Defined_Types_Enum_And_Citext_Read_As_Text_Without_Unsafe_Pushdown()
    {
        Require();
        var typeName = "dcmood_" + Guid.NewGuid().ToString("N").Substring(0, 6);
        Exec("CREATE EXTENSION IF NOT EXISTS citext");
        Exec("CREATE EXTENSION IF NOT EXISTS hstore");
        Exec($"CREATE TYPE {Q(typeName)} AS ENUM ('happy', 'sad')");
        Cleanup.Add($"DROP TYPE IF EXISTS {Q(typeName)}");
        {
            var t = Table("udt");
            Exec($"CREATE TABLE {Q(t)} (id BIGINT PRIMARY KEY, mood {Q(typeName)}, name citext, tags hstore)");
            Exec($"INSERT INTO {Q(t)} VALUES (1, 'happy', 'Alice', 'a=>1'), (2, 'sad', 'bob', NULL)");
            var sql = Connector();
            var log = Log(sql);
            var schema = await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => sql.GetSchemaAsync(new DatasetRef(t), default));
            Assert.Contains($"'{t}.tags'", schema.Message);
            Assert.Contains("hstore", schema.Message);
            Ctx.Sources.Register("udt", sql, new SourceOptions { Dataset = t });
            var read = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)) { Fields = new[] { "id", "mood", "name" } }, default);
            Assert.Equal(DataTypeKind.String, read.Schema["mood"].Type.Kind);
            Assert.Equal(DataTypeKind.String, read.Schema["name"].Type.Kind);
            Assert.Equal(new object[] { 1L, "happy", "Alice" }, read.Rows.Single(r => (long)r[0] == 1));
            log.Clear();
            var filter = new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("name"), new LiteralExpr("alice"));
            var r1 = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)) { Fields = new[] { "id", "name" }, Filter = filter }, default);
            Assert.False(r1.FilterApplied);                                    // citext ignores case: DataCore filters
            Assert.DoesNotContain(log, c => c.Text.Contains($"FROM {Q(t)} WHERE"));
            var r2 = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)) { Fields = new[] { "id", "mood" }, Filter = new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("mood"), new LiteralExpr("sad")) }, default);
            Assert.False(r2.FilterApplied);                                    // enum = text has no operator: DataCore filters
        }
    }

    [SkippableFact]
    public void Char_Padding_Does_Not_Change_String_Filter_Results()
    {
        Require();
        var t = Table("padded");
        Exec($"CREATE TABLE {Q(t)} (id BIGINT PRIMARY KEY, code char(5), name varchar(20))");
        Exec($"INSERT INTO {Q(t)} VALUES (1, 'ab', 'ab'), (2, 'abc', 'ab ')");
        var sql = Connector();
        var log = Log(sql);
        Ctx.Sources.Register("local", Connector(), new SourceOptions { Mode = SourceMode.Import, Dataset = t, Target = "local" });
        Ctx.Sources.Register("remote", sql, new SourceOptions { Dataset = t });
        foreach (var (col, v) in new[] { ("code", "ab"), ("code", "ab   "), ("name", "ab"), ("name", "ab ") })
        {
            log.Clear();
            var a = Ctx.Queries.Execute(Query.From("local").Where(col, Equal, v).Plan).Column<long>("id").OrderBy(x => x);
            var b = Ctx.Queries.Execute(Query.From("remote").Where(col, Equal, v).Plan).Column<long>("id").OrderBy(x => x);
            Assert.True(a.SequenceEqual(b), $"{col} = '{v}': import [{string.Join(",", a)}] vs reference [{string.Join(",", b)}]");
            Assert.Equal(col == "name", log.Any(c => c.Text.Contains($"FROM {Q(t)} WHERE")));   // varchar is exact; char(n) pads, so DataCore filters
        }
    }

    [SkippableFact]
    public async Task Naive_Timestamps_Are_Utc_Whatever_The_Session_Time_Zone()
    {
        Require();
        var oslo = new Npgsql.NpgsqlConnectionStringBuilder(ConnectionString) { Timezone = "Europe/Oslo" }.ConnectionString;
        var t = Table("times");
        Exec($"CREATE TABLE {Q(t)} (id BIGINT PRIMARY KEY, naive timestamp, zoned timestamptz)");
        var sql = new SqlConnector(() => new Npgsql.NpgsqlConnection(oslo), Dialect);
        var noon = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("naive", DataType.Timestamp).Add("zoned", DataType.Timestamp).Build();
        await sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, new List<object[]> { new object[] { 1L, noon, noon }, new object[] { 2L, noon.AddHours(2), noon.AddHours(2) } }), default);
        Assert.Equal("2024-06-01 12:00:00", Scalar($"SELECT naive::text FROM {Q(t)} WHERE id = 1"));   // UTC wall clock, not shifted by Oslo's +02
        var read = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)), default);
        var row = read.Rows.Single(r => (long)r[0] == 1);
        Assert.Equal(noon, row[1]);
        Assert.Equal(noon, row[2]);

        var options = new ConnectionOptions(); options["cursor_field"] = "naive";
        await sql.ConnectAsync(options, default);
        var after = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)) { Since = DataValues.ToCanonicalString(noon) }, default);
        Assert.Equal(new[] { 2L }, after.Rows.Select(r => (long)r[0]));            // the cursor compares in UTC too
    }
}

public sealed class MySqlDatabaseTests : RealDatabaseSuite
{
    protected override string EnvVar => "DATACORE_TEST_MYSQL";
    protected override SqlDialect Dialect => SqlDialect.MySql;
    protected override DbConnection Connect() => new MySqlConnector.MySqlConnection(ConnectionString);
    protected override string SlowView(string name) => $"CREATE VIEW {Q(name)} AS SELECT 1 AS id, SLEEP(30) AS s";
    protected override string UnsupportedColumnTable(string name) => $"CREATE TABLE {Q(name)} (id BIGINT PRIMARY KEY, shape POINT); INSERT INTO {Q(name)} VALUES (1, POINT(1, 2))";
    protected override string JsonType => "JSON";
    protected override (string, string, string)? WideDecimals => ("decimal(65,30)", "decimal(65,0)", "1" + new string('0', 34));

    [SkippableFact]
    public async Task Timestamp_Columns_Do_Not_Follow_The_Session_Time_Zone()
    {
        Require();
        var t = Table("times");
        Exec($"CREATE TABLE {Q(t)} (id BIGINT PRIMARY KEY, ts TIMESTAMP(6) NULL, dt DATETIME(6) NULL)");
        var sql = Connector();
        var noon = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("ts", DataType.Timestamp).Add("dt", DataType.Timestamp).Build();
        await sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Append, schema, new List<object[]> { new object[] { 1L, noon, noon } }), default);
        // Another client in +02:00 writes 14:00 local, i.e. 12:00 UTC, into the TIMESTAMP column.
        Exec($"SET time_zone = '+02:00'; INSERT INTO {Q(t)} (id, ts) VALUES (2, '2024-06-01 14:00:00')");
        Assert.Equal("2024-06-01 12:00:00.000000", Convert.ToString(Scalar($"SET time_zone = '+00:00'; SELECT CAST(ts AS CHAR) FROM {Q(t)} WHERE id = 1")));
        var read = await sql.ReadAsync(new ReadRequest(new DatasetRef(t)), default);
        Assert.Equal(noon, read.Rows.Single(r => (long)r[0] == 1)[1]);
        Assert.Equal(noon, read.Rows.Single(r => (long)r[0] == 1)[2]);
        Assert.Equal(noon, read.Rows.Single(r => (long)r[0] == 2)[1]);
    }

    [SkippableFact]
    public async Task Unchanged_Upserts_Do_Not_Insert_When_The_Driver_Reports_Affected_Rows()
    {
        Require();
        var t = Table("affected");
        Exec($"CREATE TABLE {Q(t)} (id BIGINT PRIMARY KEY, name VARCHAR(20) NOT NULL)");
        Exec($"INSERT INTO {Q(t)} VALUES (1, 'same')");
        var cs = ConnectionString + ";UseAffectedRows=true";
        var sql = new SqlConnector(() => new MySqlConnector.MySqlConnection(cs), Dialect);
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("name", DataType.String).PrimaryKey("id").Build();
        var result = await sql.WriteAsync(new WriteRequest(new DatasetRef(t), ChangeOperation.Upsert, schema, new List<object[]> { new object[] { 1L, "same" }, new object[] { 2L, "new" } }), default);
        Assert.Equal(2, result.Written);
        Assert.Equal(2L, Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {Q(t)}")));
    }
}

public sealed class SqlServerDatabaseTests : RealDatabaseSuite
{
    private static readonly Lazy<string> TestDatabase = new(() =>
    {
        var given = Environment.GetEnvironmentVariable("DATACORE_TEST_MSSQL");
        using (var c = new Microsoft.Data.SqlClient.SqlConnection(given))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "IF DB_ID('datacore_test') IS NULL CREATE DATABASE datacore_test";
            cmd.ExecuteNonQuery();
        }
        return new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(given) { InitialCatalog = "datacore_test" }.ConnectionString;
    });

    protected override string EnvVar => "DATACORE_TEST_MSSQL";
    /// <summary>Tables go in a database of their own, not in <c>master</c>.</summary>
    protected override string ConnectionString => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVar)) ? null : TestDatabase.Value;
    protected override SqlDialect Dialect => SqlDialect.SqlServer;
    protected override DbConnection Connect() => new Microsoft.Data.SqlClient.SqlConnection(ConnectionString);
    protected override string SlowView(string name) => $"CREATE VIEW {Q(name)} AS SELECT COUNT_BIG(*) AS id FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c CROSS JOIN sys.all_objects d";
    protected override string UnsupportedColumnTable(string name) => $"CREATE TABLE {Q(name)} (id BIGINT PRIMARY KEY, shape GEOGRAPHY); INSERT INTO {Q(name)} VALUES (1, geography::Point(47.6, -122.3, 4326))";
    protected override string JsonType => "nvarchar(max)";
    protected override (string, string, string)? WideDecimals => ("decimal(38,30)", "decimal(38,0)", "1" + new string('0', 37));
    protected override DataTypeKind ReadsBackAs(DataTypeKind k) => k switch
    {
        DataTypeKind.UInt32 => DataTypeKind.Int64, DataTypeKind.UInt64 => DataTypeKind.Decimal, _ => base.ReadsBackAs(k)
    };

    [SkippableFact]
    public void Tests_Run_Outside_Master()
    {
        Require();
        Assert.Equal("datacore_test", Scalar("SELECT DB_NAME()"));
    }

    [SkippableFact]
    public async Task Identity_Computed_And_Rowversion_Columns_Are_Never_Written_And_Rowversion_Can_Be_The_Version()
    {
        Require();
        var t = Table("stock");
        Exec($"CREATE TABLE {Q(t)} (id BIGINT NOT NULL PRIMARY KEY, seq INT IDENTITY(1,1) NOT NULL, qty BIGINT NOT NULL, twice AS (qty * 2), rv ROWVERSION)");
        Exec($"INSERT INTO {Q(t)} (id, qty) VALUES (1, 10), (2, 20)");
        var options = new ConnectionOptions(); options["version_field"] = "rv";
        var src = Ctx.Sources.Register("stock", Connector(options), new SourceOptions { Mode = SourceMode.Synchronization, Dataset = t, Key = new[] { "id" }, AllowWrite = true, Connection = options });
        var local = Ctx.Datasets.GetTable("stock");
        var rv1 = (byte[])local.Find(1L)["rv"];

        local.Patch(1L, R(("qty", 11L)));
        local.Insert(R(("id", 3L), ("seq", 0), ("qty", 30L), ("twice", 0L), ("rv", new byte[8])));   // placeholders: the database fills them
        await src.PushChangesAsync();
        Assert.Equal(22L, Convert.ToInt64(Scalar($"SELECT twice FROM {Q(t)} WHERE id = 1")));
        Assert.Equal(3L, Convert.ToInt64(Scalar($"SELECT seq FROM {Q(t)} WHERE id = 3")));
        var rvNow = (byte[])Scalar($"SELECT rv FROM {Q(t)} WHERE id = 1");
        Assert.NotEqual(rv1, rvNow);
        Assert.Equal(rvNow, (byte[])local.Find(1L)["rv"]);                    // the new rowversion came back
        Assert.Equal((byte[])Scalar($"SELECT rv FROM {Q(t)} WHERE id = 3"), (byte[])local.Find(3L)["rv"]);

        local.Patch(1L, R(("qty", 12L)));                                       // second edit: no false conflict
        await src.PushChangesAsync();
        Exec($"UPDATE {Q(t)} SET qty = 99 WHERE id = 2");                        // someone else bumps row 2's rowversion
        local.Patch(2L, R(("qty", 21L)));
        await Assert.ThrowsAsync<WriteConflictException>(() => src.PushChangesAsync());
        Assert.Equal(99L, Convert.ToInt64(Scalar($"SELECT qty FROM {Q(t)} WHERE id = 2")));
    }

    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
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

    [Fact]
    public async Task Declared_Types_Follow_Sqlite_Affinity()
    {
        var t = Table("affinity");
        Exec($"CREATE TABLE {Q(t)} (id INTEGER PRIMARY KEY, a MEDIUMINT, b BIT, c, d NUM, e VARCHAR(10), f DOUBLE PRECISION, g BLOB, h, i UNSIGNED BIG INT, j TINYINT(1))");
        Exec($"INSERT INTO {Q(t)} VALUES (1, 5, 1, 3, 2.5, 'x', 1.5, x'00ff', 'text', 7, 0)");
        var sql = Connector();
        var s = await sql.GetSchemaAsync(new DatasetRef(t), default);
        var kinds = s.Fields.ToDictionary(f => f.Name, f => f.Type.Kind);
        Assert.Equal(DataTypeKind.Int64, kinds["a"]);
        Assert.Equal(DataTypeKind.Bool, kinds["b"]);
        Assert.Equal(DataTypeKind.Int64, kinds["c"]);      // no declared type: typed from what it stores
        Assert.Equal(DataTypeKind.Float64, kinds["d"]);    // NUMERIC affinity holding a real
        Assert.Equal(DataTypeKind.String, kinds["e"]);
        Assert.Equal(DataTypeKind.Float64, kinds["f"]);
        Assert.Equal(DataTypeKind.Binary, kinds["g"]);
        Assert.Equal(DataTypeKind.String, kinds["h"]);
        Assert.Equal(DataTypeKind.Int64, kinds["i"]);      // every name containing INT
        Assert.Equal(DataTypeKind.Int64, kinds["j"]);
        var row = (await sql.ReadAsync(new ReadRequest(new DatasetRef(t)), default)).Rows.Single();
        Assert.Equal(new object[] { 1L, 5L, true, 3L, 2.5, "x", 1.5 }, row.Take(7));
        Assert.Equal("text", row[8]);
    }

    [Fact]
    public void Nocase_And_Rtrim_Columns_Are_Compared_Ordinally()
    {
        var t = Table("collate");
        Exec($"CREATE TABLE {Q(t)} (id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE, b TEXT COLLATE RTRIM)");
        Exec($"INSERT INTO {Q(t)} VALUES (1, 'Alice', 'ab'), (2, 'alice', 'ab  ')");
        var sql = Connector();
        var log = Log(sql);
        Ctx.Sources.Register("local", Connector(), new SourceOptions { Mode = SourceMode.Import, Dataset = t, Target = "local" });
        Ctx.Sources.Register("remote", sql, new SourceOptions { Dataset = t });
        foreach (var q in new Func<Query, Query>[] { q => q.Where("a", Equal, "alice"), q => q.Where("b", Equal, "ab"), q => q.WhereIn("a", "ALICE", "Alice"), q => q.Where("b", NotEqual, "ab") })
        {
            log.Clear();
            var a = Ctx.Queries.Execute(q(Query.From("local")).Plan).Column<long>("id").OrderBy(x => x).ToList();
            var b = Ctx.Queries.Execute(q(Query.From("remote")).Plan).Column<long>("id").OrderBy(x => x).ToList();
            Assert.Equal(a, b);
            Assert.Single(a);
            Assert.Contains(log, c => c.Text.Contains("COLLATE BINARY"));     // pushed down, with the collation forced
        }
    }
}
