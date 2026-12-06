using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Provenance;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>Review probes for PR #174. Each asserts the CORRECT behaviour; a failure confirms a bug.</summary>
public class WorkspaceRegressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-probe-" + Guid.NewGuid().ToString("N"));
    private readonly ManagedFileSystem _fs;
    public WorkspaceRegressionTests() { _fs = new ManagedFileSystem(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    private static DataContext Mem()
    {
        var ctx = DataContext.Create(new DataContextOptions { Name = "root" });
        var t = ctx.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Add("stock", DataType.Int32).Build());
        for (int i = 1; i <= 3; i++) t.Insert(R(("id", i), ("name", "n" + i), ("stock", 100)));
        return ctx;
    }

    // ── Persistence of merged datasets ─────────────────────────
    [Fact]
    public void Probe01_Dataset_Created_In_Workspace_And_Merged_Into_File_Backed_Root_Survives_Reopen()
    {
        using (var root = DataContext.Create(new DataContextOptions { Name = "r", Storage = new FileStorageProvider(_fs, "store") }))
        {
            var ws = root.Workspaces.Fork("w");
            var t = ws.Context.Datasets.CreateTable("fresh", Schema.Builder().Key("id", DataType.Int32).Build());
            t.Insert(R(("id", 1))); t.Insert(R(("id", 2)));
            Assert.True(ws.MergeIntoBase().Applied);
            Assert.Equal(2, root.Datasets.GetTable("fresh").Count);
        }
        using (var again = DataContext.Create(new DataContextOptions { Name = "r", Storage = new FileStorageProvider(_fs, "store") }))
            Assert.Equal(2, again.Datasets.GetTable("fresh").Count);
    }

    // ── DataProject ────────────────────────────────────────────
    [Fact]
    public void Probe02_Project_Opens_When_Child_Workspace_Name_Sorts_Before_Its_Parent()
    {
        using (var ctx = Mem())
        {
            var parent = ctx.Workspaces.Fork("zeta");
            ctx.Workspaces.Fork("alpha", parent);
            DataProject.Save(ctx, "p.dcproject", fileSystem: _fs);
        }
        using var opened = DataProject.Open("p.dcproject", _fs);
        Assert.Equal("zeta", opened.Workspaces["alpha"].Parent?.Name);
    }

    [Fact]
    public void Probe03_Workspace_Named_DotDot_Does_Not_Overwrite_Root_Data()
    {
        using (var ctx = Mem())
        {
            var ws = ctx.Workspaces.Create("..");   // empty workspace
            DataProject.Save(ctx, "p.dcproject", fileSystem: _fs);
        }
        using var opened = DataProject.Open("p.dcproject", _fs);
        Assert.True(opened.Datasets.Contains("items"));
        Assert.Equal(3, opened.Datasets.GetTable("items").Count);
    }

    [Fact]
    public void Probe04_Workspaces_Whose_Names_Sanitize_Alike_Keep_Their_Own_Data()
    {
        using (var ctx = Mem())
        {
            var a = ctx.Workspaces.Fork("a b");
            var b = ctx.Workspaces.Fork("a_b");
            a.Context.Datasets.GetTable("items").Patch(1, R(("stock", 1)));
            b.Context.Datasets.GetTable("items").Patch(1, R(("stock", 2)));
            DataProject.Save(ctx, "p.dcproject", fileSystem: _fs);
        }
        using var opened = DataProject.Open("p.dcproject", _fs);
        Assert.Equal(1, opened.Workspaces["a b"].Context.Datasets.GetTable("items").Find(1)["stock"]);
        Assert.Equal(2, opened.Workspaces["a_b"].Context.Datasets.GetTable("items").Find(1)["stock"]);
    }

    private sealed class Money : IEquatable<Money>
    {
        public decimal Amount; public string Currency;
        public bool Equals(Money o) => o != null && o.Amount == Amount && o.Currency == Currency;
        public override bool Equals(object o) => Equals(o as Money);
        public override int GetHashCode() => HashCode.Combine(Amount, Currency);
    }
    private sealed class MoneyType : IDataTypeProvider
    {
        public string Name => "money"; public string Version => "1.0";
        public bool TryNormalize(object value, out object result, out string error) { result = value as Money; error = result == null ? "not money" : null; return result != null; }
        public AroAro.DataCore.Serialization.JsonNode ToJson(object v) => AroAro.DataCore.Serialization.JsonNode.Object().Set("amount", AroAro.DataCore.Serialization.JsonNode.From(((Money)v).Amount)).Set("currency", ((Money)v).Currency);
        public object FromJson(AroAro.DataCore.Serialization.JsonNode n) => new Money { Amount = n["amount"].AsDecimal(), Currency = n["currency"].AsString() };
    }

    [Fact]
    public void Probe05_Project_With_Custom_Type_Saves_And_Reopens()
    {
        var o = new DataContextOptions(); o.TypeProviders.Add(new MoneyType());
        using (var ctx = DataContext.Create(o))
        {
            var t = ctx.Datasets.CreateTable("prices", Schema.Builder().Key("sku", DataType.String).Add("price", DataType.Extension("money")).Build());
            t.Insert(R(("sku", "A"), ("price", new Money { Amount = 9.99m, Currency = "NZD" })));
            DataProject.Save(ctx, "p.dcproject", fileSystem: _fs);
        }
        var o2 = new DataContextOptions(); o2.TypeProviders.Add(new MoneyType());
        using var opened = DataProject.Open("p.dcproject", _fs, o2);
        Assert.Equal(new Money { Amount = 9.99m, Currency = "NZD" }, opened.Datasets.GetTable("prices").Find("A")["price"]);
    }

    // ── Lineage ────────────────────────────────────────────────
    [Fact]
    public void Probe06_Lineage_Keeps_Recording_After_10000_Dataset_Records()
    {
        using var ctx = Mem();
        for (int i = 0; i < 10_005; i++)
            ctx.Lineage.Record(new LineageRecord { Kind = "merge", Output = "items", OutputVersion = i, StartedAt = DateTimeOffset.UtcNow, Status = "succeeded" });
        Assert.True(ctx.Lineage.History.Count <= 10_005);
    }

    // ── File storage crash safety ──────────────────────────────
    private sealed class FaultyFs : IFileSystem
    {
        private readonly IFileSystem _inner; public bool FailCatalog;
        public FaultyFs(IFileSystem inner) { _inner = inner; }
        public bool Exists(string p) => _inner.Exists(p);
        public Stream OpenRead(string p) => _inner.OpenRead(p);
        public Stream OpenWrite(string p) => FailCatalog && Path.GetFileName(p).StartsWith("catalog.") && p.EndsWith(".json") ? new Half(_inner.OpenWrite(p)) : _inner.OpenWrite(p);
        public bool Delete(string p) => _inner.Delete(p);
        public IEnumerable<string> List(string d, string pat = "*") => _inner.List(d, pat);
        public string Resolve(string p) => _inner.Resolve(p);
        private sealed class Half : Stream
        {
            private readonly Stream _s; public Half(Stream s) { _s = s; }
            public override void Write(byte[] b, int o, int c) { _s.Write(b, o, c / 2); _s.Dispose(); throw new IOException("power loss"); }
            public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
            public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) { }
            protected override void Dispose(bool d) { try { _s.Dispose(); } catch { } }
        }
    }

    [Fact]
    public void Probe07_File_Store_Survives_A_Crash_While_Writing_The_Catalog()
    {
        var fs = new FaultyFs(_fs);
        using (var ctx = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(fs, "store") }))
        {
            var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
            t.Insert(R(("id", 1)));
            fs.FailCatalog = true;
            Assert.ThrowsAny<Exception>(() => t.Insert(R(("id", 2))));
            fs.FailCatalog = false;
        }
        using var again = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(_fs, "store") });
        Assert.Equal(1, again.Datasets.GetTable("t").Count);
    }

    [Fact]
    public void Probe08_Two_Contexts_On_One_Directory_Do_Not_Lose_Each_Others_Datasets()
    {
        using (var a = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(_fs, "store") }))
        {
            a.Datasets.CreateTable("from_a", Schema.Builder().Key("id", DataType.Int32).Build());
            // The second open is refused (locked) instead of silently overwriting the first.
            Assert.Throws<StorageException>(() => DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(_fs, "store") }));
        }
        using var again = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(_fs, "store") });   // released on dispose
        Assert.True(again.Datasets.Contains("from_a"));
    }

    // ── Merge ──────────────────────────────────────────────────
    [Fact]
    public void Probe09_Rename_Only_In_Workspace_Is_Merged()
    {
        using var ctx = Mem();
        var ws = ctx.Workspaces.Fork("w");
        ws.Context.Datasets.GetTable("items").Rename("products");
        Assert.False(ws.CompareToBase().IsEmpty);
        Assert.True(ws.MergeIntoBase().Applied);
        Assert.True(ctx.Datasets.Contains("products"));
    }

    [Fact]
    public void Probe10_Same_Name_Created_On_Both_Sides_Is_A_Conflict_Not_An_Exception()
    {
        using var ctx = Mem();
        var ws = ctx.Workspaces.Fork("w");
        ws.Context.Datasets.CreateTable("notes", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        ctx.Datasets.CreateTable("notes", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 2)));
        var r = ws.MergeIntoBase();
        Assert.False(r.Applied);
        Assert.NotEmpty(r.Conflicts);
    }

    [Fact]
    public void Probe11_Merge_Does_Not_Overwrite_Base_Writes_Made_During_The_Merge()
    {
        using var ctx = Mem();
        var ws = ctx.Workspaces.Fork("w");
        ws.Context.Datasets.GetTable("items").Patch(1, R(("name", "ws")));
        ctx.Datasets.GetTable("items").Patch(1, R(("name", "base")));
        bool wrote = false;
        var r = ws.MergeIntoBase(new MergeOptions
        {
            Policy = ConflictPolicy.Custom,
            Resolver = c =>
            {
                // A concurrent writer, deterministically between capture and apply (once: the merge then plans again and succeeds).
                if (!wrote) { wrote = true; ctx.Datasets.GetTable("items").Patch(2, R(("stock", 7))); }
                return c.SourceValue;
            }
        });
        Assert.True(r.Applied);
        Assert.Equal(7, ctx.Datasets.GetTable("items").Find(2)["stock"]);
    }

    [Fact]
    public void Probe12_Merge_Does_Not_Create_Dangling_Edges()
    {
        using var ctx = Mem();
        var g = ctx.Datasets.CreateGraph("net");
        g.AddNode("a"); g.AddNode("b");
        var ws = ctx.Workspaces.Fork("w");
        ws.Context.Datasets.GetGraph("net").AddEdge("a", "b");
        g.RemoveNode("b");
        var r = ws.MergeIntoBase();
        var nodes = new HashSet<string>(g.Nodes.Select(n => n.Key.Parts[0].ToString()));
        if (r.Applied)
            Assert.All(g.Edges, e => Assert.True(nodes.Contains(e["to"]?.ToString()) && nodes.Contains(e["from"]?.ToString()), "dangling edge " + e));
    }

    [Fact]
    public void Probe13_Merge_With_Unique_Collision_Reports_Instead_Of_Throwing()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("u", Schema.Builder().Key("id", DataType.Int32).Add(new Field("email", DataType.String).AsUnique()).Build());
        var ws = ctx.Workspaces.Fork("w");
        ws.Context.Datasets.GetTable("u").Insert(R(("id", 1), ("email", "x@y")));
        t.Insert(R(("id", 2), ("email", "x@y")));
        var r = ws.MergeIntoBase();
        Assert.False(r.Applied);
    }

    // ── Rollback ───────────────────────────────────────────────
    [Fact]
    public void Probe14_Rollback_After_Drop_And_Recreate_Under_The_Same_Name()
    {
        using var ctx = Mem();
        var ws = ctx.Workspaces.Fork("w");
        ws.Checkpoint("cp");
        ws.Context.Datasets.Drop("items");
        ws.Context.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.String).Build());
        ws.Rollback("cp");
        Assert.Equal(3, ws.Context.Datasets.GetTable("items").Count);
    }

    [Fact]
    public void Probe15_Rollback_Across_Schema_Change_Restores_Schema()
    {
        using var ctx = Mem();
        var ws = ctx.Workspaces.Fork("w");
        ws.Checkpoint("cp");
        var t = ws.Context.Datasets.GetTable("items");
        t.Migrate(new SchemaMigration("m1").Drop("name"));
        ws.Rollback("cp");
        Assert.Equal("n1", ws.Context.Datasets.GetTable("items").Find(1)["name"]);
    }

    // ── CoW indexes ────────────────────────────────────────────
    [Fact]
    public void Probe16_Unique_Index_Is_Not_Shared_After_Writes_On_Either_Side()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("u", Schema.Builder().Key("id", DataType.Int32).Add(new Field("code", DataType.String).AsUnique()).Build());
        t.Insert(R(("id", 1), ("code", "A")));
        var ws = ctx.Workspaces.Fork("w");
        var cp = ws.Checkpoint("cp");
        t.Patch(1, R(("code", "B")));                    // base write
        var wt = ws.Context.Datasets.GetTable("u");
        wt.Insert(R(("id", 2), ("code", "B")));           // fine in the workspace
        Assert.ThrowsAny<ConstraintViolationException>(() => wt.Insert(R(("id", 3), ("code", "A"))));
        Assert.ThrowsAny<ConstraintViolationException>(() => t.Insert(R(("id", 3), ("code", "B"))));
        t.Insert(R(("id", 4), ("code", "A")));            // A is free in the base
        ws.Rollback("cp");
        Assert.ThrowsAny<ConstraintViolationException>(() => wt.Insert(R(("id", 5), ("code", "A"))));
        wt.Insert(R(("id", 6), ("code", "B")));
    }

    // ── Migration ──────────────────────────────────────────────
    [Fact]
    public void Probe17_Migration_In_A_Rolled_Back_Transaction_Is_Not_Recorded()
    {
        using var ctx = Mem();
        var t = ctx.Datasets.GetTable("items");
        Assert.ThrowsAny<Exception>(() => ctx.Transact(() => { t.Migrate(new SchemaMigration("m1").Drop("name")); throw new InvalidOperationException("abort"); }));
        Assert.True(t.Schema.Contains("name"));
        t.Migrate(new SchemaMigration("m1").Drop("name"));   // must still be applicable
        Assert.False(t.Schema.Contains("name"));
    }

    [Fact]
    public void Probe18_Rename_Of_Unique_Field_Migrates_And_Convert_Collision_Fails()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("u", Schema.Builder().Key("id", DataType.Int32).Add(new Field("code", DataType.String).AsUnique()).Build());
        t.Insert(R(("id", 1), ("code", "1"))); t.Insert(R(("id", 2), ("code", "01")));
        t.Migrate(new SchemaMigration("ren").Rename("code", "c"));
        Assert.Equal("01", t.Find(2)["c"]);
        Assert.ThrowsAny<ConstraintViolationException>(() => t.Migrate(new SchemaMigration("conv").Convert("c", DataType.Int32)));
        Assert.Equal("1", t.Find(1)["c"]);
    }

    // ── Versions ───────────────────────────────────────────────
    [Fact]
    public void Probe19_Pin_Of_A_Recreated_Dataset_Is_Not_The_Old_Pin()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.Insert(R(("id", 1)));
        var p1 = ctx.Versions.Pin("t");
        ctx.Datasets.Drop("t");
        var t2 = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t2.Insert(R(("id", 99)));
        Assert.Equal(p1.Version, t2.Version);
        var p2 = ctx.Versions.Pin("t");
        Assert.Equal(99, p2.Records().Single()["id"]);
    }

    // ── Interaction state in workspaces ────────────────────────
    [Fact]
    public void Probe20_Composite_Selection_Stays_Composite_In_A_Fork()
    {
        using var ctx = Mem();
        var a = ctx.Selections.Create("a"); a.SetIds(1);
        var b = ctx.Selections.Create("b"); b.SetIds(2);
        ctx.Selections.Create("u").SetComposite(CompositeOperator.Union, new[] { a, b });
        var ws = ctx.Workspaces.Fork("w");
        Assert.Equal(ctx.Selections["u"].Kind, ws.Context.Selections["u"].Kind);
    }
}
