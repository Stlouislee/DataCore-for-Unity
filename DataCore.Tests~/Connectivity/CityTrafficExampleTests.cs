using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Streaming;
using Microsoft.Data.Analysis;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>CHECKLIST 22-01 (the §22 example runs as written, with simulated connectors), 6-07, 6-08, 6-11, 6-17.</summary>
public class CityTrafficExampleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-city-" + Guid.NewGuid().ToString("N"));
    public CityTrafficExampleTests() { Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    /// <summary>Congestion per road: 1 - average speed / speed limit.</summary>
    private sealed class CongestionIndex : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "CongestionIndex", Domain = "traffic",
            Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
        };
        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
            => Schema.Builder().Key("road_id", DataType.String).Add("congestion", DataType.Float64).Build();
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var t = c.Table("input");
            int r = t.Index("road_id"), s = t.Index("speed"), l = t.Index("limit");
            var rows = t.Rows.GroupBy(x => (string)x[r]).OrderBy(g => g.Key)
                .Select(g => new object[] { g.Key, 1 - g.Average(x => (double)x[s]) / (double)g.First()[l] });
            return OperatorResult.Single("output", RowSet.Build(OutputSchema("output", null, null), rows));
        }
    }

    /// <summary>A toy what-if: closing a road shifts its traffic to the others.</summary>
    private sealed class TrafficSimulation : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "TrafficSimulation", Domain = "simulation", Outputs = new[] { new PortDescriptor("load", PortKind.Table) },
            Parameters = new[] { new OperatorParameter("closed_road", DataType.String, required: true) }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var roads = c.Context.Queries.Execute(Query.From("roads").Plan);
            var open = roads.Rows.Select(r => (string)r[0]).Where(id => id != c.Param<string>("closed_road")).ToList();
            var schema = Schema.Builder().Add("road_id", DataType.String).Add("load", DataType.Float64).Build();
            return OperatorResult.Single("load", RowSet.Build(schema, open.Select(id => new object[] { id, 1.0 / open.Count + 0.5 })));
        }
    }

    [Fact]
    public async Task Spec_22_Example_Runs_With_Simulated_Connectors()
    {
        var roadConnector = new ArrayConnector().Add("roads", Schema.Builder().Key("road_id", DataType.String).Add("limit", DataType.Float64).Build(),
            new[] { new object[] { "road-001", 50.0 }, new object[] { "road-002", 80.0 }, new object[] { "road-008", 60.0 } });
        var trafficConnector = new ArrayConnector().Add("traffic", Schema.Builder().Add("road_id", DataType.String).Add("speed", DataType.Float64)
                .Add(new Field("time", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Build(),
            () => new[]
            {
                new object[] { "road-001", 20.0, Now.AddMinutes(-10) }, new object[] { "road-001", 30.0, Now.AddMinutes(-5) },
                new object[] { "road-002", 80.0, Now.AddMinutes(-3) }, new object[] { "road-008", 45.0, Now.AddHours(-3) }
            });
        var incidentConnector = new ArrayConnector().Add("incidents", Schema.Builder().Add("id", DataType.Int32).Add("road_id", DataType.String).Add("kind", DataType.String).Build(),
            new[] { new object[] { 1, "road-001", "crash" }, new object[] { 2, "road-002", "works" }, new object[] { 3, "road-008", "flood" } });

        // ── As in SPEC §22 ──
        var dc = DataCoreContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(_dir)) });
        dc.Operators.Register(new CongestionIndex());
        dc.Operators.Register(new TrafficSimulation());

        // Register external sources
        dc.Sources.Register("roads", roadConnector);
        dc.Sources.Register("traffic", trafficConnector);
        dc.Sources.Register("incidents", incidentConnector);

        // Create reactive parameters
        var timeRange = dc.Parameters.Create("time-range", TimeRange.LastHour);
        var selectedRoads = dc.Selections.Create("selected-roads");

        // Define reusable views
        var trafficView = dc.Views.Define(
            "current-traffic",
            Query.From("traffic")
                .WithinTimeRange(timeRange)
                .Join("roads", "road_id")
        );

        // Define computational results
        var congestion = dc.Views.Define("congestion", trafficView.Compute("CongestionIndex"));

        // Define linked view
        var incidentView = dc.Views.Define(
            "selected-incidents",
            Query.From("incidents").WhereIn("road_id", selectedRoads)
        );

        // Consume results
        var roadVisuals = new ConcurrentQueue<QueryResult>();
        var chart = new ConcurrentQueue<QueryResult>();
        var panel = new ConcurrentQueue<QueryResult>();
        trafficView.Subscribe(roadVisuals.Enqueue);
        congestion.Subscribe(chart.Enqueue);
        incidentView.Subscribe(panel.Enqueue);

        // Modify application data state
        selectedRoads.SetIds("road-001", "road-008");

        // Open independent simulation workspace
        var scenario = dc.Workspaces.Fork("current-city");

        // Run what-if computation
        var result = await scenario.ComputeAsync("TrafficSimulation", new { ClosedRoad = "road-001" });

        // Persist analysis results
        await scenario.SaveAsync();

        // ── What happened ──
        Assert.True(SpinWait.SpinUntil(() => roadVisuals.Count > 0 && chart.Count > 0 && panel.Any(p => p.Count == 2), 5000));
        Assert.Equal(3, trafficView.Result.Count);                                     // road-008's reading is 3 h old
        var c = congestion.Result;
        Assert.Equal(0.5, (double)c.Rows.Single(r => (string)r[0] == "road-001")[1], 9);  // avg 25 of 50
        Assert.Equal(new object[] { 1, 3 }, incidentView.Result.Rows.Select(r => r[0]).OrderBy(x => x));
        Assert.Equal(2, result.Table("load").Count);
        Assert.True(File.Exists(Path.Combine(_dir, "default.dcproject", "manifest.json")) || Directory.GetFiles(_dir, "manifest.json", SearchOption.AllDirectories).Length == 1);
        dc.Dispose();
    }

    private sealed class Car { public string Id { get; set; } public double Speed { get; set; } public DateTime Seen { get; set; } public int Lane; }

    [Fact]
    public void Collections_DataFrames_Arrow_And_Graph_Files_Are_Sources()
    {
        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(_dir)) }).UseRuntimeConnectivity();
        var cars = new List<Car> { new() { Id = "c1", Speed = 50, Seen = new DateTime(2024, 1, 1), Lane = 2 } };
        ctx.Sources.Register("cars", new CollectionConnector().Add("cars", () => cars));
        cars.Add(new Car { Id = "c2", Speed = 70, Lane = 1 });                          // live collection: next read sees it
        var r = ctx.Queries.Execute(Query.From("cars").OrderBy("Id").Plan);
        Assert.Equal(2, r.Count);
        Assert.Equal(DataType.Timestamp, r.Schema["Seen"].Type);
        Assert.Equal(1, r[1, "Lane"]);

        var df = new DataFrame(new StringDataFrameColumn("city", new[] { "Oslo", "Bergen" }), new DoubleDataFrameColumn("pop", new[] { 709.0, 286.0 }));
        ctx.Sources.Register("cities", new DataFrameConnector().Add("cities", df), SourceOptions.Import());
        Assert.Equal(709.0, ctx.Datasets.GetTable("cities").Records.First()["pop"]);

        // Arrow IPC export and re-import.
        using (var s = File.Create(Path.Combine(_dir, "cars.arrow"))) ctx.Formats["arrow"].Write(s, r.Schema, r.Rows, new FormatOptions());
        ctx.Sources.Register("cars_arrow", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "cars.arrow" });
        Assert.Equal(2, ctx.Datasets.GetTable("cars_arrow").Count);

        // GraphML becomes a graph.
        File.WriteAllText(Path.Combine(_dir, "net.graphml"), "<graphml xmlns=\"http://graphml.graphdrawing.org/xmlns\"><key id=\"w\" for=\"edge\" attr.name=\"weight\" attr.type=\"double\"/><graph><node id=\"a\"/><node id=\"b\"/><node id=\"c\"/><edge source=\"a\" target=\"b\"><data key=\"w\">2</data></edge><edge source=\"b\" target=\"c\"/></graph></graphml>");
        ctx.Sources.Register("net", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "net.graphml" });
        var g = ctx.Datasets.GetGraph("net");
        Assert.Equal(3, g.NodeCount);
        Assert.Equal(2, g.EdgeCount);
        Assert.Equal(2.0, g.Edges.Single(e => (string)e["from"] == "a")["weight"]);
    }

    [Fact]
    public void Sse_Streams_Are_Parsed_Into_Events()
    {
        var text = ": comment\nevent: reading\ndata: {\"v\":1}\n\ndata: {\"v\":2}\ndata: {\"w\":3}\n\n";
        var events = typeof(SseTransport).Assembly.GetType("AroAro.DataCore.SseTransport")!
            .GetMethod("Parse", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, new object[] { new StringReader(text) }) as IEnumerable<(string, string)>;
        var list = events!.ToList();
        Assert.Equal(("reading", "{\"v\":1}"), list[0]);
        Assert.Equal(("message", "{\"v\":2}\n{\"w\":3}"), list[1]);
    }
}
