using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Model;
using Xunit;

namespace DataCore.Tests.Model;

/// <summary>
/// The storage contract (CHECKLIST P1 exit: "InMemory 与 LiteDB 两个存储 Provider 通过同一套契约测试").
/// Every test runs against each provider; "reopen" creates a fresh context over the same store.
/// </summary>
public abstract class StorageContractTests : IDisposable
{
    protected abstract IStorageProvider NewProvider();

    private readonly List<DataContext> _contexts = new();

    protected DataContext Open()
    {
        var ctx = DataContext.Create(new DataContextOptions { Storage = NewProvider() });
        _contexts.Add(ctx);
        return ctx;
    }

    protected DataContext Reopen(DataContext ctx)
    {
        ctx.Dispose();
        return Open();
    }

    public virtual void Dispose()
    {
        foreach (var c in _contexts) c.Dispose();
    }

    /// <summary>Runs on a new thread that does not inherit the caller's ambient transaction.</summary>
    protected static void RunOnOtherFlow(Action action)
    {
        Exception error = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            // The context is captured at Start(), so start while flow is suppressed.
            thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
            thread.Start();
        }
        thread.Join();
        if (error != null) throw new AggregateException(error);
    }

    private static Dictionary<string, object> R(params (string, object)[] fields) => fields.ToDictionary(f => f.Item1, f => f.Item2);

    private static Schema Machines() => Schema.Parse(@"{
        ""fields"": [
          { ""name"": ""machine_id"", ""type"": ""string"", ""role"": ""primary_key"" },
          { ""name"": ""temperature"", ""type"": ""float64"", ""semantic_type"": ""temperature"", ""unit"": ""celsius"" },
          { ""name"": ""observed_at"", ""type"": ""timestamp"", ""timezone"": ""UTC"", ""role"": ""event_time"" },
          { ""name"": ""serial"", ""type"": ""string"", ""unique"": true },
          { ""name"": ""status"", ""type"": ""categorical"", ""nullable"": false, ""default"": ""idle"" }
        ]}");

    // ── Persistence round trip (12.1-01, 12.1-03, 5.2-16) ─────────

    [Fact]
    public void Every_Type_Survives_A_Round_Trip_Through_Storage()
    {
        var schema = Schema.Builder()
            .Key("id", DataType.Int64)
            .Add("b", DataType.Bool).Add("i32", DataType.Int32).Add("u32", DataType.UInt32).Add("u64", DataType.UInt64)
            .Add("f32", DataType.Float32).Add("f64", DataType.Float64).Add("dec", DataType.Decimal)
            .Add("s", DataType.String).Add("cat", DataType.Categorical)
            .Add("date", DataType.Date).Add("time", DataType.Time).Add("ts", DataType.Timestamp).Add("dur", DataType.Duration)
            .Add("uuid", DataType.Uuid).Add("ent", DataType.EntityId).Add("bin", DataType.Binary).Add("blob", DataType.BlobRef)
            .Add("coord", DataType.Coordinate)
            .Add("list", DataType.ListOf(DataType.Int64))
            .Add("struct", DataType.StructOf(new StructMember("a", DataType.String), new StructMember("n", DataType.Float64)))
            .Add("map", DataType.MapOf(DataType.String, DataType.Int32))
            .Build();
        var guid = Guid.NewGuid();
        var ts = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero).AddTicks(1234567);
        var row = R(("id", 1L), ("b", true), ("i32", -5), ("u32", 4000000000u), ("u64", ulong.MaxValue),
            ("f32", 1.5f), ("f64", 0.1), ("dec", 12345678901234567890.123456789m),
            ("s", "héllo \"q\""), ("cat", "red"), ("date", new DcDate(2026, 2, 28)), ("time", new DcTime(23, 59, 58, 999)),
            ("ts", ts), ("dur", TimeSpan.FromTicks(-987654321)), ("uuid", guid), ("ent", new EntityId("machine", "M-001")),
            ("bin", new byte[] { 0, 1, 255 }), ("blob", new BlobRef("file://a.png", "image/png", 42)),
            ("coord", new Coordinate(174.76, -36.85, 12)),
            ("list", new object[] { 1L, 2L, null }),
            ("struct", R(("a", "x"), ("n", 2.5))),
            ("map", new Dictionary<string, int> { ["k"] = 7 }));

        var ctx = Open();
        var written = ctx.Datasets.CreateTable("all_types", schema).Insert(row);
        ctx = Reopen(ctx);
        var read = ctx.Datasets.GetTable("all_types").Find(1L);

        Assert.NotNull(read);
        foreach (var f in schema.Fields)
        {
            Assert.True(ValueEqualityComparer.Instance.Equals(written[f.Name], read[f.Name]), $"{f.Name}: {written[f.Name]} != {read[f.Name]}");
            Assert.Equal(written[f.Name]?.GetType(), read[f.Name]?.GetType()); // no silent type drift (int vs long vs decimal)
        }
        Assert.Equal(ts, (DateTimeOffset)read["ts"]); // tick precision kept
        Assert.Equal(12345678901234567890.123456789m, read["dec"]); // decimal never via double
    }

    [Fact]
    public void Catalog_Schema_And_Versions_Survive_Reopen()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("machines", Machines(), "factory floor");
        t.Insert(R(("machine_id", "M1"), ("serial", "S1")));
        t.Patch("M1", R(("temperature", 21.5)));
        Assert.Equal(2, t.Version);

        ctx = Reopen(ctx);
        var again = ctx.Datasets.GetTable("machines");
        Assert.Equal(t.Id, again.Id);
        Assert.Equal(2, again.Version);
        Assert.Equal("factory floor", again.Description);
        Assert.Equal("celsius", again.Schema["temperature"].Unit);
        Assert.True(again.Schema["observed_at"].HasRole(FieldRoles.EventTime));
        Assert.Equal("idle", again.Find("M1")["status"]);
        Assert.Equal(21.5, again.Find("M1")["temperature"]);
    }

    [Fact]
    public void Records_Load_Lazily_On_First_Access()
    {
        var ctx = Open();
        ctx.Datasets.CreateTable("lazy", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        ctx = Reopen(ctx);
        var t = (DataTable)ctx.Datasets["lazy"];
        Assert.False(t.Collections[DataTable.RowsCollection].Loaded);
        Assert.Equal(1, t.Count);
        Assert.True(t.Collections[DataTable.RowsCollection].Loaded);
    }

    [Fact]
    public void Generated_Keys_Continue_After_Reopen()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("log", Schema.Builder().Add("msg", DataType.String).Build());
        var a = t.Insert(R(("msg", "a")));
        t.Insert(R(("msg", "b")));
        ctx = Reopen(ctx);
        var c = ctx.Datasets.GetTable("log").Insert(R(("msg", "c")));
        Assert.True(c.Key.CompareTo(a.Key) > 0);
        Assert.Equal(3, ctx.Datasets.GetTable("log").Count);
        Assert.Equal(new[] { "a", "b", "c" }, ctx.Datasets.GetTable("log").Records.Select(r => (string)r["msg"]));
    }

    [Fact]
    public void Dropped_Datasets_Stay_Dropped_After_Reopen()
    {
        var ctx = Open();
        ctx.Datasets.CreateTable("tmp", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        Assert.True(ctx.Datasets.Drop("tmp"));
        ctx = Reopen(ctx);
        Assert.False(ctx.Datasets.Contains("tmp"));
        ctx.Datasets.CreateTable("tmp", Schema.Builder().Key("id", DataType.Int32).Build());
        Assert.Equal(0, ctx.Datasets.GetTable("tmp").Count);
    }

    // ── Identity (5.4) ─────────────────────────────────────────────

    [Fact]
    public void Records_Are_Addressed_By_Key_Not_Position()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("m", Machines());
        t.InsertMany(new[] { R(("machine_id", "B")), R(("machine_id", "A")), R(("machine_id", "C")) });
        t.Delete("A");
        Assert.Null(t.Find("A"));
        Assert.Equal("B", t.Find("B")["machine_id"]);
        Assert.Equal(new[] { "B", "C" }, t.Records.Select(r => (string)r.Key.Value));
    }

    [Fact]
    public void Composite_Keys_Work()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("readings", Schema.Builder()
            .Add("machine", DataType.String, false).Add("at", DataType.Int64, false).Add("v", DataType.Float64)
            .PrimaryKey("machine", "at").Build());
        t.Insert(R(("machine", "M1"), ("at", 1L), ("v", 1.0)));
        t.Insert(R(("machine", "M1"), ("at", 2L), ("v", 2.0)));
        Assert.Equal(2.0, t.Find("M1", 2L)["v"]);
        Assert.Throws<ConstraintViolationException>(() => t.Insert(R(("machine", "M1"), ("at", 1L))));
        ctx = Reopen(ctx);
        Assert.Equal(1.0, ctx.Datasets.GetTable("readings").Find("M1", 1)["v"]);
    }

    [Fact]
    public void Graph_Edges_Have_Own_Ids_Types_And_Allow_Multi_Edges()
    {
        var ctx = Open();
        var g = ctx.Datasets.CreateGraph("plant", edgeProperties: Schema.Builder().Add("weight", DataType.Float64).Build());
        g.AddNode("M1"); g.AddNode("M2");
        var e1 = g.AddEdge("M1", "M2", "feeds", R(("weight", 1.0)));
        var e2 = g.AddEdge("M1", "M2", "feeds", R(("weight", 2.0)));
        var e3 = g.AddEdge("M1", "M2", "monitors");
        Assert.NotEqual(e1.Key, e2.Key);
        Assert.Equal(3, g.EdgesBetween("M1", "M2").Count);
        Assert.Equal(2, g.EdgesBetween("M1", "M2", "feeds").Count);
        Assert.True(g.RemoveEdge((string)e1["id"]));
        Assert.Equal(2, g.EdgesBetween("M1", "M2").Count);

        ctx = Reopen(ctx);
        g = ctx.Datasets.GetGraph("plant");
        Assert.Equal(2, g.EdgeCount);
        Assert.Equal(new[] { "M2" }, g.Neighbors("M1", EdgeDirection.Out));
        Assert.Equal("monitors", g.GetEdge((string)e3["id"])["type"]);
        Assert.Equal(2.0, g.GetEdge((string)e2["id"])["weight"]);
    }

    [Fact]
    public void Removing_A_Node_Removes_Its_Edges_Atomically()
    {
        var ctx = Open();
        var g = ctx.Datasets.CreateGraph("g");
        g.AddNodes(new[] { ((object)"a", (IDictionary<string, object>)null), ("b", null), ("c", null) });
        g.AddEdge("a", "b"); g.AddEdge("c", "a"); g.AddEdge("b", "c");
        DataChangeSet seen = null;
        using var sub = ctx.Changes.Subscribe(cs => seen = cs);
        Assert.True(g.RemoveNode("a"));
        Assert.Equal(1, g.EdgeCount);
        Assert.Equal(3, seen.Changes.Count); // node + two edges, one change set
        Assert.Throws<ConstraintViolationException>(() => g.AddEdge("a", "b"));
    }

    // ── Constraints (5.3) ─────────────────────────────────────────

    [Fact]
    public void Constraints_Are_Enforced_And_A_Failed_Batch_Changes_Nothing()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("m", Machines());
        t.Insert(R(("machine_id", "M1"), ("serial", "S1")));

        Assert.Throws<ConstraintViolationException>(() => t.Insert(R(("machine_id", "M2"), ("serial", "S1")))); // unique
        Assert.Throws<ConstraintViolationException>(() => t.Insert(R(("machine_id", "M3"), ("status", null)))); // not null
        Assert.Throws<ConstraintViolationException>(() => t.Insert(R(("machine_id", "M4"), ("temperature", "hot")))); // type
        Assert.Throws<ConstraintViolationException>(() => t.Insert(R(("machine_id", "M5"), ("color", "red")))); // unknown field

        // Batch: the third record is invalid, so none are added (12.2-03).
        Assert.Throws<ConstraintViolationException>(() => t.InsertMany(new[]
        {
            R(("machine_id", "X1")), R(("machine_id", "X2")), R(("machine_id", "X1"))
        }));
        Assert.Equal(1, t.Count);
        Assert.Equal(1, t.Version);
    }

    // ── Transactions (12.2) ────────────────────────────────────────

    [Fact]
    public void Multi_Dataset_Transaction_Commits_Atomically()
    {
        var ctx = Open();
        var orders = ctx.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("total", DataType.Decimal).Build());
        var items = ctx.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.Int32).Add("order", DataType.Int32).Build());
        using (var tx = ctx.BeginTransaction())
        {
            orders.Insert(R(("id", 1), ("total", 9.99m)));
            items.Insert(R(("id", 10), ("order", 1)));
            Assert.Equal(1, orders.Count); // read your own writes
            tx.Commit();
        }
        ctx = Reopen(ctx);
        Assert.Equal(1, ctx.Datasets.GetTable("orders").Count);
        Assert.Equal(1, ctx.Datasets.GetTable("items").Count);
    }

    [Fact]
    public void Rolled_Back_Transaction_Leaves_No_Trace()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var tx = ctx.BeginTransaction();
        t.Insert(R(("id", 1)));
        tx.Rollback();
        Assert.Equal(0, t.Count);
        Assert.Equal(0, t.Version);
        ctx = Reopen(ctx);
        Assert.Equal(0, ctx.Datasets.GetTable("t").Count);
    }

    [Fact]
    public async Task Uncommitted_Changes_Are_Invisible_To_Other_Flows()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        int seenOutside = -1;
        var changeSets = new List<DataChangeSet>();
        using var sub = ctx.Changes.Subscribe(changeSets.Add);
        using (var tx = ctx.BeginTransaction())
        {
            t.Insert(R(("id", 1)));
            // A different logical flow (no ambient transaction) sees committed data only.
            RunOnOtherFlow(() => seenOutside = t.Count);
            await Task.Yield();
            Assert.Empty(changeSets);
            tx.Commit();
        }
        Assert.Equal(0, seenOutside);
        Assert.Single(changeSets);
        Assert.Equal(1, t.Count);
    }

    [Fact]
    public void Concurrent_Commit_To_The_Same_Dataset_Is_Detected()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("v", DataType.Int32).Build());
        t.Insert(R(("id", 1), ("v", 0)));

        var tx = ctx.BeginTransaction();
        t.Patch(1, R(("v", 1)));
        // Another flow commits meanwhile.
        RunOnOtherFlow(() => t.Patch(1, R(("v", 2))));
        var ex = Assert.Throws<DataConflictException>(() => tx.Commit());
        Assert.Equal(1, ex.ExpectedVersion);
        Assert.Equal(2, ex.ActualVersion);
        Assert.Equal(2, t.Find(1)["v"]);
    }

    [Fact]
    public void Snapshot_Is_Stable_While_Others_Write()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.InsertMany(Enumerable.Range(0, 100).Select(i => (IDictionary<string, object>)R(("id", i))));
        var snap = t.Snapshot();
        int n = 0;
        foreach (var r in snap.Records)
        {
            if (n++ == 10) t.InsertMany(Enumerable.Range(100, 50).Select(i => (IDictionary<string, object>)R(("id", i))));
        }
        Assert.Equal(100, n);
        Assert.Equal(100, snap.Count);
        Assert.Equal(150, t.Count);
        Assert.Equal(1, snap.Version);
    }

    // ── Change sets (10-02, 10-03) ─────────────────────────────────

    [Fact]
    public void Change_Sets_Carry_Versions_Times_Source_And_Records()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("m", Machines());
        var sets = new List<DataChangeSet>();
        using var sub = ctx.Changes.Subscribe(sets.Add, "m");
        var eventTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        t.Insert(R(("machine_id", "M1")), new WriteOptions { Source = "sensor-gw", EventTime = eventTime });
        t.Upsert(R(("machine_id", "M1"), ("temperature", 30.0)));
        t.Patch("M1", R(("temperature", 31.0)));
        t.Delete("M1");
        t.Replace(new[] { R(("machine_id", "M9")) });
        t.AlterSchema(t.Schema.ToBuilder().Add("note", DataType.String).Build());

        Assert.Equal(new[] { ChangeOperation.Append, ChangeOperation.Upsert, ChangeOperation.Patch, ChangeOperation.Delete, ChangeOperation.Replace, ChangeOperation.SchemaChange },
            sets.Select(s => s.Operation));
        Assert.Equal(Enumerable.Range(0, 6).Select(i => (long)i), sets.Select(s => s.BaseVersion));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (long)i), sets.Select(s => s.NewVersion));
        Assert.Equal("sensor-gw", sets[0].Source);
        Assert.Equal(eventTime, sets[0].EventTime);
        Assert.True(sets[0].ReceivedAt > eventTime);
        Assert.True(sets[0].Changes.Single().IsInsert);
        Assert.Equal(new[] { "temperature" }, sets[2].Changes.Single().ChangedFields());
        Assert.True(sets[3].Changes.Single().IsDelete);
        Assert.NotNull(sets[5].Schema);
        Assert.Equal(2, sets[5].Schema.Version);
    }

    [Fact]
    public void Schema_Change_Migrates_Records_And_Rejects_Lossy_Changes()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("n", DataType.Int32).Build());
        t.Insert(R(("id", 1), ("n", 5)));
        var widened = Schema.Builder().Key("id", DataType.Int32).Add("n", DataType.Int64)
            .Add(new Field("flag", DataType.Bool, nullable: false).WithDefault(false)).Build();
        var changes = t.AlterSchema(widened);
        Assert.Contains(changes, c => c.Impact == SchemaChangeImpact.RequiresMigration);
        Assert.Equal(5L, t.Find(1)["n"]);
        Assert.Equal(false, t.Find(1)["flag"]);

        var narrowed = Schema.Builder().Key("id", DataType.Int32).Add("n", DataType.Int32).Add("flag", DataType.Bool).Build();
        Assert.Throws<ConstraintViolationException>(() => t.AlterSchema(narrowed));
        Assert.Equal(DataType.Int64, t.Schema["n"].Type);

        ctx = Reopen(ctx);
        Assert.Equal(5L, ctx.Datasets.GetTable("t").Find(1)["n"]);
        Assert.Equal(2, ctx.Datasets.GetTable("t").Schema.Version);
    }

    // ── Regression tests from the P1 review ───────────────────────

    [Fact]
    public void Adding_An_Indexed_And_A_Unique_Field_Migrates_Records()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.InsertMany(new[] { R(("id", 1)), R(("id", 2)) });
        t.AlterSchema(t.Schema.ToBuilder().Add(new Field("tag", DataType.String).AsIndexed()).Add(new Field("code", DataType.String).AsUnique()).Build());
        Assert.Equal(2, t.Version);
        t.Patch(1, R(("tag", "x"), ("code", "c1")));
        Assert.Single(t.FindBy("tag", "x"));
        Assert.Throws<ConstraintViolationException>(() => t.Patch(2, R(("code", "c1"))));
        ctx = Reopen(ctx);
        t = ctx.Datasets.GetTable("t");
        Assert.Equal(3, t.Version);
        Assert.Equal("x", t.Find(1)["tag"]);
        Assert.Null(t.Find(2)["tag"]);
    }

    [Fact]
    public void A_Failed_Schema_Change_Inside_A_Transaction_Changes_Nothing()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("a", DataType.String).Build());
        t.Insert(R(("id", 1), ("a", "x")));
        using (var tx = ctx.BeginTransaction())
        {
            Assert.Throws<ConstraintViolationException>(() =>
                t.AlterSchema(t.Schema.ToBuilder().Add(new Field("b", DataType.String, nullable: false)).Build()));
            t.Patch(1, R(("a", "y")));
            tx.Commit();
        }
        Assert.False(t.Schema.Contains("b"));
        ctx = Reopen(ctx);
        t = ctx.Datasets.GetTable("t");
        Assert.False(t.Schema.Contains("b"));
        Assert.Equal("y", t.Find(1)["a"]);
        Assert.Equal(1, t.Schema.Version);
    }

    [Fact]
    public void The_Primary_Key_Cannot_Be_Changed_By_A_Schema_Change()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("code", DataType.String, nullable: false).Build());
        t.Insert(R(("id", 1), ("code", "A")));
        var rekeyed = Schema.Builder().Add("id", DataType.Int32, false).Key("code", DataType.String).Build();
        Assert.Throws<ConstraintViolationException>(() => t.AlterSchema(rekeyed));
        Assert.Equal(1, t.Count);
    }

    [Fact]
    public void Generated_Edge_Ids_And_Row_Keys_Are_Never_Reused_After_Reopen()
    {
        var ctx = Open();
        var g = ctx.Datasets.CreateGraph("g");
        g.AddNode("a"); g.AddNode("b");
        var e1 = (string)g.AddEdge("a", "b")["id"];
        var e2 = (string)g.AddEdge("a", "b")["id"];
        g.RemoveEdge(e2);
        var log = ctx.Datasets.CreateTable("log", Schema.Builder().Add("m", DataType.String).Build());
        log.Insert(R(("m", "1")));
        var last = log.Insert(R(("m", "2")));
        log.Delete(last.Key);

        ctx = Reopen(ctx);
        g = ctx.Datasets.GetGraph("g");
        var e3 = (string)g.AddEdge("a", "b")["id"];
        Assert.NotEqual(e1, e3);
        Assert.NotEqual(e2, e3); // a deleted id is not handed out again
        var again = ctx.Datasets.GetTable("log").Insert(R(("m", "3")));
        Assert.True(again.Key.CompareTo(last.Key) > 0);
    }

    [Fact]
    public void Writes_Made_By_Subscribers_During_A_Commit_Are_Kept()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var audit = ctx.Datasets.CreateTable("audit", Schema.Builder().Add("note", DataType.String).Build());
        using var sub = ctx.Changes.Subscribe(cs => audit.Insert(R(("note", cs.ToString()))), "t");
        t.Insert(R(("id", 1)));
        using (var tx = ctx.BeginTransaction())
        {
            t.Insert(R(("id", 2)));
            tx.Commit();
        }
        Assert.Equal(2, audit.Count);
        ctx = Reopen(ctx);
        Assert.Equal(2, ctx.Datasets.GetTable("audit").Count);
    }

    [Fact]
    public void Keys_And_Field_Names_That_Differ_Only_In_Case_Stay_Distinct()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.String).Add("Name", DataType.String).Add("name", DataType.String).Build());
        t.Insert(R(("id", "A"), ("Name", "upper"), ("name", "lower")));
        t.Insert(R(("id", "a"), ("Name", "U2"), ("name", "l2")));
        ctx = Reopen(ctx);
        t = ctx.Datasets.GetTable("t");
        Assert.Equal(2, t.Count);
        Assert.Equal("upper", t.Find("A")["Name"]);
        Assert.Equal("lower", t.Find("A")["name"]);
        Assert.Equal("l2", t.Find("a")["name"]);
    }

    [Fact]
    public void A_Lost_Update_Is_Detected()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("acct", Schema.Builder().Key("id", DataType.Int32).Add("bal", DataType.Int32).Build());
        t.Insert(R(("id", 1), ("bal", 100)));
        var tx = ctx.BeginTransaction();
        int read = (int)t.Find(1)["bal"];
        RunOnOtherFlow(() => t.Patch(1, R(("bal", 50))));
        t.Patch(1, R(("bal", read + 10)));
        Assert.Throws<DataConflictException>(() => tx.Commit());
        Assert.Equal(50, t.Find(1)["bal"]);
    }

    [Fact]
    public void Concurrent_Single_Writes_Do_Not_Conflict()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var threads = Enumerable.Range(0, 4).Select(w => new Thread(() =>
        {
            for (int i = 0; i < 200; i++)
                try { t.Insert(R(("id", w * 1000 + i))); } catch (Exception ex) { errors.Add(ex); }
        })).ToList();
        threads.ForEach(x => x.Start());
        threads.ForEach(x => x.Join());
        Assert.Empty(errors);
        Assert.Equal(800, t.Count);
        Assert.Equal(800, t.Version);
    }

    [Fact]
    public void Change_Sets_Arrive_In_Commit_Order_Under_Concurrency()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var versions = new List<long>();
        using var sub = ctx.Changes.Subscribe(cs => { lock (versions) versions.Add(cs.NewVersion); });
        var threads = Enumerable.Range(0, 4).Select(w => new Thread(() =>
        {
            for (int i = 0; i < 100; i++) t.Insert(R(("id", w * 1000 + i)));
        })).ToList();
        threads.ForEach(x => x.Start());
        threads.ForEach(x => x.Join());
        Assert.Equal(Enumerable.Range(1, 400).Select(i => (long)i), versions);
    }

    [Fact]
    public void Catalog_Reflects_Schema_Changes()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.AlterSchema(t.Schema.ToBuilder().Add(new Field("temp", DataType.Float64).WithSemanticType("temperature")).Build());
        Assert.Single(ctx.Catalog.Search(new CatalogQuery { SemanticType = "temperature" }));
    }

    [Fact]
    public void Empty_Binary_And_Unpaired_Surrogates_Are_Handled_The_Same_By_Every_Provider()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("b", DataType.Binary).Add("s", DataType.String).Build());
        t.Insert(R(("id", 1), ("b", new byte[0])));
        Assert.Throws<ConstraintViolationException>(() => t.Insert(R(("id", 2), ("s", "bad\uD800"))));
        ctx = Reopen(ctx);
        var b = ctx.Datasets.GetTable("t").Find(1)["b"];
        Assert.NotNull(b);
        Assert.Empty((byte[])b);
    }

    // ── Regression tests from the P1 re-review ────────────────────

    [Fact]
    public void A_Subscriber_That_Waits_For_Another_Thread_Writing_Does_Not_Deadlock()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var audit = ctx.Datasets.CreateTable("audit", Schema.Builder().Add("n", DataType.String).Build());
        using var sub = ctx.Changes.Subscribe(cs =>
        {
            var worker = Task.Run(() => audit.Insert(R(("n", "x"))));
            Assert.True(worker.Wait(TimeSpan.FromSeconds(10)), "deadlock: the writer waited for this callback");
        }, "t");
        t.Insert(R(("id", 1)));
        Assert.Equal(1, audit.Count);
    }

    [Fact]
    public void User_Callbacks_Do_Not_Run_Under_The_Commit_Lock()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var other = ctx.Datasets.CreateTable("other", Schema.Builder().Key("id", DataType.Int32).Build());
        t.InsertMany(new[] { R(("id", 1)), R(("id", 2)) });
        other.Insert(R(("id", 1)));
        int removed = t.DeleteWhere(r =>
        {
            var read = Task.Run(() => other.Find(1));   // another thread reads while the predicate runs
            Assert.True(read.Wait(TimeSpan.FromSeconds(10)), "deadlock: the predicate ran under the commit lock");
            return (int)r["id"] == 2;
        });
        Assert.Equal(1, removed);
        Assert.Equal(1, t.Count);
    }

    [Fact]
    public void Long_Keys_Behave_The_Same_In_Every_Provider()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.String).Build());
        string ascii = new string('k', 600);
        string cjk = new string('数', 300);
        t.Insert(R(("id", ascii)));
        t.Insert(R(("id", cjk)));
        ctx = Reopen(ctx);
        Assert.NotNull(ctx.Datasets.GetTable("t").Find(ascii));
        Assert.NotNull(ctx.Datasets.GetTable("t").Find(cjk));
    }
}

public sealed class InMemoryStorageContractTests : StorageContractTests
{
    private readonly InMemoryStore _store = new();
    protected override IStorageProvider NewProvider() => new InMemoryStorageProvider(_store);

    [Fact]
    public void Failed_Storage_Commit_Leaves_Memory_Unchanged()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.Insert(new Dictionary<string, object> { ["id"] = 1 });
        var sets = new List<DataChangeSet>();
        using var sub = ctx.Changes.Subscribe(sets.Add);
        _store.FailNextCommit = true;
        Assert.Throws<StorageException>(() => t.Insert(new Dictionary<string, object> { ["id"] = 2 }));
        Assert.Equal(1, t.Count);
        Assert.Equal(1, t.Version);
        Assert.Empty(sets);
        t.Insert(new Dictionary<string, object> { ["id"] = 2 }); // usable afterwards
        Assert.Equal(2, t.Count);
    }
}

public sealed class LiteDbStorageContractTests : StorageContractTests
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "dc-contract-" + Guid.NewGuid().ToString("N") + ".db");
    protected override IStorageProvider NewProvider() => new LiteDbStorageProvider(_path);

    public override void Dispose()
    {
        base.Dispose();
        try { File.Delete(_path); File.Delete(_path.Replace(".db", "-log.db")); } catch (IOException) { }
    }
}

/// <summary>CHECKLIST 12.1-02: the file-based provider passes the same contract.</summary>
public sealed class FileStorageContractTests : StorageContractTests
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-files-" + Guid.NewGuid().ToString("N"));
    private readonly AroAro.DataCore.ManagedFileSystem _fs;

    public FileStorageContractTests() { _fs = new AroAro.DataCore.ManagedFileSystem(_dir); }

    protected override IStorageProvider NewProvider() => new FileStorageProvider(_fs, "store");

    [Fact]
    public void Files_Are_Plain_Readable_And_Old_Generations_Are_Removed()
    {
        var ctx = Open();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("s", DataType.String).Build());
        t.Insert(new Dictionary<string, object> { ["id"] = 1, ["s"] = "tab\there" });
        t.Insert(new Dictionary<string, object> { ["id"] = 2, ["s"] = "x" });
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "store"), "catalog.*.json"));
        var data = Directory.GetFiles(Path.Combine(_dir, "store", "data"), "*.tsv", SearchOption.AllDirectories);
        Assert.Single(data);                                         // earlier generation cleaned up
        Assert.Contains("\"tab\\there\"", File.ReadAllText(data[0]));
        ctx = Reopen(ctx);
        Assert.Equal("tab\there", ctx.Datasets.GetTable("t").Find(1)["s"]);
    }

    public override void Dispose()
    {
        base.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
