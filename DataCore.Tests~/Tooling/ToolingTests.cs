using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Tooling;

/// <summary>CHECKLIST P8 (tooling APIs behind the editor): 3-03, 16-08, 16-14, 16-15, 16-18, 24-13.</summary>
public class ToolingTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create(new DataContextOptions { Name = "tooling" });
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    public void Dispose() => _ctx.Dispose();

    private DataTable Sales()
    {
        var t = _ctx.Datasets.CreateTable("sales", Schema.Builder().Key("id", DataType.Int32).Add("region", DataType.String).Add("amount", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(1, 2000).Select(i => (IDictionary<string, object>)R(("id", i), ("region", "r" + i % 7), ("amount", (double)i))));
        return t;
    }

    [Fact]
    public void Query_Debugger_Shows_Plan_Operator_Timings_And_Errors()
    {
        Sales();
        var d = _ctx.Queries.Diagnose(Query.From("sales").Where("amount", Greater, 100.0).GroupBy("region").Aggregate(Agg.Sum("amount", "total")).OrderBy("region").Plan);
        Assert.True(d.Succeeded);
        Assert.Contains("aggregate", d.Plan);
        var ops = d.Profile.All().ToList();
        Assert.Contains(ops, p => p.Operator.Contains("scan") && p.Rows > 0);
        Assert.All(ops, p => Assert.True(p.Elapsed >= p.SelfTime));
        Assert.Equal(7, d.Profile.Rows);
        Assert.NotEmpty(d.Hotspots());
        Assert.Contains("time=", d.Result.Explain());
        Assert.Contains("\"self_ms\"", d.Profile.ToJson().ToJson());

        var bad = _ctx.Queries.Diagnose(Query.From("sales").Where("nope", Equal, 1).Plan);
        Assert.False(bad.Succeeded);
        Assert.Equal("validation_error", bad.ErrorCode);
        Assert.Contains("nope", bad.Error.Message);
        Assert.NotNull(bad.ErrorPath);
        Assert.False(_ctx.Queries.Diagnose(Query.From("missing").Plan).Succeeded);
    }

    [Fact]
    public void Runtime_Monitor_Snapshot_Covers_Subscriptions_Jobs_Updates_Memory_And_Queries()
    {
        var t = Sales();
        Assert.Contains(_ctx, DataContext.Live);
        var view = _ctx.Views.Define("by_region", Query.From("sales").GroupBy("region").Aggregate(Agg.Count("n")).Plan);
        using var sub = view.Subscribe(_ => { });
        using var feed = _ctx.Changes.Subscribe(_ => { });
        for (int i = 0; i < 5; i++) t.Patch(1, R(("amount", (double)i)));
        _ctx.Jobs.RunAndWait("describe", new Dictionary<string, AroAro.DataCore.Compute.OperatorInput> { ["input"] = "sales" });
        for (int i = 0; i < 20; i++) _ctx.Queries.Execute(Query.From("sales").Where("id", Equal, i).Plan);

        _ = view.Result;                                                                  // computed (and cached) on read
        var s = _ctx.Diagnostics.Snapshot();
        Assert.Equal("tooling", s.Context);
        Assert.True(s.ChangeSubscribers >= 1);
        var v = Assert.Single(s.Views, x => x.Name == "by_region");
        Assert.Equal(1, v.Subscribers);
        Assert.Contains(s.Jobs, j => j.Contains("describe"));
        Assert.True(s.UpdatesPerMinute["sales"] >= 6);                                    // insert + 5 patches
        Assert.True(s.EstimatedDataBytes > 0 && s.CachedResultBytes > 0);
        Assert.True(s.Timings.Count >= 20 && s.Timings.P95Ms >= s.Timings.P50Ms && s.Timings.MaxMs >= s.Timings.P95Ms);
        Assert.NotEmpty(s.Timings.Slowest);
        Assert.Contains(s.RecentEvents, e => e.Category == "query");
        var json = s.ToJson().ToJson();
        Assert.Contains("\"updates_per_minute\"", json);
        Assert.Contains("\"p95_ms\"", json);

        _ctx.Dispose();
        Assert.DoesNotContain(_ctx, DataContext.Live);
    }

    private sealed class Gpu : IComputeProvider, IPlatformRequirements
    {
        public string Name => "gpu";
        public bool IsRemote => false;
        public IReadOnlyList<string> Requires { get; } = new[] { PlatformRequirement.Gpu };
    }

    [Fact]
    public void Platform_Validator_Explains_What_Will_Not_Work_Where()
    {
        var fs = new ManagedFileSystem(System.IO.Path.GetTempPath());
        using var ctx = DataContext.Create(new DataContextOptions
        {
            Storage = new FileStorageProvider(fs, "dc-validator-" + Guid.NewGuid().ToString("N")),
            Platform = new DataPlatform(fileSystem: fs, compute: new IComputeProvider[] { new Gpu() })
        });
        ctx.UseRuntimeConnectivity();
        var conn = new SqlConnector(() => new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"), SqlDialect.Sqlite);
        ctx.Sources.Register("orders_db", conn, new SourceOptions { Mode = SourceMode.Reference, Dataset = "sqlite_master" });

        var web = PlatformValidator.Validate(ctx, PlatformValidator.WebGL);
        Assert.Contains(web, i => i.Kind == "storage" && i.Severity == PlatformIssueSeverity.Error);          // files: not in a browser
        Assert.Contains(web, i => i.Kind == "source" && i.Name == "orders_db" && i.Message.Contains("raw-sockets") && i.Remedy.Contains("gateway"));
        Assert.Contains(web, i => i.Kind == "transport" && i.Name.Contains("ws"));
        Assert.Contains(web, i => i.Kind == "compute" && i.Name == "gpu");
        Assert.Contains(web, i => i.Kind == "scheduler");
        Assert.Contains(web, i => i.Kind == "operator" && i.Severity == PlatformIssueSeverity.Warning);      // quadratic operators on the main thread

        var desktop = PlatformValidator.Validate(ctx, PlatformValidator.Desktop);
        Assert.DoesNotContain(desktop, i => i.Severity == PlatformIssueSeverity.Error);
    }
}
