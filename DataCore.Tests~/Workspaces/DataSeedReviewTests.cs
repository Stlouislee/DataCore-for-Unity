using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Model;
using AroAro.DataCore.Security;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>
/// Regressions from the review of P10 C (probes P1–P10): a seed never silently removes or brings back the user's data (D4),
/// and a blocked seed writes nothing.
/// </summary>
public class DataSeedReviewTests
{
    private static Schema S1() => Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Build();
    private static Dictionary<string, object> City(string id, string name, long? pop) => new() { ["id"] = id, ["name"] = name, ["pop"] = pop };
    private static Dictionary<string, object> Row(params (string, object)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    private static byte[] Pack(Action<DataContext> build, bool deterministic = true)
    {
        using var ctx = DataContext.Create();
        build(ctx);
        return ProjectExchange.Pack(ctx, "world", new ProjectSaveOptions { Deterministic = deterministic });
    }

    private static byte[] V(long aklPop, params (string id, string name, long pop)[] extra) => Pack(c =>
    {
        var t = c.Datasets.CreateTable("cities", S1());
        t.InsertMany(new[] { City("akl", "Auckland", aklPop), City("wlg", "Wellington", 210_000), City("chc", "Christchurch", 380_000) });
        foreach (var e in extra) t.Insert(City(e.id, e.name, e.pop));
    });

    private static SeedOptions UM(ConflictPolicy? policy = null)
        => policy == null ? new SeedOptions { Policy = SeedPolicy.UpgradeMerge } : new SeedOptions { Policy = SeedPolicy.UpgradeMerge, Merge = new MergeOptions { Policy = policy.Value } };

    private static DataTable Cities(DataContext c) => c.Datasets.GetTable("cities");

    // ── 1: schema changes are a three-way merge ────────────────

    [Fact]
    public async Task P1_A_Field_The_User_Added_Survives_UpgradeMerge()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"), UM());
        Cities(app).AlterSchema(Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Add("notes", DataType.String).Build());
        Cities(app).Patch("wlg", Row(("notes", "my note")));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2), "world"), UM());
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Empty(r.Migrations);
        Assert.Empty(r.Conflicts);
        Assert.Equal("my note", Cities(app).Find("wlg")["notes"]);
        Assert.Equal(2L, Cities(app).Find("akl")["pop"]);

        // Without a copy of the previous seed (only its recorded schema) the user's field is kept too.
        using var bare = DataContext.Create();
        await DataSeed.ApplyAsync(bare, ContentSource.Archive(V(1), "world"), new SeedOptions { KeepBaseline = false });
        Cities(bare).AlterSchema(Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Add("notes", DataType.String).Build());
        Cities(bare).Patch("wlg", Row(("notes", "mine")));
        await DataSeed.ApplyAsync(bare, ContentSource.Archive(V(2), "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge, KeepBaseline = false });
        Assert.Equal("mine", Cities(bare).Find("wlg")["notes"]);
    }

    private static readonly Schema WithArea = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Add("area", DataType.Float64).Build();
    private static readonly Schema NoPop = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("area", DataType.Float64).Build();

    [Fact]
    public async Task P1_A_Field_The_Seed_Removed_Goes_Only_If_The_User_Has_No_Data_In_It()
    {
        var v1 = Pack(c => c.Datasets.CreateTable("cities", WithArea).Insert(Row(("id", "akl"), ("name", "Auckland"), ("pop", 1L), ("area", 1.0))));
        var v2 = Pack(c => c.Datasets.CreateTable("cities", NoPop).Insert(Row(("id", "akl"), ("name", "Auckland"), ("area", 1.0))));

        using var untouched = DataContext.Create();
        await DataSeed.ApplyAsync(untouched, ContentSource.Archive(v1, "world"));
        var r = await DataSeed.ApplyAsync(untouched, ContentSource.Archive(v2, "world"), UM());
        Assert.False(Cities(untouched).Schema.Contains("pop"));
        Assert.Contains(Assert.Single(r.Migrations).Changes, c => c.Field == "pop");
        Assert.Contains("'pop' removed by the seed", r.Datasets.Single().Note);

        using var edited = DataContext.Create();
        await DataSeed.ApplyAsync(edited, ContentSource.Archive(v1, "world"));
        Cities(edited).Patch("akl", Row(("pop", 1_700_000L)));                  // the user has data in 'pop'
        var kept = await DataSeed.ApplyAsync(edited, ContentSource.Archive(v2, "world"), UM());
        Assert.Equal(SeedStatus.Applied, kept.Status);
        Assert.Equal(("pop", ConflictKind.Dataset), (Assert.Single(kept.Conflicts).Field, kept.Conflicts[0].Kind));
        Assert.Equal(1_700_000L, Cities(edited).Find("akl")["pop"]);

        using var dropped = DataContext.Create();                                 // the seed wins when asked to
        await DataSeed.ApplyAsync(dropped, ContentSource.Archive(v1, "world"));
        Cities(dropped).Patch("akl", Row(("pop", 1_700_000L)));
        await DataSeed.ApplyAsync(dropped, ContentSource.Archive(v2, "world"), UM(ConflictPolicy.PreferSource));
        Assert.False(Cities(dropped).Schema.Contains("pop"));
    }

    [Fact]
    public async Task P1_A_Type_Changed_On_Both_Sides_Is_A_Conflict_And_A_Field_The_User_Dropped_Is_Not_Added_Back()
    {
        var s1 = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int32).Add("area", DataType.Float64).Build();
        var v1 = Pack(c => c.Datasets.CreateTable("cities", s1).Insert(Row(("id", "akl"), ("name", "Auckland"), ("pop", 1), ("area", 1.0))));
        var v2Schema = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.String).Add("area", DataType.Float64).Build();
        var v2 = Pack(c => c.Datasets.CreateTable("cities", v2Schema).Insert(Row(("id", "akl"), ("name", "Auckland"), ("pop", "2"), ("area", 2.0))));
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"));
        Cities(app).AlterSchema(Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Build());   // user: pop int32 → int64, area dropped
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"), UM());
        Assert.Equal(SeedStatus.Applied, r.Status);
        var c = Assert.Single(r.Conflicts);
        Assert.Equal(("pop", true), (c.Field, c.Resolved));
        Assert.Equal(DataType.Int64, Cities(app).Schema["pop"].Type);   // the user's type
        Assert.False(Cities(app).Schema.Contains("area"));                // not added back
    }

    // ── 2: all or nothing; unique clashes by policy ────────────

    private static readonly Schema Coded1 = Schema.Builder().Key("id", DataType.String).Add("pop", DataType.Int64).Add(new Field("code", DataType.String).AsUnique()).Build();
    private static readonly Schema Coded2 = Schema.Builder().Key("id", DataType.String).Add("pop", DataType.Int64).Add(new Field("code", DataType.String).AsUnique()).Add("area", DataType.Float64).Build();

    private static async Task<DataContext> CodedApp()
    {
        var v1 = Pack(c => c.Datasets.CreateTable("cities", Coded1).Insert(Row(("id", "a"), ("pop", 1L), ("code", "A"))));
        var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"));
        Cities(app).Insert(Row(("id", "u"), ("pop", 42L), ("code", "X")));   // the user's row
        return app;
    }

    private static readonly byte[] CodedV2 = Pack(c => c.Datasets.CreateTable("cities", Coded2).InsertMany(new[]
    {
        Row(("id", "a"), ("pop", 1L), ("code", "A"), ("area", 1.0)), Row(("id", "b"), ("pop", 2L), ("code", "X"), ("area", 2.0))
    }));

    [Fact]
    public async Task P5_A_Unique_Clash_With_A_User_Row_Is_Settled_For_The_User_By_Default()
    {
        using var app = await CodedApp();
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(CodedV2, "world"), UM());
        Assert.Equal(SeedStatus.Applied, r.Status);
        var c = Assert.Single(r.Conflicts);
        Assert.Equal((ConflictKind.Constraint, "code", true), (c.Kind, c.Field, c.Resolved));
        Assert.True(Cities(app).Schema.Contains("area"));
        Assert.Equal(42L, Cities(app).Find("u")["pop"]);
        Assert.Null(Cities(app).Find("b"));                  // the seed's row is skipped, not the user's
        Assert.Equal(1.0, Cities(app).Find("a")["area"]);

        using var seedWins = await CodedApp();
        await DataSeed.ApplyAsync(seedWins, ContentSource.Archive(CodedV2, "world"), UM(ConflictPolicy.PreferSource));
        Assert.Equal("X", Cities(seedWins).Find("b")["code"]);
        Assert.Null(Cities(seedWins).Find("u"));
    }

    [Fact]
    public async Task P5_A_Blocked_Seed_Commits_No_Schema_Change()
    {
        using var app = await CodedApp();
        long version = Cities(app).Version;
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(CodedV2, "world"), UM(ConflictPolicy.Fail));
        Assert.Equal(SeedStatus.Blocked, r.Status);
        Assert.False(Cities(app).Schema.Contains("area"));
        Assert.Equal(version, Cities(app).Version);
        var again = await DataSeed.ApplyAsync(app, ContentSource.Archive(CodedV2, "world"), UM(ConflictPolicy.Fail));   // the next start: same answer
        Assert.Equal(SeedStatus.Blocked, again.Status);
        Assert.False(Cities(app).Schema.Contains("area"));
    }

    [Fact]
    public async Task P5b_A_Blocked_Seed_Keeps_A_Field_It_Would_Remove()
    {
        using var app = await CodedApp();
        var s2 = Schema.Builder().Key("id", DataType.String).Add(new Field("code", DataType.String).AsUnique()).Build();
        var v2 = Pack(c => c.Datasets.CreateTable("cities", s2).InsertMany(new[] { Row(("id", "a"), ("code", "A")), Row(("id", "b"), ("code", "X")) }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"), UM(ConflictPolicy.Fail));
        Assert.Equal(SeedStatus.Blocked, r.Status);
        Assert.True(Cities(app).Schema.Contains("pop"));
        Assert.Equal(42L, Cities(app).Find("u")["pop"]);
    }

    private sealed class DenyWriteOn : IPolicyProvider
    {
        private readonly string _ds;
        public DenyWriteOn(string ds) { _ds = ds; }
        public AccessDecision Authorize(AccessRequest r) => (r.Action == DataAction.Write || r.Action == DataAction.Drop || r.Action == DataAction.Create) && r.Resource == _ds ? AccessDecision.Deny("no") : AccessDecision.Allow;
    }

    [Fact]
    public async Task P6_A_Refused_Write_Leaves_The_Schema_As_It_Was()
    {
        var s1 = Schema.Builder().Key("id", DataType.String).Add("pop", DataType.Int64).Build();
        var v1 = Pack(c => c.Datasets.CreateTable("cities", s1).Insert(Row(("id", "a"), ("pop", 1L))));
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"), UM());
        app.Security.AddPolicy(new DenyWriteOn("cities"));
        var s2 = Schema.Builder().Key("id", DataType.String).Add("area", DataType.Float64).Build();
        var v2 = Pack(c => c.Datasets.CreateTable("cities", s2).Insert(Row(("id", "a"), ("area", 1.0))));
        await Assert.ThrowsAsync<AccessDeniedException>(() => DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"), UM()));
        Assert.True(Cities(app).Schema.Contains("pop"));
        Assert.False(Cities(app).Schema.Contains("area"));
        Assert.Equal(1, DataSeed.Recorded(app, "world").Applications);
    }

    // ── 3: rows the user deleted stay deleted ──────────────────

    [Fact]
    public async Task P2_Without_A_Baseline_A_Row_The_User_Deleted_Is_Not_Brought_Back()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"), new SeedOptions { KeepBaseline = false });
        Assert.DoesNotContain(app.Datasets.Names, n => n.StartsWith(DataSeed.RecordDataset + "/", StringComparison.Ordinal));
        Cities(app).Delete("chc");
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2, ("nsn", "Nelson", 1)), "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge, KeepBaseline = false });
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Null(Cities(app).Find("chc"));
        Assert.NotNull(Cities(app).Find("nsn"));                 // never delivered before: a new row
        Assert.Equal(1, r.Datasets.Single().KeptDeleted);
        Assert.Contains(r.Conflicts, c => c.Kind == ConflictKind.DeleteModify && c.Resolved);
    }

    [Fact]
    public async Task P2_The_Baseline_Is_Updated_In_Place_Not_Dropped_And_Recreated()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"));
        var id = app.Datasets[DataSeed.BaselineDataset("world", "cities")].Id;
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2), "world"), UM());
        var baseline = app.Datasets.GetTable(DataSeed.BaselineDataset("world", "cities"));
        Assert.Equal(id, baseline.Id);
        Assert.Equal(2L, baseline.Find("akl")["pop"]);
    }

    [Fact]
    public async Task P4_A_Sequence_Of_Seeds_Keeps_Every_User_Change()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"), UM());
        Cities(app).Patch("wlg", Row(("name", "WLG-user")));
        Cities(app).Patch("akl", Row(("name", null)));
        Cities(app).Delete("chc");
        Cities(app).Insert(City("usr", "Mine", 5));
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2, ("usr", "SeedUsr", 9)), "world"), UM());
        Cities(app).Patch("akl", Row(("pop", 77L)));
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(3, ("usr", "SeedUsr", 9), ("nsn", "Nelson", 1)), "world"), UM());
        var t = Cities(app);
        Assert.Equal("WLG-user", t.Find("wlg")["name"]);
        Assert.Null(t.Find("akl")["name"]);
        Assert.Equal(77L, t.Find("akl")["pop"]);
        Assert.Null(t.Find("chc"));
        Assert.Equal("Mine", t.Find("usr")["name"]);
        Assert.NotNull(t.Find("nsn"));
    }

    // ── 4, 5: datasets the user dropped stay dropped ───────────

    [Fact]
    public async Task P3_IfMissing_Does_Not_Recreate_A_Dataset_The_User_Dropped_But_Replace_And_Force_Do()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"));
        app.Datasets.Drop("cities");
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2), "world"));
        Assert.Equal(SeedAction.Skipped, r.Datasets.Single().Action);
        Assert.False(app.Datasets.Contains("cities"));
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2), "world"), new SeedOptions { Force = true });
        Assert.True(app.Datasets.Contains("cities"));
        app.Datasets.Drop("cities");
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(3), "world"), new SeedOptions { Policy = SeedPolicy.Replace });
        Assert.Equal(3L, Cities(app).Find("akl")["pop"]);
    }

    [Fact]
    public async Task P3_A_Pack_Saved_Again_From_The_Same_Data_Has_The_Same_Fingerprint()
    {
        // Two CI runs: different contexts (so different dataset ids) and save times, the same data.
        void Build(DataContext c) => c.Datasets.CreateTable("cities", S1()).Insert(City("akl", "Auckland", 1));
        var a = Pack(Build, deterministic: false);
        await Task.Delay(20);
        var b = Pack(Build, deterministic: false);
        Assert.NotEqual(a, b);   // the manifest's save time differs
        Assert.Equal(ContentSource.Archive(a, "w").GetFingerprint(), ContentSource.Archive(b, "w").GetFingerprint());
        var other = Pack(c => c.Datasets.CreateTable("cities", S1()).Insert(City("akl", "Auckland", 2)), deterministic: false);
        Assert.NotEqual(ContentSource.Archive(a, "w").GetFingerprint(), ContentSource.Archive(other, "w").GetFingerprint());

        var fs = new InMemoryFileSystem();
        using (var c = DataContext.Create()) { Build(c); DataProject.Save(c, "p1.dcproject", fileSystem: fs); }
        await Task.Delay(20);
        using (var c = DataContext.Create()) { Build(c); DataProject.Save(c, "p2.dcproject", fileSystem: fs); }
        Assert.Equal(ContentSource.Project(fs, "p1.dcproject").GetFingerprint(), ContentSource.Project(fs, "p2.dcproject").GetFingerprint());
    }

    [Fact]
    public async Task P8_A_Definitions_Seed_Does_Not_Recreate_A_Table_The_User_Dropped()
    {
        using var app = DataContext.Create();
        var d1 = new DataDefinitions(); d1.Tables["notes"] = Schema.Builder().Key("id", DataType.Int64).Add("text", DataType.String).Build();
        await DataSeed.ApplyAsync(app, ContentSource.Definitions(d1.ToJson().ToJson(), "defs"), UM());
        app.Datasets.Drop("notes");
        var d2 = new DataDefinitions(); d2.Tables["notes"] = d1.Tables["notes"]; d2.Tables["more"] = Schema.Builder().Key("id", DataType.Int64).Build();
        var r = await DataSeed.ApplyAsync(app, ContentSource.Definitions(d2.ToJson().ToJson(), "defs"), UM());
        Assert.False(app.Datasets.Contains("notes"));
        Assert.True(app.Datasets.Contains("more"));
        Assert.Equal(SeedAction.Skipped, r.Datasets.Single(d => d.Dataset == "notes").Action);
    }

    // ── 6: internal datasets stay internal ─────────────────────

    [Fact]
    public async Task P9_Internal_Datasets_Are_Not_Saved_Packed_Listed_Or_Writable()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"));
        Assert.Contains(app.Datasets.Names, DatasetNames.IsInternal);

        var pack = ProjectExchange.Pack(app, "x", new ProjectSaveOptions { Deterministic = true });
        using (var back = ProjectExchange.Unpack(pack, new DataContextOptions(), out _))
        {
            Assert.Equal(new[] { "cities" }, back.Datasets.Names.ToArray());
        }
        var fs = new InMemoryFileSystem();
        DataProject.Save(app, "out.dcproject", fileSystem: fs);
        using (var opened = DataProject.Open("out.dcproject", fs))
            Assert.DoesNotContain(opened.Datasets.Names, DatasetNames.IsInternal);
        using (var all = ProjectExchange.Unpack(ProjectExchange.Pack(app, "x", new ProjectSaveOptions { IncludeInternal = true }), new DataContextOptions(), out _))
            Assert.Contains(all.Datasets.Names, DatasetNames.IsInternal);

        Assert.DoesNotContain(app.Catalog.Search(new CatalogQuery()), e => DatasetNames.IsInternal(e.Name));
        var tools = new AgentToolbox(app);
        Assert.DoesNotContain(tools.Invoke("list_datasets").Items, d => DatasetNames.IsInternal(d["name"].AsString()));
        Assert.ThrowsAny<Exception>(() => tools.Invoke("insert_rows", AroAro.DataCore.Serialization.JsonNode.Parse("{\"dataset\":\"_datacore_seed\",\"rows\":[{\"source\":\"x\"}]}")));

        var record = app.Datasets.GetTable(DataSeed.RecordDataset);
        Assert.Throws<AccessDeniedException>(() => record.Delete("world"));
        Assert.Throws<AccessDeniedException>(() => app.Datasets.Drop(DataSeed.BaselineDataset("world", "cities")));
        Assert.Throws<AccessDeniedException>(() => app.Datasets.CreateTable("_datacore_mine", S1()));
        Assert.NotNull(DataSeed.Recorded(app, "world"));
    }

    // ── 7: source names ────────────────────────────────────────

    [Fact]
    public async Task P7_Source_Names_Cannot_Contain_A_Slash_And_Sources_Keep_Their_Own_Baselines()
    {
        Assert.Throws<ArgumentException>(() => ContentSource.Archive(V(1), "world/nz"));
        Assert.Throws<ArgumentException>(() => ContentSource.Archive(V(1), "world").Named("a\\b"));
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"));
        var towns = Pack(c => c.Datasets.CreateTable("towns", S1()).Insert(City("x", "X", 1)));
        await DataSeed.ApplyAsync(app, ContentSource.Archive(towns, "world-nz"));
        await DataSeed.ApplyAsync(app, ContentSource.Archive(V(2), "world"), UM());
        Assert.True(app.Datasets.Contains(DataSeed.BaselineDataset("world-nz", "towns")));
        Assert.True(app.Datasets.Contains(DataSeed.BaselineDataset("world", "cities")));
    }

    // ── 8: keyless tables ──────────────────────────────────────

    [Fact]
    public async Task P10_UpgradeMerge_Blocks_On_A_Keyless_Table_Whose_Rows_Collide()
    {
        var s = Schema.Builder().Add("name", DataType.String).Build();
        byte[] K(params string[] n) => Pack(c => c.Datasets.CreateTable("tags", s).InsertMany(n.Select(x => Row(("name", (object)x)))));
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(K("a", "b"), "k"), UM());
        app.Datasets.GetTable("tags").Insert(Row(("name", "mine")));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(K("a", "b", "c"), "k"), UM());
        Assert.Equal(SeedStatus.Blocked, r.Status);
        Assert.Contains(r.Problems, p => p.Contains("give the table a key"));
        var names = app.Datasets.GetTable("tags").Records.Select(x => (string)x["name"]).ToList();
        Assert.Equal(new[] { "a", "b", "mine" }, names.OrderBy(x => x).ToArray());
    }

    // ── minor: options are part of "unchanged" ─────────────────

    [Fact]
    public async Task Changing_The_Merge_Options_Applies_The_Same_Content_Again()
    {
        using var app = DataContext.Create();
        var v1 = V(1);
        await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"), UM());
        Assert.Equal(SeedStatus.Unchanged, (await DataSeed.ApplyAsync(app, ContentSource.Archive(V(1), "world"), UM())).Status);   // rebuilt: same fingerprint
        Assert.Equal(SeedStatus.Applied, (await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"), UM(ConflictPolicy.PreferSource))).Status);
        Assert.Equal(SeedStatus.Applied, (await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge, Merge = new MergeOptions { Policy = ConflictPolicy.PreferSource }, KeepBaseline = false })).Status);
    }
}
