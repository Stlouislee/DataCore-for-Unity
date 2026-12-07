#pragma warning disable CS0618
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Plan;

/// <summary>CHECKLIST 7.2-03 (legacy fluent APIs as IR front-ends), 18-02 (columnar batches), 18-08 (async I/O).</summary>
public class LegacyFrontendTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Tabular_Fluent_Queries_Become_IR()
    {
        var t = _ctx.Datasets.CreateTable("p", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Add("age", DataType.Float64).Build());
        for (int i = 1; i <= 20; i++) t.Insert(R(("id", i), ("name", i % 2 == 0 ? "Ann" + i : null), ("age", (double)(20 + i))));
        var q = t.AsTabularQuery().WhereGreaterThan("age", 25).WhereIsNotNull("name").OrderByDescending("age").Page(2, 3).Select("id", "age");
        var ir = ((IrTabularQuery)q).Plan;
        Assert.Contains("filter", ir.ToJsonText());                                                   // it is IR: serializable …
        var rows = _ctx.Queries.Execute(PlanNode.FromJson(ir.ToJson()));                              // … and runs from its JSON
        Assert.Equal(new object[] { 14, 12, 10 }, rows.Column("id"));
        Assert.Equal(rows.Column("id"), q.ToDictionaries().Select(d => d["id"]));
        Assert.Equal(8, t.AsTabularQuery().WhereBetween("age", 26, 40).WhereIsNotNull("name").Count());
        Assert.Equal(27.5, t.AsTabularQuery().WhereIn("id", new[] { 5, 10 }).Average("age"));                // ages 25 and 30
        Assert.Equal(new[] { 1, 3 }, t.AsTabularQuery().WhereIn("id", new[] { 2, 4 }).ToRowIndices());
        Assert.Contains("scan p", _ctx.Queries.Explain(ir));
    }

    [Fact]
    public void Graph_Fluent_Queries_Become_IR()
    {
        var g = _ctx.Datasets.CreateGraph("g", Schema.Builder().Key("id", DataType.String).Add("kind", DataType.String).Build());
        foreach (var (n, k) in new[] { ("a", "x"), ("b", "y"), ("c", "x"), ("d", "x") }) g.AddNode(n, R(("kind", k)));
        g.AddEdge("a", "b"); g.AddEdge("b", "c"); g.AddEdge("c", "d");
        var q = g.AsGraphQuery().From("a").TraverseOut().MaxDepth(2);
        Assert.Equal(new[] { "b", "c" }, q.ToNodeIds().OrderBy(x => x));
        Assert.Equal(new[] { ("a", "b"), ("b", "c") }, q.ToEdges().OrderBy(e => e.From));
        Assert.Equal(3, g.AsGraphQuery().WhereNodeProperty("kind", QueryOp.Eq, "x").CountNodes());
        Assert.Equal(1, g.AsGraphQuery().WhereNodeProperty("kind", QueryOp.Eq, "x").CountEdges());     // c→d
    }

    [Fact]
    public void Results_Stream_As_Typed_Columns()
    {
        var t = _ctx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int64).Add("v", DataType.Float64).Add("ok", DataType.Bool).Add("s", DataType.String).Build());
        t.InsertMany(Enumerable.Range(0, 2500).Select(i => (IDictionary<string, object>)R(("id", (long)i), ("v", i % 10 == 0 ? null : (object)(i * 0.5)), ("ok", i % 2 == 0), ("s", "x"))));
        var batches = _ctx.Queries.Stream(Query.From("m").OrderBy("id").Plan, batchSize: 1000).ColumnBatches().ToList();
        Assert.Equal(new[] { 1000, 1000, 500 }, batches.Select(b => b.Count));
        var b0 = batches[0];
        Assert.Equal(999L, b0.Longs("id")[999]);
        Assert.Equal(0.5, b0.Doubles("v")[1]);
        Assert.True(b0.IsNull("v", 0) && double.IsNaN(b0.Doubles("v")[0]));
        Assert.True(b0.Bools("ok")[0]);
        Assert.Equal("x", b0.Values("s")[0]);
        Assert.Throws<InvalidOperationException>(() => b0.Doubles("s"));
    }

    [Fact]
    public async Task Project_IO_Has_Async_Versions()
    {
        _ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        var fs = new InMemoryFileSystem();
        await ProjectExchange.SaveAsync(_ctx, "p", fileSystem: fs);
        using (var back = await ProjectExchange.OpenAsync("p", fs)) Assert.Equal(1, back.Datasets.GetTable("t").Count);
        var bytes = await ProjectExchange.PackAsync(_ctx);
        using (var again = await ProjectExchange.UnpackAsync(bytes)) Assert.Equal(1, again.Datasets.GetTable("t").Count);
    }
}
