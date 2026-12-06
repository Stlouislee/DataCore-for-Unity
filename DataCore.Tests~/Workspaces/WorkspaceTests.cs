using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST P5 (workspaces): 4-16, 4-17, 8-02, 11.1-01…03, 11.2-01…07, 24-08.</summary>
public class WorkspaceTests : IDisposable
{
    private readonly DataContext _root = DataContext.Create(new DataContextOptions { Name = "root" });
    private readonly DataTable _items;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public WorkspaceTests()
    {
        _items = _root.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.Int32)
            .Add("name", DataType.String).Add("price", DataType.Decimal).Add("stock", DataType.Int32).Build());
        for (int i = 1; i <= 5; i++) _items.Insert(R(("id", i), ("name", "item" + i), ("price", i * 10m), ("stock", 100)));
        var g = _root.Datasets.CreateGraph("net");
        g.AddNode("a"); g.AddNode("b"); g.AddEdge("a", "b");
        _root.Parameters.Create("min_price", 0m);
    }

    public void Dispose() => _root.Dispose();

    [Fact]
    public void Fork_Shares_Records_And_Never_Touches_The_Base()
    {
        var before = _items.Snapshot().Records.ToList();
        var ws = _root.Workspaces.Fork("what-if");
        var t = ws.Context.Datasets.GetTable("items");
        Assert.Equal(5, t.Count);
        // Copy-on-write: the forked records are the very same objects until someone writes.
        Assert.Same(before[0], t.Find(1));

        t.Patch(1, R(("price", 999m)));
        t.Insert(R(("id", 6), ("name", "new"), ("price", 1m), ("stock", 1)));
        ws.Context.Datasets.GetGraph("net").AddNode("c");
        Assert.Equal(10m, _items.Find(1)["price"]);          // base untouched
        Assert.Equal(5, _items.Count);
        Assert.Equal(2, _root.Datasets.GetGraph("net").NodeCount);
        // …and base writes do not leak into the workspace.
        _items.Patch(2, R(("stock", 0)));
        Assert.Equal(100, t.Find(2)["stock"]);
        Assert.Same(before[2], t.Find(3));                    // untouched records still shared
        Assert.Equal(1L, ws.BaseVersions["items"] - 4);       // forked at version 5 (5 inserts)

        // Queries, views and operators work in the workspace unchanged.
        Assert.Equal(6, ws.Context.Queries.Execute(Query.From("items").Plan).Count);
        Assert.Equal(0m, ws.Context.Parameters["min_price"].Value);
        Assert.Equal(_root.Workspaces["what-if"], ws);
        Assert.NotNull(_root.Catalog.Find(ResourceKinds.Workspace, "what-if"));
    }

    [Fact]
    public void Create_Import_Copy_And_Delete_Datasets()
    {
        var ws = _root.Workspaces.Create("scratch");
        Assert.Empty(ws.Context.Datasets.All);
        var imported = (DataTable)ws.Import(_items, "items_copy");
        Assert.Equal(5, imported.Count);
        var copy = (DataTable)ws.Copy("items_copy", "items_copy2");
        copy.Delete(1);
        Assert.Equal(5, imported.Count);
        Assert.True(ws.Context.Datasets.Drop("items_copy"));
        Assert.True(_root.Datasets.Contains("items"));
        Assert.Contains(ws.History, e => e.Kind == "import");
        Assert.Contains(ws.History, e => e.Kind == "change");
    }

    [Fact]
    public void Checkpoints_And_Rollback_Update_Views()
    {
        var ws = _root.Workspaces.Fork("cp");
        var t = ws.Context.Datasets.GetTable("items");
        var view = ws.Context.Views.Define("total", Query.From("items").Aggregate(Agg.Sum("stock", "s")).Plan);
        Assert.Equal(500L, Convert.ToInt64(view.Result[0, "s"]));
        var cp = ws.Checkpoint("start", "before experiments");
        Assert.Equal(5L, cp.Versions["items"]);
        t.Patch(1, R(("stock", 0)));
        t.Delete(2);
        ws.Context.Datasets.CreateTable("scratch", Schema.Builder().Key("id", DataType.Int32).Build());
        Assert.Equal(300L, Convert.ToInt64(view.Result[0, "s"]));
        ws.Rollback("start");
        Assert.Equal(500L, Convert.ToInt64(view.Result[0, "s"]));
        Assert.Equal(100, t.Find(1)["stock"]);
        Assert.False(ws.Context.Datasets.Contains("scratch"));
        Assert.True(t.Version > 7);                            // rollback is a new version
        Assert.Throws<ResourceNotFoundException>(() => ws.Rollback("nope"));
        Assert.Throws<InvalidOperationException>(() => ws.Checkpoint("start"));
        Assert.Contains(ws.History, e => e.Kind == "rollback");
    }

    [Fact]
    public void Compare_Reports_Datasets_Records_And_Fields()
    {
        var a = _root.Workspaces.Fork("a");
        var b = _root.Workspaces.Fork("b");
        a.Context.Datasets.GetTable("items").Patch(1, R(("price", 11m)));
        a.Context.Datasets.GetTable("items").Delete(5);
        a.Context.Datasets.CreateTable("extra", Schema.Builder().Key("id", DataType.Int32).Build());
        var d = _root.Workspaces.Compare(b, a);
        var items = d["items"];
        Assert.Equal(1, items.Updated);
        Assert.Equal(1, items.Deleted);
        var change = items.Records.Single(r => !r.IsDelete).Fields.Single();
        Assert.Equal("price", change.Field);
        Assert.Equal(10m, change.Before);
        Assert.Equal(11m, change.After);
        Assert.True(d["extra"].Added);
        Assert.Contains("items: +0 ~1 -1", d.Summary);
        Assert.True(_root.Workspaces.Compare(null, b).IsEmpty);   // b == root
        Assert.Equal(d.Summary, a.CompareToBase().Summary);
    }

    [Fact]
    public void Merge_Combines_Different_Fields_And_Detects_Same_Field_Conflicts()
    {
        var ws = _root.Workspaces.Fork("edit");
        var t = ws.Context.Datasets.GetTable("items");
        t.Patch(1, R(("price", 12m)));                         // workspace: price of 1
        t.Patch(2, R(("price", 25m)));                         // workspace: price of 2 …
        t.Insert(R(("id", 7), ("name", "seven"), ("price", 7m), ("stock", 7)));
        _items.Patch(1, R(("stock", 50)));                     // base: stock of 1 (different field: merges)
        _items.Patch(2, R(("price", 21m)));                    // … base: price of 2 too (conflict)

        var blocked = ws.MergeIntoBase();
        Assert.False(blocked.Applied);
        var c = blocked.Conflicts.Single();
        Assert.Equal(ConflictKind.Field, c.Kind);
        Assert.Equal("price", c.Field);
        Assert.Equal(20m, c.BaseValue);
        Assert.Equal(21m, c.TargetValue);
        Assert.Equal(25m, c.SourceValue);
        Assert.Equal(21m, _items.Find(2)["price"]);            // nothing applied
        Assert.Equal(5, _items.Count);

        var changes = new ConcurrentQueue<DataChangeSet>();
        using var sub = _root.Changes.Subscribe(changes.Enqueue);
        var merged = ws.MergeIntoBase(new MergeOptions { Policy = ConflictPolicy.PreferSource });
        Assert.True(merged.Applied);
        Assert.Equal(12m, _items.Find(1)["price"]);
        Assert.Equal(50, _items.Find(1)["stock"]);             // both sides' fields kept
        Assert.Equal(25m, _items.Find(2)["price"]);
        Assert.Equal(6, _items.Count);
        Assert.Contains(changes, cs => cs.DatasetName == "items" && cs.Source == "merge:edit");
        // The workspace now has the base's change too, and a second merge has nothing to do.
        Assert.Equal(50, t.Find(1)["stock"]);
        Assert.True(ws.CompareToBase().IsEmpty);
        Assert.True(ws.MergeIntoBase().Applied);
    }

    [Fact]
    public void Merge_Policies_And_Record_Level_Conflicts()
    {
        var ws = _root.Workspaces.Fork("p");
        ws.Context.Datasets.GetTable("items").Delete(3);
        _items.Patch(3, R(("stock", 1)));
        var r = ws.MergeIntoBase();
        Assert.Equal(ConflictKind.DeleteModify, r.Conflicts.Single().Kind);
        var keep = ws.MergeIntoBase(new MergeOptions { Policy = ConflictPolicy.PreferTarget });
        Assert.True(keep.Applied);
        Assert.Equal(1, _items.Find(3)["stock"]);

        var ws2 = _root.Workspaces.Fork("p2");
        ws2.Context.Datasets.GetTable("items").Patch(4, R(("name", "ws")));
        _items.Patch(4, R(("name", "base")));
        var custom = ws2.MergeIntoBase(new MergeOptions { Policy = ConflictPolicy.Custom, Resolver = c => $"{c.TargetValue}+{c.SourceValue}" });
        Assert.True(custom.Applied);
        Assert.Equal("base+ws", _items.Find(4)["name"]);

        // Insert/insert with the same key.
        var ws3 = _root.Workspaces.Fork("p3");
        ws3.Context.Datasets.GetTable("items").Insert(R(("id", 9), ("name", "x"), ("price", 1m), ("stock", 1)));
        _items.Insert(R(("id", 9), ("name", "y"), ("price", 1m), ("stock", 1)));
        Assert.Equal(ConflictKind.InsertInsert, ws3.MergeIntoBase().Conflicts.Single().Kind);
    }

    [Fact]
    public void Datasets_Created_And_Dropped_In_A_Workspace_Merge_Back()
    {
        var ws = _root.Workspaces.Fork("ddl");
        var extra = ws.Context.Datasets.CreateTable("extra", Schema.Builder().Key("id", DataType.Int32).Add("v", DataType.String).Build());
        extra.Insert(R(("id", 1), ("v", "x")));
        ws.Context.Datasets.Drop("net");
        Assert.True(ws.MergeIntoBase().Applied);
        Assert.Equal("x", _root.Datasets.GetTable("extra").Find(1)["v"]);
        Assert.False(_root.Datasets.Contains("net"));

        // Dropped in one, changed in the other: conflict.
        var ws2 = _root.Workspaces.Fork("ddl2");
        ws2.Context.Datasets.Drop("extra");
        _root.Datasets.GetTable("extra").Insert(R(("id", 2), ("v", "y")));
        Assert.Equal(ConflictKind.Dataset, ws2.MergeIntoBase().Conflicts.Single().Kind);
    }

    [Fact]
    public void Branches_Of_Branches_And_Controlled_Publication()
    {
        var a = _root.Workspaces.Fork("a");
        a.Context.Datasets.GetTable("items").Patch(1, R(("name", "A")));
        var b = _root.Workspaces.Fork("b", from: a);
        Assert.Same(a, b.Parent);
        Assert.Equal("A", b.Context.Datasets.GetTable("items").Find(1)["name"]);
        b.Context.Datasets.GetTable("items").Patch(1, R(("stock", 1)));
        Assert.True(b.MergeIntoBase().Applied);               // into a, not the root
        Assert.Equal(1, a.Context.Datasets.GetTable("items").Find(1)["stock"]);
        Assert.Equal(100, _items.Find(1)["stock"]);

        var rejected = a.Publish(diff => diff["items"].Updated == 0);
        Assert.False(rejected.Applied);
        Assert.Equal("item1", _items.Find(1)["name"]);
        var published = a.Publish(diff => diff["items"].Updated == 1);
        Assert.True(published.Applied);
        Assert.Equal("A", _items.Find(1)["name"]);
        Assert.Contains(a.History, e => e.Kind == "publish");
    }

    [Fact]
    public void Events_Are_Scoped_Per_Workspace_And_Released()
    {
        var ws = _root.Workspaces.Fork("ev");
        int rootEvents = 0, wsEvents = 0;
        using var r = _root.Changes.Subscribe(_ => rootEvents++);
        var w = ws.Context.Changes.Subscribe(_ => wsEvents++);
        ws.Context.Datasets.GetTable("items").Patch(1, R(("stock", 1)));
        Assert.Equal(0, rootEvents);
        Assert.Equal(1, wsEvents);
        w.Dispose();
        ws.Context.Datasets.GetTable("items").Patch(1, R(("stock", 2)));
        Assert.Equal(1, wsEvents);
        Assert.True(_root.Workspaces.Remove("ev"));
        Assert.True(ws.IsDisposed);
        Assert.Equal(0, ws.Context.Changes.SubscriberCount);
    }

    [Fact]
    public void Sessions_Open_Workspaces_And_Release_Their_State()
    {
        _root.Operators.Register(new Sleepy());               // custom operators are carried into forks
        var ws = _root.Workspaces.Fork("shared");
        var alice = _root.Sessions.Start("alice");
        var agent = _root.Sessions.Start("planner", SessionKind.Agent);
        alice.Active = ws;
        agent.Open("shared");
        Assert.Same(ws.Context, alice.Context);
        Assert.Same(_root, agent.Context);                    // nothing active: the root
        alice.Variables["filter"] = "north";

        var job = alice.Run("sleepy", new Dictionary<string, OperatorInput>());
        SpinWait.SpinUntil(() => job.Status == JobStatus.Running, 5000);
        alice.Dispose();
        Assert.True(alice.IsEnded);
        Assert.Empty(alice.Variables);
        Assert.ThrowsAny<OperationCanceledException>(() => job.Task.GetAwaiter().GetResult());
        Assert.False(ws.IsDisposed);                           // workspaces outlive sessions …
        var bob = _root.Sessions.Start("bob");
        Assert.Same(ws, bob.Open("shared"));                  // … and can be reopened elsewhere
        Assert.DoesNotContain(alice, _root.Sessions.All);
        Assert.Contains(agent, _root.Sessions.All);
    }

    private sealed class Sleepy : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor { Name = "sleepy", Outputs = new[] { new PortDescriptor("x", PortKind.Scalar, optional: true) } };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            ct.WaitHandle.WaitOne(10_000);
            ct.ThrowIfCancellationRequested();
            return new OperatorResult(new Dictionary<string, OperatorValue>());
        }
    }

    [Fact]
    public void Forking_A_Large_Table_Is_Cheap()
    {
        var big = _root.Datasets.CreateTable("big", Schema.Builder().Key("id", DataType.Int32).Add("v", DataType.Float64).Build());
        big.InsertMany(Enumerable.Range(0, 200_000).Select(i => (IDictionary<string, object>)R(("id", i), ("v", (double)i))));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) _root.Workspaces.Fork("f" + i, datasets: new[] { "big" });
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"20 forks of 200k rows took {sw.ElapsedMilliseconds} ms");
        var f = _root.Workspaces["f3"].Context.Datasets.GetTable("big");
        f.Patch(5, R(("v", -1.0)));
        Assert.Equal(5.0, big.Find(5)["v"]);
        Assert.Equal(5.0, _root.Workspaces["f4"].Context.Datasets.GetTable("big").Find(5)["v"]);
    }
}
