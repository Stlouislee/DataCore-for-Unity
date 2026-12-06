using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Tooling;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Tooling;

/// <summary>CHECKLIST P8 (the programmatic side of every editor tool): 16-01, 16-03, 16-04, 16-05, 16-07, 16-09, 16-17, 16-18.</summary>
public class EditorApiTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Inspector_Pages_Sort_And_Search()
    {
        var t = _ctx.Datasets.CreateTable("people", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Add("age", DataType.Int32).Build());
        t.InsertMany(Enumerable.Range(1, 95).Select(i => (IDictionary<string, object>)R(("id", i), ("name", i % 10 == 0 ? "Zoë " + i : "Ann " + i), ("age", 100 - i))));
        var p0 = DataBrowser.Page(_ctx, "people", 0, 20);
        Assert.Equal(Enumerable.Range(1, 20).Cast<object>(), p0.Column("id"));
        var last = DataBrowser.Page(_ctx, "people", 4, 20);
        Assert.Equal(15, last.Count);
        Assert.Equal(95, DataBrowser.Count(_ctx, "people"));
        Assert.Equal(5, DataBrowser.Page(_ctx, "people", 0, 20, "age", descending: false)[0, "age"]);
        Assert.Equal(9, DataBrowser.Count(_ctx, "people", "zoë"));                         // case-insensitive, any text field
        Assert.Equal(2, DataBrowser.Count(_ctx, "people", "42"));                          // numbers too: id 42, and id 58 whose age is 42
    }

    [Fact]
    public void Graph_Inspector_Shows_A_Node_Its_Edges_And_Neighbours()
    {
        var g = _ctx.Datasets.CreateGraph("net", edgeProperties: Schema.Builder().Add("w", DataType.Float64).Build());
        foreach (var n in new[] { "a", "b", "c" }) g.AddNode(n);
        g.AddEdge("a", "b", properties: R(("w", 2.0)));
        g.AddEdge("c", "a");
        var v = DataBrowser.Node(_ctx, "net", "a");
        Assert.Equal("a", v.Node["id"]);
        Assert.Equal(2.0, Assert.Single(v.Outgoing)["w"]);
        Assert.Single(v.Incoming);
        Assert.Equal(new[] { "b", "c" }, v.Neighbours.OrderBy(x => x));
        Assert.Equal(2, DataBrowser.Count(_ctx, "net", collection: "edges"));
    }

    [Fact]
    public void Schema_Designer_Migrates_Existing_Tables()
    {
        var t = _ctx.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.Int32).Add("price", DataType.String).Add("old", DataType.String).Build());
        t.Insert(R(("id", 1), ("price", "9.5"), ("old", "x")));
        var target = Schema.Builder().Key("id", DataType.Int32).Add("price", DataType.Float64).Add(new Field("currency", DataType.String)).Build();
        var changes = SchemaDesign.Apply(t, target);
        Assert.NotEmpty(changes);
        Assert.Equal(9.5, t.Find(1)["price"]);
        Assert.Equal(new[] { "id", "price", "currency" }, t.Schema.Fields.Select(f => f.Name));
    }

    [Fact]
    public void What_The_Editor_Authors_Loads_In_The_Runtime()
    {
        // Authored (as the editor tools do): a schema, a saved query, a dataflow, a connection.
        var dir = Path.Combine(Path.GetTempPath(), "dc-defs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "orders.csv"), "id,amount\n1,10\n2,32\n");
        var orders = _ctx.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("amount", DataType.Float64).Build());
        _ctx.Datasets.CreateGraph("routes");
        _ctx.Queries.SaveNamed("big_orders", Query.From("orders").Where("amount", Greater, 20.0).Plan);
        _ctx.Views.Define("order_total", Query.From("orders").Aggregate(Agg.Sum("amount", "total")).Plan);
        _ctx.Views.Define("order_total_x2", Query.From("order_total").Extend(new NamedExpr("x2", new BinaryExpr(BinaryOperator.Multiply, new ColumnExpr("total"), new LiteralExpr(2.0)))).Plan);
        var defs = DataDefinitions.Capture(_ctx);
        defs.Connections["orders_csv"] = new ConnectionDefinition { Connector = "file", Mode = SourceMode.Reference, Dataset = "orders.csv" };
        defs.Connections["orders_csv"].Options["path"] = dir;
        string json = defs.ToJson(_ctx.Types).ToJson(true);
        Assert.DoesNotContain("secret", json);

        // The runtime: a fresh context loads the document.
        using var runtime = DataContext.Create(new DataContextOptions { Platform = new AroAro.DataCore.Platform.DataPlatform(fileSystem: new ManagedFileSystem(dir)) });
        var problems = DataDefinitions.Parse(json, runtime.Types).Apply(runtime);
        Assert.Empty(problems);
        Assert.True(runtime.Datasets.Contains("routes"));
        runtime.Datasets.GetTable("orders").Insert(R(("id", 1), ("amount", 50.0)));
        Assert.Equal(1, runtime.Queries.Execute(runtime.Queries.NamedQueries["big_orders"]).Count);
        Assert.Equal(100.0, runtime.Views["order_total_x2"].Result[0, "x2"]);           // dataflows in dependency order
        Assert.Equal(2, runtime.Queries.Execute(Query.From("orders_csv").Plan).Count);   // the connection works
        Directory.Delete(dir, true);
    }
}
