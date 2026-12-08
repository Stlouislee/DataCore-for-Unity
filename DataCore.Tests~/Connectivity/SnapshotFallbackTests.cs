using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>CHECKLIST P10 G: 10G-01 (SourceSnapshot.CaptureAsync), 10G-02 (Fallback, PersistentCache, ServingFallback).</summary>
public class SnapshotFallbackTests
{
    /// <summary>A remote traffic API that can be switched off (503) and whose data changes.</summary>
    private sealed class TrafficApi
    {
        public bool Down;
        public int Version = 1;
        public readonly FakeNetwork Net = new();
        public TrafficApi()
        {
            Net.Handler = req =>
            {
                if (Down) return FakeNetwork.Json("{\"error\":\"unreachable\"}", 503);
                var rows = Enumerable.Range(1, 5).Select(i => $"{{\"road\":\"r{i}\",\"lanes\":{i},\"speed\":{(i * 10 + Version) / 2.0 + 0.25},\"open\":{(i % 2 == 0 ? "true" : "false")},\"v\":{Version}}}");
                return FakeNetwork.Json("[" + string.Join(",", rows) + "]");
            };
        }
    }

    private static DataContext Context(IFileSystem fs, TrafficApi api)
        => DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: fs, network: api.Net) });

    private static HttpConnector Http() => new HttpConnector();

    private static SourceOptions Remote(SourceMode mode, string fallback = null, string cache = null)
    {
        var o = new SourceOptions { Mode = mode, Dataset = "traffic", CacheTtl = TimeSpan.Zero, Fallback = fallback, PersistentCache = cache };
        o.Connection["url"] = "https://api.example.test";
        o.Connection.Retry = RetryPolicy.None;
        return o;
    }

    private static List<object[]> Rows(DataContext ctx, string dataset)
        => ctx.Queries.Execute(Query.From(dataset).OrderBy("road").Plan).Rows.Select(r => r.ToArray()).ToList();

    private static object[] V(DataContext ctx, string dataset) => ctx.Queries.Execute(Query.From(dataset).Plan).Column("v");

    // ── 10G-01 ────────────────────────────────────────────────────

    [Fact]
    public async Task Snapshot_Reads_Back_Through_FileConnector_With_The_Same_Result()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi();
        using var ctx = Context(fs, api);
        ctx.Sources.Register("traffic", Http(), Remote(SourceMode.Reference));
        var before = DateTimeOffset.UtcNow;

        var info = await SourceSnapshot.CaptureAsync(ctx, "traffic", fs, "snapshots/traffic.parquet");

        Assert.Equal(5, info.Rows);
        Assert.Equal("parquet", info.Format);
        Assert.True(info.CapturedAt >= before);
        Assert.Equal(64, info.Sha256.Length);
        var side = SourceSnapshot.ReadInfo(fs, "snapshots/traffic.parquet");
        Assert.Equal(info.Sha256, side.Sha256);
        Assert.Equal(info.CapturedAt, side.CapturedAt);
        Assert.Equal("traffic", side.Source);
        Assert.Equal(info.Schema.Fields.Select(f => (f.Name, f.Type)), side.Schema.Fields.Select(f => (f.Name, f.Type)));

        // Read back with the ordinary file connector: same schema, same rows.
        ctx.Sources.Register("snap", new FileConnector(), new SourceOptions { Mode = SourceMode.Reference, Dataset = "snapshots/traffic.parquet" });
        var live = ctx.Queries.Execute(Query.From("traffic").OrderBy("road").Plan);
        var back = ctx.Queries.Execute(Query.From("snap").OrderBy("road").Plan);
        Assert.Equal(live.Schema.Fields.Select(f => f.Name), back.Schema.Fields.Select(f => f.Name));
        Assert.Equal(Rows(ctx, "traffic"), Rows(ctx, "snap"));
        Assert.Contains(ctx.Security.AuditLog, e => e.Action == AroAro.DataCore.Security.DataAction.Export && e.Resource == "traffic");
    }

    [Fact]
    public async Task Snapshot_Of_An_Imported_Source_Writes_Its_Local_Dataset_In_Any_Writable_Format()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi();
        using var ctx = Context(fs, api);
        ctx.Sources.Register("traffic", Http(), Remote(SourceMode.Import));
        ctx.Datasets.GetTable("traffic").Insert(new Dictionary<string, object> { ["road"] = "local", ["lanes"] = 9L });   // local edit is part of the current data

        var info = await SourceSnapshot.CaptureAsync(ctx, "traffic", fs, "snap/traffic.csv", format: "csv");

        Assert.Equal(6, info.Rows);
        ctx.Sources.Register("csv", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "snap/traffic.csv" });
        Assert.Equal(6, ctx.Datasets.GetTable("csv").Count);
        Assert.Throws<ResourceNotFoundException>(() => SourceSnapshot.CaptureAsync(ctx, "missing", fs, "x.parquet").GetAwaiter().GetResult());
    }

    // ── 10G-02 ────────────────────────────────────────────────────

    [Fact]
    public async Task Cached_Reference_Serves_Fallback_Then_Live_Then_Memory_Then_Persistent_Cache_After_Restart()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi { Version = 0 };
        DateTimeOffset shippedAt;
        using (var build = Context(fs, api))
        {
            build.Sources.Register("traffic", Http(), Remote(SourceMode.Reference));
            shippedAt = (await SourceSnapshot.CaptureAsync(build, "traffic", fs, "shipped/traffic.parquet")).CapturedAt;
        }

        api.Down = true;
        api.Version = 1;
        var events = new List<ConnectionStatus>();
        DateTimeOffset liveAt;
        using (var ctx = Context(fs, api))
        {
            var src = ctx.Sources.Register("traffic", Http(), Remote(SourceMode.CachedReference, "shipped/traffic.parquet", "cache/traffic.parquet"));
            src.StatusChanged += events.Add;

            // Offline from the start: the shipped snapshot, with its capture time.
            Assert.All(V(ctx, "traffic"), v => Assert.Equal(0L, v));
            Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
            Assert.Equal(shippedAt, src.DataTime);
            Assert.NotNull(src.LastError);
            Assert.False(fs.Exists("cache/traffic.parquet"));

            // Back online: live data, connected, and the persistent cache written.
            api.Down = false;
            var before = DateTimeOffset.UtcNow;
            Assert.All(V(ctx, "traffic"), v => Assert.Equal(1L, v));
            Assert.Equal(ConnectionState.Connected, src.Status.State);
            liveAt = src.DataTime.Value;
            Assert.True(liveAt >= before);
            Assert.True(fs.Exists("cache/traffic.parquet"));
            Assert.Equal(liveAt, SourceSnapshot.ReadInfo(fs, "cache/traffic.parquet").CapturedAt);

            // Offline again: the last live data from memory, dated when it was fetched.
            api.Down = true;
            Assert.All(V(ctx, "traffic"), v => Assert.Equal(1L, v));
            Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
            Assert.Equal(liveAt, src.DataTime);
        }
        Assert.Equal(new[] { ConnectionState.ServingFallback, ConnectionState.Connected, ConnectionState.ServingFallback }, events.Select(e => e.State));

        // App restarted offline: the persistent cache (newer than the shipped snapshot) is served.
        using (var ctx = Context(fs, api))
        {
            var src = ctx.Sources.Register("traffic", Http(), Remote(SourceMode.CachedReference, "shipped/traffic.parquet", "cache/traffic.parquet"));
            Assert.All(V(ctx, "traffic"), v => Assert.Equal(1L, v));
            Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
            Assert.Equal(liveAt, src.DataTime);
        }
    }

    [Fact]
    public void Reference_Source_Falls_Back_And_Filters_Locally_Then_Recovers()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi { Version = 0 };
        using var ctx = Context(fs, api);
        ctx.Sources.Register("seed", Http(), Remote(SourceMode.Reference));
        SourceSnapshot.CaptureAsync(ctx, "seed", fs, "shipped/traffic.parquet").GetAwaiter().GetResult();

        api.Down = true;
        api.Version = 2;
        var src = ctx.Sources.Register("traffic", Http(), Remote(SourceMode.Reference, "shipped/traffic.parquet"));
        var states = new List<ConnectionState>();
        src.StatusChanged += s => states.Add(s.State);
        var wide = ctx.Queries.Execute(Query.From("traffic").Where("lanes", CompareOp.GreaterOrEqual, 4L).Plan);
        Assert.Equal(2, wide.Count);
        Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
        Assert.NotNull(src.DataTime);

        api.Down = false;
        Assert.All(V(ctx, "traffic"), v => Assert.Equal(2L, v));
        Assert.Equal(ConnectionState.Connected, src.Status.State);
        Assert.Equal(new[] { ConnectionState.ServingFallback, ConnectionState.Connected }, states);
    }

    [Fact]
    public async Task Import_Offline_Fills_From_Fallback_And_A_Refresh_Recovers_Without_Losing_Newer_Data()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi { Version = 0 };
        using (var build = Context(fs, api))
        {
            build.Sources.Register("traffic", Http(), Remote(SourceMode.Reference));
            await SourceSnapshot.CaptureAsync(build, "traffic", fs, "shipped/traffic.parquet");
        }
        api.Down = true;
        api.Version = 3;
        using var ctx = Context(fs, api);
        var o = Remote(SourceMode.Import, "shipped/traffic.parquet", "cache/traffic.parquet");
        o.IfExists = ImportConflict.Replace;
        var src = ctx.Sources.Register("traffic", Http(), o);
        Assert.Equal(5, ctx.Datasets.GetTable("traffic").Count);
        Assert.Equal(ConnectionState.ServingFallback, src.Status.State);

        api.Down = false;
        await src.RefreshAsync();
        Assert.All(ctx.Datasets.GetTable("traffic").Records, r => Assert.Equal(3L, r["v"]));
        Assert.Equal(ConnectionState.Connected, src.Status.State);
        Assert.True(fs.Exists("cache/traffic.parquet"));

        // Offline again: the local (newer) data stays; it is not replaced by the snapshot.
        api.Down = true;
        await src.RefreshAsync();
        Assert.All(ctx.Datasets.GetTable("traffic").Records, r => Assert.Equal(3L, r["v"]));
        Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
        Assert.Equal(src.LastRefresh, src.DataTime);
    }

    [Fact]
    public void Without_A_Fallback_Errors_Still_Surface()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi { Down = true };
        using var ctx = Context(fs, api);
        Assert.ThrowsAny<Exception>(() => ctx.Sources.Register("traffic", Http(), Remote(SourceMode.Import)));
        var src = ctx.Sources.Register("ref", Http(), Remote(SourceMode.Reference, fallback: "missing.parquet"));
        Assert.ThrowsAny<Exception>(() => ctx.Queries.Execute(Query.From("ref").Plan));   // fallback set but absent: the error stands
        Assert.NotEqual(ConnectionState.ServingFallback, src.Status.State);
    }

    [Fact]
    public async Task A_Server_Refusal_Is_Not_Served_From_The_Fallback()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi();
        using var ctx = Context(fs, api);
        ctx.Sources.Register("seed", Http(), Remote(SourceMode.Reference));
        await SourceSnapshot.CaptureAsync(ctx, "seed", fs, "shipped/traffic.parquet");
        api.Net.Handler = _ => FakeNetwork.Json("{}", 403);
        ctx.Sources.Register("traffic", Http(), Remote(SourceMode.Reference, "shipped/traffic.parquet"));
        Assert.Throws<AroAro.DataCore.Security.AccessDeniedException>(() => ctx.Queries.Execute(Query.From("traffic").Plan));
    }

    // ── Review of #189: schema conformance, refusals, data time ──────────

    /// <summary>
    /// A snapshot whose columns differ from the live source: another order, <c>speed</c> and <c>open</c> missing,
    /// an <c>extra</c> column, and <c>lanes</c> as int32 (live: int64; converts without loss).
    /// </summary>
    private static void OddSnapshot(InMemoryFileSystem fs, string path, bool lossyLanes = false, bool numericRoad = false)
    {
        var schema = Schema.Builder().Add("v", DataType.Int64).Add("extra", DataType.String)
            .Add("lanes", lossyLanes ? DataType.Float64 : DataType.Int32).Add("road", numericRoad ? DataType.Int64 : DataType.String).Build();
        var rows = Enumerable.Range(1, 5).Select(i => new object[] { 0L, "x", lossyLanes ? (object)(i + 0.5) : i, numericRoad ? (object)(long)i : "r" + i }).ToList();
        using var s = fs.OpenWrite(path);
        new ParquetFormat().Write(s, schema, rows, new FormatOptions());
    }

    private static QueryResult Run(DataContext ctx, bool columnar)
        => ctx.Queries.Execute(Query.From("traffic").OrderBy("road").Plan, null, new QueryOptions { Columnar = columnar });

    [Theory]
    [InlineData(SourceMode.Reference, true)]
    [InlineData(SourceMode.Reference, false)]
    [InlineData(SourceMode.CachedReference, true)]
    [InlineData(SourceMode.CachedReference, false)]
    public void Online_Then_Offline_Maps_Snapshot_Columns_By_Name(SourceMode mode, bool columnar)
    {
        var fs = new InMemoryFileSystem();
        OddSnapshot(fs, "shipped/t.parquet");
        var api = new TrafficApi { Version = 8 };
        using var ctx = Context(fs, api);
        var src = ctx.Sources.Register("traffic", Http(), Remote(mode, "shipped/t.parquet"));
        var live = Run(ctx, columnar);
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, live.Column("road"));

        api.Down = true;
        var off = Run(ctx, columnar);
        Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
        Assert.Equal(live.Schema.Fields.Select(f => f.Name), off.Schema.Fields.Select(f => f.Name));   // the live schema stays
        if (mode == SourceMode.CachedReference)
        {
            // The last live data in memory comes before any snapshot; the snapshot is used after a restart (below).
            Assert.All(off.Column("v"), v => Assert.Equal(8L, v));
            return;
        }
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, off.Column("road"));
        Assert.Equal(new object[] { 1L, 2L, 3L, 4L, 5L }, off.Column("lanes"));                       // int32 → int64, lossless
        Assert.All(off.Column("v"), v => Assert.Equal(0L, v));
        Assert.All(off.Column("speed"), v => Assert.Null(v));                                            // missing in the snapshot: null
        Assert.DoesNotContain(off.Schema.Fields, f => f.Name == "extra");                                // extra in the snapshot: dropped
    }

    [Theory]
    [InlineData(SourceMode.Reference, true)]
    [InlineData(SourceMode.Reference, false)]
    [InlineData(SourceMode.CachedReference, true)]
    [InlineData(SourceMode.CachedReference, false)]
    public void Offline_Start_Then_Recover_Maps_Live_Columns_By_Name_Then_Uses_The_Live_Schema(SourceMode mode, bool columnar)
    {
        var fs = new InMemoryFileSystem();
        OddSnapshot(fs, "shipped/t.parquet");
        var api = new TrafficApi { Version = 8, Down = true };
        using var ctx = Context(fs, api);
        var src = ctx.Sources.Register("traffic", Http(), Remote(mode, "shipped/t.parquet"));
        var off = Run(ctx, columnar);
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, off.Column("road"));
        Assert.Equal(ConnectionState.ServingFallback, src.Status.State);

        api.Down = false;
        var on = Run(ctx, columnar);
        Assert.Equal(ConnectionState.Connected, src.Status.State);
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, on.Column("road"));
        Assert.All(on.Column("v"), v => Assert.Equal(8L, v));

        var next = Run(ctx, columnar);                                                                    // planned against the live schema now
        Assert.Contains(next.Schema.Fields, f => f.Name == "speed");
        Assert.DoesNotContain(next.Schema.Fields, f => f.Name == "extra");
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, next.Column("road"));
        Assert.All(next.Column("speed"), v => Assert.NotNull(v));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Lossy_Type_Difference_Is_Refused_Clearly_When_Going_Offline(bool columnar)
    {
        var fs = new InMemoryFileSystem();
        OddSnapshot(fs, "shipped/t.parquet", lossyLanes: true);                  // lanes 1.5, 2.5 … cannot be int64
        var api = new TrafficApi();
        using var ctx = Context(fs, api);
        ctx.Sources.Register("traffic", Http(), Remote(SourceMode.Reference, "shipped/t.parquet"));
        Run(ctx, columnar);
        api.Down = true;
        var all = Assert.ThrowsAny<Exception>(() => Run(ctx, columnar)).ToString();
        Assert.Contains("'lanes'", all);
        Assert.Contains("'traffic'", all);
    }

    [Theory]
    [InlineData(SourceMode.Reference, true)]
    [InlineData(SourceMode.Reference, false)]
    [InlineData(SourceMode.CachedReference, true)]
    [InlineData(SourceMode.CachedReference, false)]
    public void A_Lossy_Type_Difference_Is_Refused_Clearly_When_Recovering(SourceMode mode, bool columnar)
    {
        var fs = new InMemoryFileSystem();
        OddSnapshot(fs, "shipped/t.parquet", numericRoad: true);                 // snapshot: road int64; live: "r1" …
        var api = new TrafficApi { Down = true };
        using var ctx = Context(fs, api);
        ctx.Sources.Register("traffic", Http(), Remote(mode, "shipped/t.parquet"));
        Assert.Equal(5, Run(ctx, columnar).Count);
        api.Down = false;
        var all = Assert.ThrowsAny<Exception>(() => Run(ctx, columnar)).ToString();
        Assert.Contains("'road'", all);
        // The next query plans against the live schema and works.
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, Run(ctx, columnar).Column("road"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cached_Reference_Restarted_Offline_Maps_The_Persistent_Cache_By_Name(bool columnar)
    {
        var fs = new InMemoryFileSystem();
        OddSnapshot(fs, "cache/t.parquet");                                       // a cache written by an older app version
        var api = new TrafficApi { Version = 8 };
        using var ctx = Context(fs, api);
        var src = ctx.Sources.Register("traffic", Http(), Remote(SourceMode.CachedReference, cache: "cache/t.parquet"));
        api.Down = true;
        var off = Run(ctx, columnar);
        Assert.Equal(ConnectionState.ServingFallback, src.Status.State);
        Assert.Equal(new object[] { "r1", "r2", "r3", "r4", "r5" }, off.Column("road"));
        Assert.Equal(new object[] { 1, 2, 3, 4, 5 }, off.Column("lanes"));
    }

    [Fact]
    public async Task Cached_Reference_Does_Not_Serve_Its_Cache_After_A_Server_Refusal()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi();
        using var ctx = Context(fs, api);
        ctx.Sources.Register("seed", Http(), Remote(SourceMode.Reference));
        await SourceSnapshot.CaptureAsync(ctx, "seed", fs, "shipped/traffic.parquet");
        api.Down = true;
        ctx.Sources.Register("traffic", Http(), Remote(SourceMode.CachedReference, "shipped/traffic.parquet"));
        Assert.Equal(5, ctx.Queries.Execute(Query.From("traffic").Plan).Count);                       // outage: fallback (now in memory)
        api.Net.Handler = _ => FakeNetwork.Json("{}", 403);
        Assert.Throws<AroAro.DataCore.Security.AccessDeniedException>(() => ctx.Queries.Execute(Query.From("traffic").Plan));
    }

    [Fact]
    public async Task Snapshot_Of_Fallback_Filled_Data_Keeps_The_Fallback_Time()
    {
        var fs = new InMemoryFileSystem();
        var api = new TrafficApi();
        using var ctx = Context(fs, api);
        ctx.Sources.Register("seed", Http(), Remote(SourceMode.Reference));
        var orig = await SourceSnapshot.CaptureAsync(ctx, "seed", fs, "shipped/t.parquet");
        await Task.Delay(30);
        api.Down = true;
        var o = Remote(SourceMode.Import, "shipped/t.parquet");
        o.Target = "traffic";
        var src = ctx.Sources.Register("traffic", Http(), o);
        Assert.Equal(orig.CapturedAt, src.DataTime);
        var again = await SourceSnapshot.CaptureAsync(ctx, "traffic", fs, "snap/again.parquet");
        Assert.Equal(orig.CapturedAt, again.CapturedAt);
    }
}
