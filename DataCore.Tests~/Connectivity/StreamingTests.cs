using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Streaming;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Connectivity;

/// <summary>CHECKLIST P6 (live data): 6-11, 6-13, 6-15…17, 6-23, 7.1-24, 10-01, 10-04…15, 20-14, 24-07, 3-02.</summary>
public class StreamingTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static readonly DateTimeOffset T0 = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static Schema Readings => Schema.Builder().Add("sensor", DataType.String).Add("value", DataType.Float64).Add("time", DataType.Timestamp).Add("event_id", DataType.String).Build();
    public void Dispose() => _ctx.Dispose();

    private static bool Wait(Func<bool> c, int ms = 5000) => SpinWait.SpinUntil(c, ms);

    [Fact]
    public void Stream_Dedups_Drops_Late_Events_Expires_And_Keeps_Three_Times()
    {
        var s = _ctx.Streams.Create("readings", Readings, new StreamOptions
        {
            EventTimeField = "time", EventIdField = "event_id", AllowedLateness = TimeSpan.FromMinutes(1), Retention = TimeSpan.FromMinutes(10),
            ComputeInterval = TimeSpan.FromMilliseconds(20)
        });
        s.TryAppend(R(("sensor", "a"), ("value", 1.0), ("time", T0), ("event_id", "e1")));
        s.TryAppend(R(("sensor", "a"), ("value", 1.0), ("time", T0), ("event_id", "e1")));                   // duplicate
        s.TryAppend(R(("sensor", "a"), ("value", 2.0), ("time", T0.AddMinutes(5)), ("event_id", "e2")));
        s.TryAppend(R(("sensor", "a"), ("value", 3.0), ("time", T0.AddMinutes(4.5)), ("event_id", "e3")));    // out of order but within lateness
        s.TryAppend(R(("sensor", "a"), ("value", 4.0), ("time", T0.AddMinutes(2)), ("event_id", "e4")));      // late (watermark 12:04)
        s.Process();
        var st = s.Stats;
        Assert.Equal(1, st.Duplicates);
        Assert.Equal(1, st.Late);
        Assert.Equal(3, s.Table.Count);
        Assert.Equal(T0.AddMinutes(4), st.Watermark);
        Assert.True(s.Table.Schema["time"].HasRole(FieldRoles.EventTime));
        Assert.True(s.Table.Records.All(r => r[DataStream.ReceivedAtField] is DateTimeOffset));               // processing time kept apart
        s.TryAppend(R(("sensor", "a"), ("value", 5.0), ("time", T0.AddMinutes(14)), ("event_id", "e5")));
        s.Process();
        Assert.Equal(3, s.Table.Count);                                                                       // e1 (older than 10 min before 12:14) expired
        Assert.Equal(1, s.Stats.Expired);
    }

    [Fact]
    public async Task Overflow_Policies_Never_Drop_Business_Events_Unless_Declared()
    {
        var keep = _ctx.Streams.Create("keep", Readings, new StreamOptions { EventTimeField = "time", Capacity = 2, ComputeInterval = TimeSpan.FromHours(1) });
        for (int i = 0; i < 10; i++) Assert.True(keep.TryAppend(R(("sensor", "a"), ("value", (double)i), ("time", T0.AddSeconds(i)))));
        keep.Process();
        Assert.Equal(10, keep.Table.Count);                                                                   // KeepAll: everything

        var state = _ctx.Streams.Create("positions", Schema.Builder().Add("id", DataType.String).Add("x", DataType.Float64).Build(),
            new StreamOptions { KeyField = "id", Overflow = OverflowPolicy.CoalesceByKey, ComputeInterval = TimeSpan.FromHours(1) });
        for (int i = 0; i < 1000; i++) state.TryAppend(R(("id", "car" + (i % 3)), ("x", (double)i)));
        Assert.Equal(3, state.Stats.Pending);                                                                 // merged state per key
        state.Process();
        Assert.Equal(999.0, state.Table.Find("car0")["x"]);
        Assert.Equal(997, state.Stats.Coalesced);

        var display = _ctx.Streams.Create("display", Readings, new StreamOptions { EventTimeField = "time", Capacity = 5, Overflow = OverflowPolicy.DropOldest, ComputeInterval = TimeSpan.FromHours(1) });
        for (int i = 0; i < 20; i++) display.TryAppend(R(("sensor", "a"), ("value", (double)i), ("time", T0.AddSeconds(i))));
        Assert.Equal(15, display.Stats.Dropped);                                                              // declared, and counted
        display.Process();
        Assert.Equal(19.0, display.Table.Records.Max(r => (double)r["value"]));

        var bp = _ctx.Streams.Create("bp", Readings, new StreamOptions { EventTimeField = "time", Capacity = 3, Overflow = OverflowPolicy.Backpressure, ComputeInterval = TimeSpan.FromHours(1) });
        for (int i = 0; i < 3; i++) Assert.True(bp.TryAppend(R(("sensor", "a"), ("value", 1.0), ("time", T0))));
        Assert.False(bp.TryAppend(R(("sensor", "a"), ("value", 1.0), ("time", T0))));                       // pushes back on the producer
        var waiting = bp.AppendAsync(R(("sensor", "a"), ("value", 9.0), ("time", T0)));
        Assert.False(waiting.IsCompleted);
        bp.Process();                                                                                         // room again
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        bp.Process();
        Assert.Equal(4, bp.Table.Count);
        Assert.Equal(2, bp.Stats.Rejected);                                                                   // the refused TryAppend and the first, waiting attempt
    }

    [Fact]
    public void Ingest_Compute_And_Presentation_Run_At_Their_Own_Pace()
    {
        var s = _ctx.Streams.Create("fast", Readings, new StreamOptions { EventTimeField = "time", ComputeInterval = TimeSpan.FromMilliseconds(10), PublishInterval = TimeSpan.FromMilliseconds(200) });
        var published = new ConcurrentQueue<StreamSnapshot>();
        s.Published += published.Enqueue;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int n = 0;
        while (sw.ElapsedMilliseconds < 1000) { for (int i = 0; i < 100; i++) s.TryAppend(R(("sensor", "a"), ("value", (double)n), ("time", T0.AddMilliseconds(n++)))); Thread.Sleep(5); }
        Assert.True(Wait(() => s.Stats.Pending == 0 && s.Table.Count == n));
        Thread.Sleep(300);
        Assert.InRange(published.Count, 3, 8);                     // ~5 presentations for ~20,000 events
        Assert.True(published.Last().Version == s.Table.Version);  // the last one shows the final state
        Assert.True(published.Zip(published.Skip(1)).All(p => p.Second.Version > p.First.Version));
    }

    [Fact]
    public void Windows_Joins_Time_Ranges_Resampling_And_Views_Over_Live_Data()
    {
        var s = _ctx.Streams.Create("traffic", Schema.Builder().Add("road_id", DataType.String).Add("speed", DataType.Float64).Add("time", DataType.Timestamp).Build(),
            new StreamOptions { EventTimeField = "time" });
        var roads = _ctx.Datasets.CreateTable("roads", Schema.Builder().Key("road_id", DataType.String).Add("limit", DataType.Float64).Build());
        roads.Insert(R(("road_id", "r1"), ("limit", 50.0))); roads.Insert(R(("road_id", "r2"), ("limit", 80.0)));
        // A tumbling 1-minute window per road, joined with the static table: the same view code as for static data.
        var windowed = _ctx.Views.Define("speeding", Query.From("traffic")
            .Extend(new NamedExpr("minute", new CallExpr("time_bucket", new ScalarExpr[] { new ColumnExpr("time"), new LiteralExpr(60L) })))
            .GroupBy("road_id", "minute").Aggregate(Agg.Mean("speed", "avg_speed"))
            .Join(Query.From("roads"), "road_id").Where(Query.Col("avg_speed") > Query.Col("limit")).Plan);
        for (int i = 0; i < 6; i++) s.TryAppend(R(("road_id", "r1"), ("speed", 40.0 + i * 10), ("time", T0.AddSeconds(i * 20))));
        s.TryAppend(R(("road_id", "r2"), ("speed", 60.0), ("time", T0.AddSeconds(10))));
        s.Process();
        var w = windowed.Result;
        Assert.Equal(1, w.Count);                                   // r1's second minute (avg 85 > 50)… and first (50 = 50, not >)
        Assert.Equal(T0.AddMinutes(1), w[0, "minute"]);

        // Stream–stream join within a time window.
        var alerts = _ctx.Streams.Create("alerts", Schema.Builder().Add("road_id", DataType.String).Add("time", DataType.Timestamp).Build(), new StreamOptions { EventTimeField = "time" });
        alerts.TryAppend(R(("road_id", "r1"), ("time", T0.AddSeconds(95))));
        alerts.Process();
        var near = _ctx.Queries.Execute(Query.From("alerts", "a").Join(Query.From("traffic", "t"), "road_id")
            .Where(new CallExpr("abs", new ScalarExpr[] { new CallExpr("date_diff", new ScalarExpr[] { new LiteralExpr("second"), Query.Col("a.time"), Query.Col("t.time") }) }) <= new LiteralExpr(10L)).Plan);
        Assert.Equal(1, near.Count);                                // the reading at 100 s

        // Time ranges: absolute, relative, and through a reactive parameter (the event_time field is found by role).
        var range = _ctx.Parameters.Create("time-range", TimeRange.Between(T0, T0.AddSeconds(30)));
        var inRange = _ctx.Views.Define("recent", Query.From("traffic").WithinTimeRange(range).Plan);
        Assert.Equal(3, inRange.Result.Count);
        range.Set(TimeRange.Between(T0.AddSeconds(30), T0.AddMinutes(10)));
        Assert.Equal(4, inRange.Result.Count);
        Assert.Equal(0, _ctx.Queries.Execute(Query.From("traffic").WithinTimeRange(TimeRange.LastHour).Plan).Count);   // 2024 is not the last hour
        Assert.Equal(TimeRange.LastHour.ToString(), TimeRange.Parse("last PT1H").ToString());

        // Resampling to 30 s with linear fill.
        var res = _ctx.Jobs.RunAndWait("resample", new Dictionary<string, OperatorInput> { ["input"] = Query.From("traffic").Where("road_id", Equal, "r1") },
            new Dictionary<string, object> { ["time"] = "time", ["interval_seconds"] = 30.0, ["fields"] = new[] { "speed" }, ["fill"] = "linear" }).Table("output");
        Assert.Equal(4, res.Count);                                 // 0, 30, 60, 90 s
        Assert.Equal(45.0, (double)res[0, "speed"], 9);             // mean of 40 and 50
    }

    [Fact]
    public async Task Replay_Keeps_Event_Spacing_At_A_Chosen_Speed()
    {
        var log = _ctx.Datasets.CreateTable("log", Schema.Builder().Key("n", DataType.Int32).Add("time", DataType.Timestamp).Build());
        for (int i = 0; i < 5; i++) log.Insert(R(("n", i), ("time", T0.AddSeconds(i))));
        var target = _ctx.Streams.Create("replayed", Schema.Builder().Add("n", DataType.Int32).Add("time", DataType.Timestamp).Build(), new StreamOptions { EventTimeField = "time" });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(5, await StreamReplay.ReplayAsync(_ctx, "log", "time", target, speed: 20));       // 4 s of events in ~0.2 s
        Assert.InRange(sw.ElapsedMilliseconds, 150, 3000);
        Assert.Equal(5, target.Table.Count);
        Assert.Equal(T0.AddSeconds(4), target.Stats.LatestEventTime);
    }

    [Fact]
    public void Live_Subscription_Over_A_Message_Transport_Reconnects_And_Resumes()
    {
        var broker = new InMemoryBroker();
        _ctx.Transports.Register(broker);
        var conn = new ConnectionOptions { Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(5) } };
        conn["endpoint"] = "memory://plant";
        // A declared schema lets views be defined before the first message arrives.
        conn["schema"] = Schema.Builder().Add("machine", DataType.String).Add("temp", DataType.Float64).Build().ToJson().ToJson();
        broker.FailNextConnects = 2;                                                                // the first attempts fail
        var src = _ctx.Sources.Register("telemetry", new MessageConnector(_ctx.Transports),
            new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "plant/+/temp", Key = new[] { "machine" }, Connection = conn });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Connected));
        var view = _ctx.Views.Define("hot", Query.From("telemetry").Where("temp", Greater, 80.0).Plan);
        broker.Publish("plant/m1/temp", "{\"machine\":\"m1\",\"temp\":75}");
        broker.Publish("plant/m2/temp", "[{\"machine\":\"m2\",\"temp\":85},{\"machine\":\"m3\",\"temp\":90}]");
        broker.Publish("plant/m1/pressure", "{\"machine\":\"m1\",\"temp\":999}");                    // other topic
        Assert.True(Wait(() => _ctx.Datasets.TryGet("telemetry", out var t) && ((DataTable)t).Count == 3));
        Assert.Equal(2, view.Result.Count);

        broker.DisconnectAll();                                                                     // connection lost
        Assert.True(Wait(() => src.Status.State == ConnectionState.Connected));
        broker.Publish("plant/m1/temp", "{\"machine\":\"m1\",\"temp\":95}");
        Assert.True(Wait(() => view.Result.Count == 3));                                            // resumed, upserted by key
    }

    private sealed class FlakyIncremental : DataConnectorBase
    {
        public volatile bool Down;
        public long Next = 1;
        private static readonly Schema S = Schema.Builder().Add("seq", DataType.Int64).Build();
        public override ConnectorDescriptor Describe() => new() { Name = "flaky", Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Incremental | ConnectorCapabilities.Subscribe };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)Array.Empty<DatasetDescriptor>());
        public override Task<Schema> GetSchemaAsync(DatasetRef d, CancellationToken ct) => Task.FromResult(S);
        public override Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
        {
            if (Down) throw new System.IO.IOException("network down");
            long since = r.Since == null ? 0 : long.Parse(r.Since);
            long upto = Interlocked.Read(ref Next) - 1;
            var rows = Enumerable.Range((int)since + 1, (int)Math.Max(0, upto - since)).Select(i => new object[] { (long)i }).ToList();
            return Task.FromResult(new DataResult(S, rows, cursor: upto.ToString()));
        }
        public override IDataSubscription Subscribe(SubscriptionRequest r) => new PollingSubscription(this, Platform, r, TimeSpan.FromMilliseconds(10), new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(20) });
    }

    [Fact]
    public void Polling_Subscriptions_Survive_Outages_Without_Losing_Or_Repeating_Data()
    {
        var c = new FlakyIncremental();
        Interlocked.Exchange(ref c.Next, 4);                                                        // 1..3 exist
        var src = _ctx.Sources.Register("seq", c, new SourceOptions { Mode = SourceMode.LiveSubscription, IfExists = ImportConflict.Replace });
        var t = _ctx.Datasets.GetTable("seq");
        Assert.Equal(3, t.Count);
        c.Down = true;
        Interlocked.Exchange(ref c.Next, 8);                                                        // 4..7 arrive while down
        Assert.True(Wait(() => src.Status.State == ConnectionState.Reconnecting));
        c.Down = false;
        Assert.True(Wait(() => t.Count == 7));
        Assert.Equal(Enumerable.Range(1, 7).Select(i => (object)(long)i), t.Records.Select(r => r["seq"]).OrderBy(x => x));
    }

    [Fact]
    public void One_View_Over_A_Table_A_Remote_Source_Or_A_Stream_Behaves_The_Same()
    {
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("v", DataType.Float64).Build();
        var rows = Enumerable.Range(1, 5).Select(i => new object[] { (long)i, i * 1.5 }).ToList();
        var table = _ctx.Datasets.CreateTable("as_table", schema);
        table.InsertMany(rows.Select(r => (IDictionary<string, object>)R(("id", r[0]), ("v", r[1]))));
        _ctx.Sources.Register("as_source", new ArrayConnector().Add("as_source", schema, rows));
        var stream = _ctx.Streams.Create("as_stream", schema);
        foreach (var r in rows) stream.TryAppend(R(("id", r[0]), ("v", r[1])));
        stream.Process();
        string Run(string name) => _ctx.Views.Define("total_" + name, Query.From(name).Aggregate(Agg.Sum("v", "total"), Agg.Count("n")).Plan).Result.ToJson()["rows"].ToJson();
        var expected = Run("as_table");
        Assert.Equal(expected, Run("as_source"));
        Assert.Equal(expected, Run("as_stream"));
    }

    [Fact]
    public async Task Compute_Results_And_App_Events_Are_Sources()
    {
        var input = _ctx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Build());
        input.Insert(R(("id", 1), ("x", 2.0))); input.Insert(R(("id", 2), ("x", 4.0)));
        var job = _ctx.Jobs.Run("normalize", new Dictionary<string, OperatorInput> { ["input"] = "m" }, new Dictionary<string, object> { ["fields"] = new[] { "x" } });
        _ctx.Sources.Register("normalized", new ComputeResultConnector(job), new SourceOptions { Mode = SourceMode.Import, Dataset = "output" });
        Assert.Equal(new object[] { 0.0, 1.0 }, _ctx.Datasets.GetTable("normalized").Records.Select(r => r["x"]).OrderBy(x => x));

        // Game/simulation events published in-process become a live source too.
        var conn = new ConnectionOptions(); conn["endpoint"] = "memory://game";
        var src = _ctx.Sources.Register("kills", "messages", new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "game/kills", Connection = conn });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Connected));
        InMemoryBroker.Shared.Publish("game/kills", "{\"player\":\"p1\",\"weapon\":\"bow\"}");
        Assert.True(Wait(() => _ctx.Datasets.TryGet("kills", out var k) && ((DataTable)k).Count == 1));
        await Task.CompletedTask;
    }
}
