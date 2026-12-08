using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST P10 C: 10C-01 (ContentSource, DataSeed IfMissing/Replace, records), 10C-02 (UpgradeMerge), 10C-03 (schema migration between seeds).</summary>
public class DataSeedTests : IDisposable
{
    private readonly List<string> _temp = new();

    public void Dispose()
    {
        foreach (var p in _temp) { try { File.Delete(p); File.Delete(p.Replace(".db", "-log.db")); } catch (IOException) { } }
    }

    private static Schema CitiesV1() => Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Build();

    private static Dictionary<string, object> City(string id, string name, long pop) => new() { ["id"] = id, ["name"] = name, ["pop"] = pop };

    /// <summary>A seed as the CI would build it: a deterministic <c>.dcpack</c>.</summary>
    private static byte[] Pack(Action<DataContext> build)
    {
        using var ctx = DataContext.Create();
        build(ctx);
        return ProjectExchange.Pack(ctx, "world", new ProjectSaveOptions { Deterministic = true });
    }

    private static byte[] SeedV1() => Pack(c => c.Datasets.CreateTable("cities", CitiesV1()).InsertMany(new[]
    {
        City("akl", "Auckland", 1_700_000), City("wlg", "Wellington", 210_000), City("chc", "Christchurch", 380_000)
    }));

    private static DataTable Cities(DataContext c) => c.Datasets.GetTable("cities");

    // ── 10C-01 ─────────────────────────────────────────────────

    [Theory]
    [InlineData("litedb")]
    [InlineData("file")]
    public async Task Restart_With_An_Unchanged_Seed_Writes_Nothing(string storage)
    {
        var disk = new InMemoryFileSystem();
        var db = Path.Combine(Path.GetTempPath(), "dc-seed-" + Guid.NewGuid().ToString("N") + ".db");
        _temp.Add(db);
        IStorageProvider Provider() => storage == "litedb" ? new LiteDbStorageProvider(db) : new FileStorageProvider(disk, "store");
        var seed = SeedV1();

        using (var app = DataContext.Create(new DataContextOptions { Storage = Provider() }))
        {
            var first = await DataSeed.ApplyAsync(app, ContentSource.Archive(seed, "world"));
            Assert.Equal(SeedStatus.Applied, first.Status);
            Assert.Equal(new[] { "cities" }, first.Created);
            Assert.Equal(3, first.Datasets.Single().Inserted);
            Cities(app).Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });   // an edit on the device
        }

        using (var app = DataContext.Create(new DataContextOptions { Storage = Provider() }))   // "restart"
        {
            var versions = app.Datasets.All.ToDictionary(d => d.Name, d => d.Version);
            int audits = app.Security.AuditLog.Count;
            var again = await DataSeed.ApplyAsync(app, ContentSource.Archive(seed, "world"));
            Assert.Equal(SeedStatus.Unchanged, again.Status);
            Assert.Empty(again.Datasets);
            Assert.Equal(versions, app.Datasets.All.ToDictionary(d => d.Name, d => d.Version));   // nothing written, not even the record
            Assert.Equal(audits, app.Security.AuditLog.Count);
            Assert.Equal("Te Whanganui-a-Tara", Cities(app).Find("wlg")["name"]);
            var rec = DataSeed.Recorded(app, "world");
            Assert.Equal(again.Fingerprint, rec.Fingerprint);
            Assert.Equal(SeedPolicy.IfMissing, rec.Policy);
            Assert.Equal(1, rec.Applications);
            Assert.True(app.Datasets.Contains(DataSeed.RecordDataset));
            Assert.DoesNotContain(DataSeed.RecordDataset, DataDefinitions.Capture(app).Tables.Keys);   // internal
        }
    }

    [Fact]
    public async Task IfMissing_Leaves_Existing_Datasets_And_Creates_New_Ones_When_The_Seed_Changes()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));
        Cities(app).Delete("chc");
        var v2 = Pack(c =>
        {
            c.Datasets.CreateTable("cities", CitiesV1()).InsertMany(new[] { City("akl", "Auckland", 1_800_000), City("wlg", "Wellington", 215_000), City("chc", "Christchurch", 390_000) });
            c.Datasets.CreateTable("regions", Schema.Builder().Key("code", DataType.String).Add("name", DataType.String).Build()).Insert(new Dictionary<string, object> { ["code"] = "AUK", ["name"] = "Auckland" });
        });
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"));
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Equal(new[] { "regions" }, r.Created);
        Assert.Equal(new[] { "cities" }, r.Skipped);
        Assert.Equal(2, Cities(app).Count);                  // the user's deletion stands
        Assert.Equal(1_700_000L, Cities(app).Find("akl")["pop"]);
        Assert.Equal(1, app.Datasets.GetTable("regions").Count);
        Assert.Equal(r.Fingerprint, DataSeed.Recorded(app, "world").Fingerprint);
        Assert.NotEqual(r.Fingerprint, r.PreviousFingerprint);
    }

    [Fact]
    public async Task Replace_Overwrites_Edits_And_Reports_Row_Counts()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));
        Cities(app).Patch("akl", new Dictionary<string, object> { ["name"] = "Tāmaki Makaurau" });
        Cities(app).Insert(City("dud", "Dunedin", 130_000));
        var v2 = Pack(c => c.Datasets.CreateTable("cities", CitiesV1()).InsertMany(new[] { City("akl", "Auckland", 1_800_000), City("wlg", "Wellington", 210_000), City("nsn", "Nelson", 55_000) }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"), new SeedOptions { Policy = SeedPolicy.Replace });
        var d = r.Datasets.Single();
        Assert.Equal(SeedAction.Replaced, d.Action);
        Assert.Equal((1, 1, 2), (d.Inserted, d.Updated, d.Deleted));   // nsn in; akl changed; chc and dud out
        Assert.Equal("Auckland", Cities(app).Find("akl")["name"]);
        Assert.Null(Cities(app).Find("dud"));
        Assert.Equal(3, Cities(app).Count);
    }

    [Fact]
    public async Task Every_Kind_Of_Content_From_Any_File_System_Including_Shipped()
    {
        var shipped = new InMemoryFileSystem();
        shipped.Write("data/towns.csv", Encoding.UTF8.GetBytes("id,name,pop\nakl,Auckland,1700000\nwlg,Wellington,210000\n"));
        using (var proj = DataContext.Create())
        {
            proj.Datasets.CreateTable("rivers", Schema.Builder().Key("id", DataType.String).Add("km", DataType.Int64).Build()).Insert(new Dictionary<string, object> { ["id"] = "waikato", ["km"] = 425L });
            proj.Queries.SaveNamed("long_rivers", AroAro.DataCore.Plan.Query.From("rivers").Where("km", AroAro.DataCore.Plan.CompareOp.Greater, 100L).Plan);
            DataProject.Save(proj, "content/world.dcproject", fileSystem: shipped);
        }
        var defs = new DataDefinitions();
        defs.Tables["notes"] = Schema.Builder().Key("id", DataType.Int64).Add("text", DataType.String).Build();
        shipped.Write("content/defs.json", Encoding.UTF8.GetBytes(defs.ToJson().ToJson()));
        shipped.Write("content/world.dcpack", SeedV1());

        var fs = new MountedFileSystem(new InMemoryFileSystem()).Mount("shipped", shipped, readOnly: true);
        using var app = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(PlatformValidator.Desktop, fileSystem: fs) });
        var csv = await DataSeed.ApplyAsync(app, ContentSource.File("shipped:data/towns.csv", "towns", key: new[] { "id" }));
        var pack = await DataSeed.ApplyAsync(app, ContentSource.Archive("shipped:content/world.dcpack"));
        var folder = await DataSeed.ApplyAsync(app, ContentSource.Project(shipped, "content/world.dcproject"));
        var json = await DataSeed.ApplyAsync(app, ContentSource.Detect(shipped, "content/defs.json"));

        Assert.All(new[] { csv, pack, folder, json }, r => Assert.Equal(SeedStatus.Applied, r.Status));
        Assert.Equal(("towns", "world", "world", "defs"), (csv.Source, pack.Source, folder.Source, json.Source));
        Assert.Equal(new[] { "id" }, app.Datasets.GetTable("towns").Schema.PrimaryKey);
        Assert.Equal(2, app.Datasets.GetTable("towns").Count);
        Assert.Equal(3, Cities(app).Count);
        Assert.Equal(1, app.Datasets.GetTable("rivers").Count);
        Assert.True(app.Queries.NamedQueries.ContainsKey("long_rivers"));   // the project's definitions came along
        Assert.Equal(0, app.Datasets.GetTable("notes").Count);
        Assert.Equal(ContentKind.Definitions, ContentSource.Detect(shipped, "content/defs.json").Kind);
        Assert.Equal(ContentKind.Archive, ContentSource.Detect(shipped, "content/world.dcpack").Kind);
        Assert.Equal(ContentKind.Project, ContentSource.Detect(shipped, "content/world.dcproject").Kind);
        Assert.Equal(ContentKind.File, ContentSource.Detect(shipped, "data/towns.csv").Kind);
        // Two sources called "world" (archive and folder): one record, the folder's — name them apart with Named().
        Assert.Equal(folder.Fingerprint, DataSeed.Recorded(app, "world").Fingerprint);
        Assert.Equal(csv.Fingerprint, ContentSource.File("shipped:data/towns.csv", "towns", key: new[] { "id" }).GetFingerprint(app));
    }

    [Fact]
    public async Task Seeding_Never_Connects_Sources_Unless_Asked()
    {
        var defs = new DataDefinitions();
        defs.Connections["feed"] = new ConnectionDefinition { Connector = "http", Mode = AroAro.DataCore.Connectivity.SourceMode.Reference, Dataset = "feed", CredentialKey = "api" };
        defs.Connections["feed"].Options["url"] = "https://example.test/feed.json";
        var net = new DataCore.Tests.Connectivity.FakeNetwork { Handler = _ => throw new InvalidOperationException("seeding must not reach the network") };
        using var app = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(PlatformValidator.Desktop, network: net) });
        var r = await DataSeed.ApplyAsync(app, ContentSource.Definitions(defs.ToJson().ToJson()));
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.True(app.Sources.TryGet("feed", out var src));
        Assert.Equal(AroAro.DataCore.Connectivity.ConnectionState.Disconnected, src.Status.State);
    }

    [Fact]
    public async Task Seeding_Is_An_Audited_Write_And_Keeps_Masked_Values()
    {
        using var app = DataContext.Create();
        var schema = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add(new Field("phone", DataType.String).WithRole(FieldRoles.Sensitive)).Build();
        var t = app.Datasets.CreateTable("people", schema);
        t.Insert(new Dictionary<string, object> { ["id"] = "a", ["name"] = "Ana", ["phone"] = "021 555" });
        app.Security.AddPolicy(new DenySensitive());
        // A seed exported by someone who could not read the phone numbers: they are empty in it.
        var seed = Pack(c => c.Datasets.CreateTable("people", schema).Insert(new Dictionary<string, object> { ["id"] = "a", ["name"] = "Ana M.", ["phone"] = null }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(seed, "people"), new SeedOptions { Policy = SeedPolicy.Replace });
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Equal(1, r.Datasets.Single().MaskedKept);
        Assert.Equal("Ana M.", t.Find("a")["name"]);
        Assert.Equal("021 555", t.Snapshot().Records.Single()["phone"]);   // raw value kept
        Assert.Contains(app.Security.AuditLog, e => e.Kind == "seed" && e.Resource == "people" && e.Allowed);
        Assert.Contains(app.Security.AuditLog, e => e.Action == DataAction.Write && e.Resource == "people");

        using var locked = DataContext.Create();
        locked.Security.AddPolicy(new RolePolicy().Grant("application", DataAction.Read));
        await Assert.ThrowsAsync<AccessDeniedException>(() => DataSeed.ApplyAsync(locked, ContentSource.Archive(SeedV1(), "world")));
        Assert.False(locked.Datasets.Contains("cities"));
    }

    private sealed class DenySensitive : IPolicyProvider
    {
        public AccessDecision Authorize(AccessRequest r) => r.Action == DataAction.ReadSensitive ? AccessDecision.Deny("not for this app") : AccessDecision.Allow;
    }

    // ── 10C-02 ─────────────────────────────────────────────────

    [Fact]
    public async Task UpgradeMerge_Takes_Seed_Fields_And_Keeps_User_Fields_On_The_Same_Record()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));   // first launch: IfMissing (the default)
        Cities(app).Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });   // user: field A
        Cities(app).Insert(City("dud", "Dunedin", 130_000));                                                                 // user: a new row
        // v1.1 fixes Wellington's population (field B), drops Christchurch, adds Nelson.
        var v11 = Pack(c => c.Datasets.CreateTable("cities", CitiesV1()).InsertMany(new[] { City("akl", "Auckland", 1_700_000), City("wlg", "Wellington", 215_000), City("nsn", "Nelson", 55_000) }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v11, "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge, ContentVersion = "1.1" });

        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Empty(r.Conflicts);
        var wlg = Cities(app).Find("wlg");
        Assert.Equal("Te Whanganui-a-Tara", wlg["name"]);   // the user's field
        Assert.Equal(215_000L, wlg["pop"]);                  // the seed's field
        Assert.NotNull(Cities(app).Find("nsn"));
        Assert.Null(Cities(app).Find("chc"));                // removed by the seed, untouched by the user
        Assert.NotNull(Cities(app).Find("dud"));             // the user's row stays
        var d = r.Datasets.Single();
        Assert.Equal(SeedAction.Merged, d.Action);
        Assert.True(d.HadBaseline);
        Assert.Equal((1, 1, 1, 1, 0), (d.Inserted, d.Updated, d.Deleted, d.Kept, d.Conflicted));
        Assert.Equal("1.1", DataSeed.Recorded(app, "world").ContentVersion);

        // The new seed is the next base: the same content again changes nothing.
        var again = await DataSeed.ApplyAsync(app, ContentSource.Archive(v11, "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge, Force = true });
        Assert.Equal(SeedAction.Unchanged, again.Datasets.Single().Action);
        Assert.Equal("Te Whanganui-a-Tara", Cities(app).Find("wlg")["name"]);
    }

    [Theory]
    [InlineData(ConflictPolicy.PreferTarget, "Te Whanganui-a-Tara")]
    [InlineData(ConflictPolicy.PreferSource, "Wellington City")]
    public async Task UpgradeMerge_Settles_The_Same_Field_Changed_On_Both_Sides_By_Policy(ConflictPolicy policy, string expected)
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));
        Cities(app).Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });
        var v11 = Pack(c => c.Datasets.CreateTable("cities", CitiesV1()).InsertMany(new[] { City("akl", "Auckland", 1_700_000), City("wlg", "Wellington City", 215_000), City("chc", "Christchurch", 380_000) }));
        var options = new SeedOptions { Policy = SeedPolicy.UpgradeMerge };
        if (policy != ConflictPolicy.PreferTarget) options.Merge = new MergeOptions { Policy = policy };   // PreferTarget is the default
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v11, "world"), options);

        var c = Assert.Single(r.Conflicts);
        Assert.Equal((ConflictKind.Field, "cities", "name"), (c.Kind, c.Dataset, c.Field));
        Assert.Equal(("Wellington", "Te Whanganui-a-Tara", "Wellington City"), (c.BaseValue, c.TargetValue, c.SourceValue));
        Assert.True(c.Resolved);
        Assert.Equal(expected, Cities(app).Find("wlg")["name"]);
        Assert.Equal(215_000L, Cities(app).Find("wlg")["pop"]);   // the other field merges either way
        Assert.Equal(1, r.Datasets.Single().Conflicted);
        Assert.Equal(policy == ConflictPolicy.PreferTarget ? 1 : 0, r.Datasets.Single().Kept);
    }

    [Fact]
    public async Task UpgradeMerge_With_Policy_Fail_Applies_And_Records_Nothing()
    {
        using var app = DataContext.Create();
        var first = await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));
        Cities(app).Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });
        long version = Cities(app).Version;
        var v11 = Pack(c => c.Datasets.CreateTable("cities", CitiesV1()).InsertMany(new[] { City("akl", "Auckland", 1_750_000), City("wlg", "Wellington City", 210_000), City("chc", "Christchurch", 380_000) }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v11, "world"),
            new SeedOptions { Policy = SeedPolicy.UpgradeMerge, Merge = new MergeOptions { Policy = ConflictPolicy.Fail } });
        Assert.Equal(SeedStatus.Blocked, r.Status);
        Assert.False(Assert.Single(r.Conflicts).Resolved);
        Assert.Contains(r.Problems, p => p.Contains("unresolved"));
        Assert.Equal(version, Cities(app).Version);                          // not even the non-conflicting akl change
        Assert.Equal(first.Fingerprint, DataSeed.Recorded(app, "world").Fingerprint);

        // The installer step for ContentUpdater turns a blocked seed into an exception (the update is not recorded).
        var dir = new InMemoryFileSystem();
        dir.Write("content/1.1/world.dcpack", v11);
        var install = DataSeed.Installer(app, "world.dcpack", new SeedOptions { Policy = SeedPolicy.UpgradeMerge, Merge = new MergeOptions { Policy = ConflictPolicy.Fail } });
        var ex = await Assert.ThrowsAsync<SeedException>(() => install(new InstalledContent { Version = "1.1", Directory = "content/1.1", FileSystem = dir }, default));
        Assert.Equal(SeedStatus.Blocked, ex.Report.Status);
    }

    [Fact]
    public async Task Installer_Seeds_Downloaded_Content_With_Its_Version()
    {
        using var app = DataContext.Create();
        var dir = new InMemoryFileSystem();
        dir.Write("content/2026.12/world.dcpack", SeedV1());
        SeedReport seen = null;
        var install = DataSeed.Installer(app, "world.dcpack", reported: r => seen = r);
        await install(new InstalledContent { Version = "2026.12", Directory = "content/2026.12", FileSystem = dir }, default);
        Assert.Equal(SeedStatus.Applied, seen.Status);
        Assert.Equal("2026.12", DataSeed.Recorded(app, "world").ContentVersion);
        Assert.Equal(3, Cities(app).Count);
    }

    [Fact]
    public async Task UpgradeMerge_Merges_Graph_Nodes_And_Edges_Field_By_Field()
    {
        var nodeSchema = Schema.Builder().Key("id", DataType.String).Add("label", DataType.String).Add("level", DataType.Int64).Build();
        byte[] Graph(long level, bool extraEdge) => Pack(c =>
        {
            var g = c.Datasets.CreateGraph("map", nodeSchema);
            g.AddNode("a", new Dictionary<string, object> { ["label"] = "A", ["level"] = 1L });
            g.AddNode("b", new Dictionary<string, object> { ["label"] = "B", ["level"] = level });
            g.AddEdge("a", "b", "road", new Dictionary<string, object> { ["id"] = "ab" });
            if (extraEdge) g.AddEdge("b", "a", "road", new Dictionary<string, object> { ["id"] = "ba" });
        });
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(Graph(1, false), "map"));
        var map = app.Datasets.GetGraph("map");
        map.PatchNode("b", new Dictionary<string, object> { ["label"] = "Bee" });
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(Graph(2, true), "map"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Empty(r.Conflicts);
        Assert.Equal("Bee", map.GetNode("b")["label"]);
        Assert.Equal(2L, map.GetNode("b")["level"]);
        Assert.Equal(2, map.EdgeCount);
    }

    [Fact]
    public async Task UpgradeMerge_Respects_A_Dataset_The_User_Removed()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));
        app.Datasets.Drop("cities");
        var v11 = Pack(c => c.Datasets.CreateTable("cities", CitiesV1()).Insert(City("akl", "Auckland", 1_800_000)));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v11, "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
        Assert.Equal(SeedAction.Skipped, r.Datasets.Single().Action);
        Assert.Empty(r.Conflicts);
        Assert.Contains("removed on the device", r.Datasets.Single().Note);
        Assert.False(app.Datasets.Contains("cities"));
    }

    [Fact]
    public async Task UpgradeMerge_Without_A_Recorded_Seed_Keeps_The_Users_Values()
    {
        using var app = DataContext.Create();
        Assert.True(DataSeed.Forget(app, "world") == false);
        app.Datasets.CreateTable("cities", CitiesV1()).Insert(City("wlg", "Te Whanganui-a-Tara", 210_000));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
        var d = r.Datasets.Single();
        Assert.False(d.HadBaseline);
        Assert.Equal(2, d.Inserted);
        Assert.Equal(ConflictKind.InsertInsert, Assert.Single(r.Conflicts).Kind);
        Assert.Equal("Te Whanganui-a-Tara", Cities(app).Find("wlg")["name"]);
        Assert.True(DataSeed.Forget(app, "world"));
        Assert.Null(DataSeed.Recorded(app, "world"));
        Assert.DoesNotContain(app.Datasets.Names, n => n.StartsWith(DataSeed.RecordDataset + "/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Baselines_Hold_One_Copy_Per_Dataset_Or_None()
    {
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"));
        Assert.Equal(3, app.Datasets.GetTable(DataSeed.BaselineDataset("world", "cities")).Count);
        var v2 = Pack(c => c.Datasets.CreateTable("towns", CitiesV1()).Insert(City("x", "X", 1)));
        await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"));
        Assert.Equal(new[] { DataSeed.BaselineDataset("world", "towns") }, app.Datasets.Names.Where(n => n.StartsWith(DataSeed.RecordDataset + "/", StringComparison.Ordinal)).ToArray());
        await DataSeed.ApplyAsync(app, ContentSource.Archive(SeedV1(), "world"), new SeedOptions { KeepBaseline = false });
        Assert.DoesNotContain(app.Datasets.Names, n => n.StartsWith(DataSeed.RecordDataset + "/", StringComparison.Ordinal));
    }

    // ── 10C-03 ─────────────────────────────────────────────────

    [Fact]
    public async Task Schema_Changes_Between_Seeds_Are_Migrated_And_Data_Is_Kept()
    {
        var v1Schema = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.String).Build();
        var v1 = Pack(c => c.Datasets.CreateTable("cities", v1Schema).InsertMany(new[]
        {
            new Dictionary<string, object> { ["id"] = "akl", ["name"] = "Auckland", ["pop"] = "1700000" },
            new Dictionary<string, object> { ["id"] = "wlg", ["name"] = "Wellington", ["pop"] = "210000" }
        }));
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(v1, "world"));
        Cities(app).Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });
        Cities(app).Insert(new Dictionary<string, object> { ["id"] = "dud", ["name"] = "Dunedin", ["pop"] = "130000" });

        // v2: pop becomes an integer (converted), area is new, Auckland's area filled in by the seed.
        var v2Schema = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Add("area", DataType.Float64).Build();
        var v2 = Pack(c => c.Datasets.CreateTable("cities", v2Schema).InsertMany(new[]
        {
            new Dictionary<string, object> { ["id"] = "akl", ["name"] = "Auckland", ["pop"] = 1_700_000L, ["area"] = 1086.0 },
            new Dictionary<string, object> { ["id"] = "wlg", ["name"] = "Wellington", ["pop"] = 210_000L, ["area"] = 290.0 }
        }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge });

        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Empty(r.Conflicts);
        var m = Assert.Single(r.Migrations);
        Assert.Equal("cities", m.Dataset);
        Assert.NotNull(m.Migration);
        Assert.Contains(m.Changes, c => c.Field == "pop");
        Assert.Contains(m.Changes, c => c.Field == "area");
        var t = Cities(app);
        Assert.Equal(DataType.Int64, t.Schema["pop"].Type);
        Assert.Equal(DataType.Float64, t.Schema["area"].Type);
        Assert.Equal("Te Whanganui-a-Tara", t.Find("wlg")["name"]);   // the user's edit survives the migration
        Assert.Equal(290.0, t.Find("wlg")["area"]);                    // the new field comes from the seed
        Assert.Equal(1_700_000L, t.Find("akl")["pop"]);                // converted
        Assert.Equal(130_000L, t.Find("dud")["pop"]);                  // the user's row converted too
        Assert.Null(t.Find("dud")["area"]);
        Assert.Equal(2, r.Datasets.Single().Updated);
    }

    [Fact]
    public async Task A_Schema_That_Cannot_Be_Migrated_Blocks_The_Seed()
    {
        var v1Schema = Schema.Builder().Key("id", DataType.String).Add("pop", DataType.String).Build();
        using var app = DataContext.Create();
        await DataSeed.ApplyAsync(app, ContentSource.Archive(Pack(c => c.Datasets.CreateTable("cities", v1Schema).Insert(new Dictionary<string, object> { ["id"] = "a", ["pop"] = "1" })), "world"));
        Cities(app).Insert(new Dictionary<string, object> { ["id"] = "b", ["pop"] = "lots" });   // cannot become an integer
        var v2Schema = Schema.Builder().Key("id", DataType.String).Add("pop", DataType.Int64).Build();
        var v2 = Pack(c => c.Datasets.CreateTable("cities", v2Schema).Insert(new Dictionary<string, object> { ["id"] = "a", ["pop"] = 2L }));
        var r = await DataSeed.ApplyAsync(app, ContentSource.Archive(v2, "world"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
        Assert.Equal(SeedStatus.Blocked, r.Status);
        Assert.Equal(SeedAction.Failed, r.Datasets.Single().Action);
        Assert.Contains(r.Problems, p => p.Contains("migrated"));
        Assert.Equal(DataType.String, Cities(app).Schema["pop"].Type);   // untouched
    }

    [Fact]
    public async Task A_Definitions_Seed_Migrates_The_Schema_And_Keeps_The_Rows()
    {
        using var app = DataContext.Create();
        var d1 = new DataDefinitions(); d1.Tables["notes"] = Schema.Builder().Key("id", DataType.Int64).Add("text", DataType.String).Build();
        await DataSeed.ApplyAsync(app, ContentSource.Definitions(d1.ToJson().ToJson(), "defs"));
        app.Datasets.GetTable("notes").Insert(new Dictionary<string, object> { ["id"] = 1L, ["text"] = "mine" });
        var d2 = new DataDefinitions(); d2.Tables["notes"] = Schema.Builder().Key("id", DataType.Int64).Add("text", DataType.String).Add("done", DataType.Bool).Build();
        var r = await DataSeed.ApplyAsync(app, ContentSource.Definitions(d2.ToJson().ToJson(), "defs"), new SeedOptions { Policy = SeedPolicy.Replace });
        Assert.Equal(SeedStatus.Applied, r.Status);
        Assert.Single(r.Migrations);
        Assert.Equal("mine", app.Datasets.GetTable("notes").Find(1L)["text"]);
        Assert.True(app.Datasets.GetTable("notes").Schema.Contains("done"));
    }
}
