using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Provenance;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Workspaces;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST P5 (project): 11.2-05, 11.3-01…04, 11-05 (persisting through workspaces), P5 exit: fork, compare, merge, save and reopen.</summary>
public class DataProjectTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-proj-" + Guid.NewGuid().ToString("N"));
    private readonly ManagedFileSystem _fs;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public DataProjectTests() { _fs = new ManagedFileSystem(_dir); }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static DataContext Build()
    {
        var ctx = DataContext.Create(new DataContextOptions { Name = "SupplyChain" });
        var parts = ctx.Datasets.CreateTable("parts", Schema.Builder()
            .Add(new Field("part_id", DataType.String, false).WithRole(FieldRoles.EntityId).WithSemanticType("part"))
            .Add(new Field("cost", DataType.Decimal).WithUnit("EUR")).Add("supplier", DataType.String).PrimaryKey("part_id").Build(), "Parts");
        parts.InsertMany(new[] { ("P1", 10m, "acme"), ("P2", 20m, "acme"), ("P3", 5m, "globex") }
            .Select(p => (IDictionary<string, object>)R(("part_id", p.Item1), ("cost", p.Item2), ("supplier", p.Item3))));
        var g = ctx.Datasets.CreateGraph("bom");
        g.AddNode("P1"); g.AddNode("P2"); g.AddEdge("P1", "P2", "contains");
        ctx.Parameters.Create("max_cost", 15m).Constrain(minimum: 0m);
        ctx.Selections.Create("picked", entityType: "part").SetIds("P2");
        ctx.Queries.SaveNamed("cheap", Query.From("parts").Where("cost", LessOrEqual, Query.Param("max_cost")).Plan);
        ctx.Views.Define("cheap_count", Query.From("cheap").Aggregate(Agg.Count("n")).Plan, new RefreshPolicy { Debounce = TimeSpan.FromMilliseconds(5) });
        ctx.Identity.Map("part", "bom", "id");
        return ctx;
    }

    [Fact]
    public void Save_And_Reopen_Restores_The_Whole_Analysis_Environment()
    {
        using (var ctx = Build())
        {
            ctx.Queries.Materialize(Query.From("parts").Where("supplier", Equal, "acme").Plan, "acme_parts");
            ctx.Versions.Pin("parts", "audit");
            ctx.Artifacts.SaveText("notes.md", "# Findings", "text/markdown", ArtifactKind.Report);
            ctx.Datasets.GetTable("parts").Patch("P1", R(("cost", 11m)));
            DataProject.Save(ctx, "SupplyChain.dcproject", fileSystem: _fs);
        }
        var root = Path.Combine(_dir, "SupplyChain.dcproject");
        foreach (var d in new[] { "schemas", "datasets", "queries", "dataflows", "parameters", "selections", "artifacts", "lineage", "versions", "sources" })
            Assert.True(Directory.Exists(Path.Combine(root, d)), d);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "manifest.json")));
        Assert.Equal(DataProject.FormatVersion, (int)manifest.GetInt64("format_version"));
        Assert.DoesNotContain(Directory.GetFiles(root, "*", SearchOption.AllDirectories), f => f.EndsWith(".unity") || f.EndsWith(".prefab"));

        using var back = DataProject.Open("SupplyChain.dcproject", _fs);
        var parts = back.Datasets.GetTable("parts");
        Assert.Equal(11m, parts.Find("P1")["cost"]);
        Assert.Equal("EUR", parts.Schema["cost"].Unit);
        Assert.True(parts.Schema["part_id"].HasRole(FieldRoles.EntityId));
        Assert.Equal(1, back.Datasets.GetGraph("bom").EdgeCount);
        Assert.Equal(15m, back.Parameters["max_cost"].Value);
        Assert.Equal(0m, back.Parameters["max_cost"].Minimum);
        Assert.Equal(new object[] { "P2" }, back.Selections["picked"].Ids.ToArray());
        Assert.True(back.Queries.TryGetNamed("cheap", out _));
        Assert.Equal(2L, back.Views["cheap_count"].Result[0, "n"]);       // views (dataflows) come back live
        Assert.Equal("id", back.Identity.FieldFor("bom", "part"));
        Assert.Equal("# Findings", back.Artifacts["notes.md"].Text);
        var lin = back.Lineage.Latest("acme_parts");
        Assert.Equal("query", lin.Kind);
        Assert.True(back.Lineage.Check(lin).IsReproducible);              // the pinned source version came along
        Assert.Equal(10m, back.Queries.Execute(Query.From(back.Versions.Pins.Single().SourceName).Where("part_id", Equal, "P1").Plan)[0, "cost"]);
        // Continue working, then save again: the project is the unit of exchange between devices.
        back.Datasets.GetTable("parts").Insert(R(("part_id", "P4"), ("cost", 1m), ("supplier", "x")));
        DataProject.Save(back, "SupplyChain.dcproject", fileSystem: _fs);
        using var again = DataProject.Open("SupplyChain.dcproject", _fs);
        Assert.Equal(4, again.Datasets.GetTable("parts").Count);
    }

    /// <summary>P5 exit criterion: several workspaces forked, compared, merged, saved and reopened.</summary>
    [Fact]
    public void Workspaces_Survive_Save_And_Can_Still_Be_Merged()
    {
        using (var ctx = Build())
        {
            var a = ctx.Workspaces.Fork("cheaper-supplier");
            var b = ctx.Workspaces.Fork("new-part");
            a.Context.Datasets.GetTable("parts").Patch("P2", R(("cost", 18m)));
            a.Checkpoint("after-quote");
            a.Context.Datasets.GetTable("parts").Patch("P3", R(("supplier", "initech")));
            b.Context.Datasets.GetTable("parts").Insert(R(("part_id", "P9"), ("cost", 3m), ("supplier", "acme")));
            Assert.Equal("parts: +1 ~2 -0", ctx.Workspaces.Compare(a, b).Summary);   // from a to b
            DataProject.Save(ctx, "p.dcproject", fileSystem: _fs);
        }
        using var back = DataProject.Open("p.dcproject", _fs);
        var wa = back.Workspaces["cheaper-supplier"];
        var wb = back.Workspaces["new-part"];
        Assert.Equal(18m, wa.Context.Datasets.GetTable("parts").Find("P2")["cost"]);
        Assert.Equal(20m, back.Datasets.GetTable("parts").Find("P2")["cost"]);   // the original is still untouched
        Assert.Single(wa.Checkpoints);
        Assert.Contains(wa.History, e => e.Kind == "checkpoint");
        Assert.Equal("parts: +0 ~2 -0", wa.CompareToBase().Summary);             // fork point restored
        wa.Rollback("after-quote");
        Assert.Equal("globex", wa.Context.Datasets.GetTable("parts").Find("P3")["supplier"]);
        Assert.True(wa.MergeIntoBase().Applied);
        Assert.True(wb.MergeIntoBase().Applied);
        var parts = back.Datasets.GetTable("parts");
        Assert.Equal(18m, parts.Find("P2")["cost"]);
        Assert.NotNull(parts.Find("P9"));
        Assert.Equal(4, parts.Count);
    }

    [Fact]
    public void Formats_Are_Versioned_And_Migrated()
    {
        using (var ctx = Build()) DataProject.Save(ctx, "v.dcproject", fileSystem: _fs);
        var path = Path.Combine(_dir, "v.dcproject", "manifest.json");
        var m = JsonNode.Parse(File.ReadAllText(path));
        m.Set("format_version", (long)(DataProject.FormatVersion + 1));
        File.WriteAllText(path, m.ToJson());
        Assert.Throws<CapabilityNotSupportedException>(() => DataProject.Open("v.dcproject", _fs));

        // An older format goes through the registered migrations.
        m.Set("format_version", 0L);
        File.WriteAllText(path, m.ToJson());
        bool migrated = false;
        DataProject.Migrations[0] = (fs, p, manifest) => migrated = true;
        try
        {
            using var back = DataProject.Open("v.dcproject", _fs);
            Assert.True(migrated);
            Assert.Equal(3, back.Datasets.GetTable("parts").Count);
        }
        finally { DataProject.Migrations.Remove(0); }
        Assert.Throws<FormatException>(() =>
        {
            File.WriteAllText(path, "{\"format\":\"other\"}");
            DataProject.Open("v.dcproject", _fs);
        });
    }
}
