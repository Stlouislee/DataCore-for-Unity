using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Tooling;

/// <summary>
/// CHECKLIST 10F-01: <c>ContentValidator</c> — locations, budgets, formats, connections, secrets, sensitive
/// fields and schema compatibility, each with a case that is reported and one that is not.
/// </summary>
public class ContentValidatorTests
{
    private const string Token = "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij0123";   // a GitHub-style token (fake)
    private const string Password = "hunter2-very-secret";

    /// <summary>A project (default mount) with <c>Assets/…</c> sources and a shipped folder mounted as <c>shipped:</c>.</summary>
    private static (MountedFileSystem Fs, InMemoryFileSystem Project, InMemoryFileSystem Shipped) Files()
    {
        var project = new InMemoryFileSystem();
        var shipped = new InMemoryFileSystem();
        project.Write("Assets/Data/cities.csv", Encoding.UTF8.GetBytes("id,name\n1,Oslo\n2,Lima\n"));
        shipped.Write("cities.csv", Encoding.UTF8.GetBytes("id,name\n1,Oslo\n"));
        var fs = new MountedFileSystem(project).Mount("shipped", shipped, readOnly: true);
        return (fs, project, shipped);
    }

    private static IReadOnlyList<PlatformIssue> Check(ContentSet set, IFileSystem fs, PlatformCapabilities target = null, ContentValidationOptions o = null)
        => ContentValidator.Validate(set, fs, target ?? PlatformValidator.Desktop, o);

    private static IEnumerable<PlatformIssue> Of(IEnumerable<PlatformIssue> issues, string kind, PlatformIssueSeverity? severity = null)
        => issues.Where(i => i.Kind == kind && (severity == null || i.Severity == severity));

    private static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in files)
                using (var w = new StreamWriter(zip.CreateEntry(path).Open())) w.Write(text);
        return ms.ToArray();
    }

    private const string ProjectManifest = "{\"format\":\"dcproject\",\"format_version\":2,\"name\":\"p\"}";

    // ── content lists ──────────────────────────────────────────

    [Fact]
    public void Content_Lists_Round_Trip_As_Json()
    {
        var set = new ContentSet { ContentVersion = "2026.12" };
        set.Items.Add(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv", ContentKinds.Data) { Dataset = "cities", Format = "csv", Platforms = new[] { "android" } });
        set.Add("shipped:/defs.json");
        var back = ContentSet.Parse(set.ToString());
        Assert.Equal("2026.12", back.ContentVersion);
        Assert.Equal(2, back.Items.Count);
        var a = back.Items[0];
        Assert.Equal(("shipped:/cities.csv", "Assets/Data/cities.csv", "data", "cities", "csv"), (a.Location, a.Source, a.Kind, a.Dataset, a.Format));
        Assert.Equal(new[] { "android" }, a.Platforms);
        Assert.True(a.AppliesTo("android"));
        Assert.False(a.AppliesTo("webgl"));
        Assert.Null(back.Items[1].Source);
        Assert.Throws<FormatException>(() => ContentSet.Parse("{\"format\":\"other\"}"));
    }

    [Fact]
    public void Items_For_Other_Platforms_Are_Not_Checked()
    {
        var (fs, _, _) = Files();
        var set = new ContentSet(new[] { new ContentItem("Assets/Data/cities.csv") { Platforms = new[] { "webgl" } } });
        Assert.Empty(Check(set, fs, PlatformValidator.Mobile));
        Assert.NotEmpty(Of(Check(set, fs, PlatformValidator.WebGL), "location", PlatformIssueSeverity.Error));
    }

    // ── location ───────────────────────────────────────────────

    [Fact]
    public void Location_Shipped_Content_That_Is_There_Passes()
    {
        var (fs, _, _) = Files();
        var set = new ContentSet().Add("shipped:/cities.csv").Add("shipped:/copied.csv", "Assets/Data/cities.csv");
        foreach (var t in new[] { PlatformValidator.Desktop, PlatformValidator.Mobile, PlatformValidator.Ios, PlatformValidator.WebGL })
            Assert.Empty(Of(Check(set, fs, t), "location"));
    }

    [Fact]
    public void Location_Assets_Paths_Persistent_Copies_Missing_Files_And_Escapes_Are_Errors()
    {
        var (fs, _, _) = Files();
        var issues = Check(new ContentSet()
            .Add("Assets/Data/cities.csv")                                  // project path: not in a player
            .Add("persistent:/cities.csv", "Assets/Data/cities.csv")         // shipped into persistent: empty on a fresh install
            .Add("shipped:/nothing.csv")                                    // not there
            .Add("shipped:/../secret.csv"), fs, PlatformValidator.Mobile);  // leaves the mount
        var errors = Of(issues, "location", PlatformIssueSeverity.Error).Select(i => i.Name).ToList();
        Assert.Contains("Assets/Data/cities.csv", errors);
        Assert.Contains("persistent:/cities.csv", errors);
        Assert.Contains("shipped:/nothing.csv", errors);
        Assert.Contains("shipped:/../secret.csv", errors);
        Assert.Contains(issues, i => i.Name == "Assets/Data/cities.csv" && i.Remedy.Contains("shipped:/"));
    }

    [Fact]
    public void Folders_Stand_For_Each_File_In_Them()
    {
        var (fs, project, _) = Files();
        project.Write("Assets/Data/tables/a.csv", Encoding.UTF8.GetBytes("id\n1\n"));
        project.Write("Assets/Data/tables/sub/b.txt", Encoding.UTF8.GetBytes("use " + Token));
        var issues = Check(new ContentSet().Add("shipped:/tables", "Assets/Data/tables"), fs);
        Assert.Empty(Of(issues, "location"));
        Assert.Single(Of(issues, "secret"), i => i.Name == "shipped:/tables/sub/b.txt");
        Assert.Single(Of(Check(new ContentSet().Add("shipped:/none", "Assets/Data/none"), fs), "location", PlatformIssueSeverity.Error));
    }

    [Fact]
    public void Location_Runtime_Data_In_Persistent_Needs_A_File_System()
    {
        var (fs, _, _) = Files();
        var set = new ContentSet().Add("persistent:/saves/state.json");
        Assert.Empty(Check(set, fs, PlatformValidator.Mobile));
        Assert.Single(Of(Check(set, fs, PlatformValidator.WebGL), "location", PlatformIssueSeverity.Error));
    }

    [Fact]
    public void Location_Urls_Need_The_Protocol_On_The_Target()
    {
        var noHttp = new PlatformCapabilities("kiosk", true, true, false, false, false);
        var set = new ContentSet().Add("https://example.org/cities.csv");
        Assert.Empty(Check(set, null, PlatformValidator.WebGL));
        Assert.Single(Of(Check(set, null, noHttp), "location", PlatformIssueSeverity.Error));
    }

    // ── budget ─────────────────────────────────────────────────

    [Fact]
    public void Budget_Overruns_Are_Reported_And_Content_Within_Budget_Is_Not()
    {
        var (fs, _, shipped) = Files();
        shipped.Write("big.bin", new byte[5000]);
        var set = new ContentSet().Add("shipped:/cities.csv").Add("shipped:/big.bin");
        var tight = new ContentValidationOptions { Budget = new ContentBudget { MaxFileBytes = 1000, MaxTotalBytes = 2000 } };
        var issues = Of(Check(set, fs, PlatformValidator.Mobile, tight), "budget").ToList();
        Assert.Contains(issues, i => i.Name == "shipped:/big.bin" && i.Message.Contains("per-file"));
        Assert.Contains(issues, i => i.Name == "content" && i.Message.Contains("budget"));
        Assert.All(issues, i => Assert.Equal(PlatformIssueSeverity.Warning, i.Severity));
        var roomy = new ContentValidationOptions { Budget = new ContentBudget { MaxFileBytes = 10000, MaxTotalBytes = 20000 } };
        Assert.Empty(Of(Check(set, fs, PlatformValidator.Mobile, roomy), "budget"));
        Assert.Empty(Of(Check(set, fs, PlatformValidator.Mobile), "budget"));       // the Android defaults are far bigger

        var strict = new ContentValidationOptions { Budget = new ContentBudget { MaxTotalBytes = 10, Severity = PlatformIssueSeverity.Error } };
        Assert.Single(Of(Check(set, fs, PlatformValidator.Mobile, strict), "budget", PlatformIssueSeverity.Error));
    }

    [Fact]
    public void Budget_Defaults_Per_Target_And_WebGL_Memory()
    {
        Assert.Equal(150L << 20, ContentBudget.For(PlatformValidator.Mobile).MaxTotalBytes);
        Assert.Equal(64L << 20, ContentBudget.For(PlatformValidator.Mobile).MaxInMemoryBytes);
        Assert.Equal(0, ContentBudget.For(PlatformValidator.Desktop).MaxTotalBytes);
        var m = new ContentManifest("v", new[] { new ContentEntry { Path = "a.parquet", Bytes = 3000, Sha256 = new string('0', 64) } });
        var budget = new ContentBudget { MaxInMemoryBytes = 1000 };
        Assert.Single(ContentValidator.CheckBudget(m, PlatformValidator.WebGL, budget), i => i.Severity == PlatformIssueSeverity.Warning);
        Assert.Single(ContentValidator.CheckBudget(m, PlatformValidator.Mobile, budget), i => i.Severity == PlatformIssueSeverity.Info);   // copied to the cache
        Assert.Empty(ContentValidator.CheckBudget(m, PlatformValidator.WebGL, new ContentBudget { MaxInMemoryBytes = 5000 }));
    }

    // ── format ─────────────────────────────────────────────────

    [Fact]
    public void Format_Readable_Files_Pass()
    {
        var (fs, project, _) = Files();
        project.Write("Assets/Data/defs.json", Encoding.UTF8.GetBytes(new DataDefinitions().ToJson().ToJson()));
        var set = new ContentSet().Add("shipped:/cities.csv").Add("shipped:/defs.json", "Assets/Data/defs.json");
        Assert.Equal(ContentKinds.Definitions, ContentValidator.KindOf("Assets/Data/defs.json", fs));
        Assert.Equal(ContentKinds.Data, ContentValidator.KindOf("x.parquet"));
        Assert.Equal(ContentKinds.Pack, ContentValidator.KindOf("x.dcpack"));
        Assert.Empty(Of(Check(set, fs), "format"));
    }

    [Fact]
    public void Format_Unreadable_Files_Are_Errors()
    {
        var (fs, _, shipped) = Files();
        shipped.Write("broken.parquet", Encoding.UTF8.GetBytes("not parquet at all"));
        shipped.Write("table.xyz", Encoding.UTF8.GetBytes("1,2"));
        shipped.Write("defs.json", Encoding.UTF8.GetBytes("{\"format\":\"datacore-definitions\",\"tables\":{\"t\":42}}"));
        shipped.Write("world.dcpack", Encoding.UTF8.GetBytes("PK? no"));
        var set = new ContentSet().Add("shipped:/broken.parquet").Add("shipped:/table.xyz", kind: ContentKinds.Data).Add("shipped:/defs.json").Add("shipped:/world.dcpack");
        var names = Of(Check(set, fs), "format", PlatformIssueSeverity.Error).Select(i => i.Name).ToList();
        Assert.Equal(new[] { "shipped:/broken.parquet", "shipped:/table.xyz", "shipped:/defs.json", "shipped:/world.dcpack" }, names);
    }

    // ── connections ────────────────────────────────────────────

    private static DataDefinitions Connection(string connector, params (string Key, string Value)[] options)
    {
        var d = new DataDefinitions();
        var c = new ConnectionDefinition { Connector = connector };
        foreach (var (k, v) in options) c.Options[k] = v;
        d.Connections["src"] = c;
        return d;
    }

    [Fact]
    public void Connection_Available_On_The_Target_Passes()
    {
        Assert.Empty(ContentValidator.Validate(Connection("file", ("root", "shipped:/data")), PlatformValidator.WebGL));
        Assert.Empty(ContentValidator.Validate(Connection("http", ("url", "https://example.org/a.json")), PlatformValidator.WebGL));
        Assert.Empty(ContentValidator.Validate(Connection("messages", ("url", "wss://broker/mqtt")), PlatformValidator.WebGL));
        Assert.Empty(ContentValidator.Validate(Connection("file", ("root", "data")), PlatformValidator.Mobile));
    }

    [Fact]
    public void Connection_Unavailable_On_The_Target_Is_An_Error()
    {
        Assert.Single(Of(ContentValidator.Validate(Connection("file", ("root", "data")), PlatformValidator.WebGL), "connection", PlatformIssueSeverity.Error));
        Assert.Single(Of(ContentValidator.Validate(Connection("messages", ("url", "mqtt://broker:1883")), PlatformValidator.WebGL), "connection", PlatformIssueSeverity.Error));
        var sql = ContentValidator.Validate(Connection("sql"), PlatformValidator.WebGL);
        Assert.Contains(sql, i => i.Kind == "connection" && i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("raw-sockets"));
        Assert.Single(Of(ContentValidator.Validate(Connection("nope"), PlatformValidator.Desktop), "connection", PlatformIssueSeverity.Error));
        var fallback = Connection("http", ("url", "https://x/a.json"));
        fallback.Connections["src"].Fallback = "snapshots/a.parquet";
        Assert.Single(Of(ContentValidator.Validate(fallback, PlatformValidator.WebGL), "connection", PlatformIssueSeverity.Error));
        fallback.Connections["src"].Fallback = "shipped:/snapshots/a.parquet";
        Assert.Empty(ContentValidator.Validate(fallback, PlatformValidator.WebGL));
    }

    [Fact]
    public void Credential_Keys_Without_A_Secret_Are_Reported_When_A_Store_Is_Given()
    {
        var d = Connection("http", ("url", "https://x/a.json"));
        d.Connections["src"].CredentialKey = "api";
        var store = new InMemoryCredentialStore();
        Assert.Single(Of(ContentValidator.Validate(d, PlatformValidator.Desktop, new ContentValidationOptions { Credentials = store }), "credential"));
        store.Set("api", "x");
        Assert.Empty(ContentValidator.Validate(d, PlatformValidator.Desktop, new ContentValidationOptions { Credentials = store }));
        Assert.Empty(ContentValidator.Validate(d, PlatformValidator.Desktop));                 // no store: not checked
    }

    private sealed class InMemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _s = new Dictionary<string, string>();
        public bool TryGet(string key, out string secret) => _s.TryGetValue(key, out secret);
        public void Set(string key, string secret) => _s[key] = secret;
        public bool Remove(string key) => _s.Remove(key);
    }

    // ── secrets ────────────────────────────────────────────────

    [Fact]
    public void Secrets_In_Definitions_Are_Errors_And_Never_Shown()
    {
        var d = Connection("http", ("url", "https://bob:" + Password + "@example.org/a.json?api_key=" + Password), ("password", Password), ("auth", Token));
        var issues = ContentValidator.ScanSecrets(d);
        Assert.Contains(issues, i => i.Message.Contains("'password'"));
        Assert.Contains(issues, i => i.Message.Contains("URL user info"));
        Assert.Contains(issues, i => i.Message.Contains("api_key"));
        Assert.Contains(issues, i => i.Message.Contains("looks like a GitHub token ("));
        Assert.All(issues, i => Assert.Equal(("secret", PlatformIssueSeverity.Error), (i.Kind, i.Severity)));
        Assert.All(issues, i => Assert.DoesNotContain(Password, i.ToString()));
        Assert.All(issues, i => Assert.DoesNotContain(Token, i.ToString()));
        Assert.All(issues, i => Assert.DoesNotContain(Token.Substring(0, 10), i.ToString()));
    }

    [Fact]
    public void Definitions_Without_Secrets_Pass_The_Scan()
    {
        var d = Connection("http", ("url", "https://example.org/a.json?page=1"), ("credential", "api"), ("id_field", "id"));
        d.Connections["src"].CredentialKey = "api";
        Assert.Empty(ContentValidator.ScanSecrets(d));
    }

    [Fact]
    public void Secrets_In_Shipped_Files_Are_Errors_With_The_Line_But_Not_The_Value()
    {
        var (fs, _, shipped) = Files();
        shipped.Write("notes.txt", Encoding.UTF8.GetBytes("hello\nuse " + Token + " here\n"));
        shipped.Write("users.csv", Encoding.UTF8.GetBytes("id,api_token\n1," + Password + "\n"));
        shipped.Write("config.json", Encoding.UTF8.GetBytes("{\n  \"db\": \"Server=x;Password=" + Password + ";\",\n  \"client_secret\": \"" + Password + "\"\n}"));
        var issues = Check(new ContentSet().Add("shipped:/notes.txt").Add("shipped:/users.csv").Add("shipped:/config.json"), fs);
        var secrets = Of(issues, "secret", PlatformIssueSeverity.Error).ToList();
        Assert.Contains(secrets, i => i.Name == "shipped:/notes.txt" && i.Message.Contains("line 2 has a GitHub token ("));
        Assert.Contains(secrets, i => i.Name == "shipped:/users.csv" && i.Message.Contains("api_token"));
        Assert.Contains(secrets, i => i.Name == "shipped:/config.json" && i.Message.Contains("member 'Password'"));
        Assert.Contains(secrets, i => i.Name == "shipped:/config.json" && i.Message.Contains("client_secret"));
        Assert.All(issues, i => Assert.DoesNotContain(Password, i.ToString()));
        Assert.All(issues, i => Assert.DoesNotContain(Token, i.ToString()));
    }

    [Fact]
    public void Ordinary_Data_Is_Not_Taken_For_A_Secret()
    {
        var (fs, _, shipped) = Files();
        shipped.Write("keys.csv", Encoding.UTF8.GetBytes("key,token_count,name\n1,3,a\n"));
        shipped.Write("config.json", Encoding.UTF8.GetBytes("{\"key\":\"id\",\"credential_key\":\"api\",\"url\":\"https://example.org/x\"}"));
        Assert.Empty(Of(Check(new ContentSet().Add("shipped:/keys.csv").Add("shipped:/config.json").Add("shipped:/cities.csv"), fs), "secret"));
    }

    [Fact]
    public void Secrets_In_Packed_Projects_Are_Found()
    {
        var (fs, _, shipped) = Files();
        shipped.Write("bad.dcpack", Zip(("manifest.json", ProjectManifest),
            ("sources/sources.json", "[{\"name\":\"api\",\"connector\":\"http\",\"options\":{\"url\":\"https://x/a\",\"token\":\"" + Password + "\"}}]")));
        shipped.Write("good.dcpack", Zip(("manifest.json", ProjectManifest),
            ("sources/sources.json", "[{\"name\":\"api\",\"connector\":\"http\",\"options\":{\"url\":\"https://x/a\"},\"credential_key\":\"api\"}]")));
        var bad = Check(new ContentSet().Add("shipped:/bad.dcpack"), fs);
        Assert.Contains(bad, i => i.Kind == "secret" && i.Name.Contains("bad.dcpack") && i.Message.Contains("'token'"));
        Assert.All(bad, i => Assert.DoesNotContain(Password, i.ToString()));
        Assert.Empty(Check(new ContentSet().Add("shipped:/good.dcpack"), fs));
    }

    [Fact]
    public void A_Real_Pack_Saved_From_A_Context_Passes()
    {
        using var ctx = DataContext.Create();
        ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Build())
            .Insert(new Dictionary<string, object> { ["id"] = 1, ["name"] = "a" });
        var (fs, _, shipped) = Files();
        shipped.Write("world.dcpack", ProjectExchange.Pack(ctx, "world", new ProjectSaveOptions { Deterministic = true }));
        var issues = Check(new ContentSet().Add("shipped:/world.dcpack"), fs, PlatformValidator.WebGL);
        Assert.True(issues.Count == 0, string.Join("; ", issues));
    }

    // ── sensitive fields ───────────────────────────────────────

    private static DataDefinitions People(bool sensitive)
    {
        var email = new Field("email", DataType.String);
        var d = new DataDefinitions();
        d.Tables["people"] = Schema.Builder().Key("id", DataType.Int64).Add(sensitive ? email.WithRole(FieldRoles.Sensitive) : email).Build();
        return d;
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Sensitive_Field_Values_Shipped_In_The_Clear_Are_Warnings(bool sensitive, int expected)
    {
        var (fs, project, shipped) = Files();
        project.Write("Assets/defs.json", Encoding.UTF8.GetBytes(People(sensitive).ToJson().ToJson()));
        shipped.Write("people.csv", Encoding.UTF8.GetBytes("id,email\n1,a@example.org\n"));
        var set = new ContentSet().Add("shipped:/defs.json", "Assets/defs.json");
        set.Items.Add(new ContentItem("shipped:/people.csv") { Dataset = "people" });
        var issues = Of(Check(set, fs), "sensitive").ToList();
        Assert.Equal(expected, issues.Count);
        Assert.All(issues, i => Assert.Equal(PlatformIssueSeverity.Warning, i.Severity));
        Assert.All(issues, i => Assert.DoesNotContain("a@example.org", i.ToString()));
    }

    [Fact]
    public void Sensitive_Fields_In_Packed_Projects_Are_Warnings()
    {
        using var ctx = DataContext.Create();
        ctx.Datasets.CreateTable("people", People(true).Tables["people"]).Insert(new Dictionary<string, object> { ["id"] = 1L, ["email"] = "a@example.org" });
        using var plain = DataContext.Create();
        plain.Datasets.CreateTable("people", People(false).Tables["people"]).Insert(new Dictionary<string, object> { ["id"] = 1L, ["email"] = "a@example.org" });
        var (fs, _, shipped) = Files();
        shipped.Write("people.dcpack", ProjectExchange.Pack(ctx, "p"));
        shipped.Write("plain.dcpack", ProjectExchange.Pack(plain, "p"));
        var all = Check(new ContentSet().Add("shipped:/people.dcpack"), fs);
        Assert.True(Of(all, "sensitive").Count() == 1, string.Join("; ", all));
        Assert.Empty(Of(Check(new ContentSet().Add("shipped:/plain.dcpack"), fs), "sensitive"));
    }

    [Fact]
    public void Internal_Datasets_Are_Not_The_Apps_Content()
    {
        using var ctx = DataContext.Create();
        using (InternalDatasets.Allow())
            ctx.Datasets.CreateTable("_datacore_seed", People(true).Tables["people"]).Insert(new Dictionary<string, object> { ["id"] = 1L, ["email"] = "a@example.org" });
        var (fs, _, shipped) = Files();
        shipped.Write("seeded.dcpack", ProjectExchange.Pack(ctx, "p", new ProjectSaveOptions { IncludeInternal = true }));
        Assert.Empty(Of(Check(new ContentSet().Add("shipped:/seeded.dcpack"), fs), "sensitive"));

        var published = new DataDefinitions();
        published.Tables["_datacore_seed"] = People(false).Tables["people"];
        Assert.Empty(ContentValidator.CheckSchemas(published, new DataDefinitions()));

        var set = new ContentSet();
        set.Items.Add(new ContentItem("shipped:/cities.csv") { Dataset = "_datacore_seed" });
        Assert.Single(Of(Check(set, fs), "schema", PlatformIssueSeverity.Error));
    }

    // ── schema compatibility ───────────────────────────────────

    [Fact]
    public void Schemas_That_Upgrade_The_Released_Ones_Pass()
    {
        var published = People(false);
        var current = People(false);
        current.Tables["people"] = Schema.Builder().Key("id", DataType.Int64).Add("email", DataType.String).Add("nick", DataType.String).Build();   // new nullable field
        var issues = ContentValidator.CheckSchemas(published, current);
        Assert.DoesNotContain(issues, i => i.Severity != PlatformIssueSeverity.Info);
        Assert.Contains(issues, i => i.Remedy.Contains("add nick"));
        Assert.Empty(ContentValidator.CheckSchemas(published, People(false)));
    }

    [Fact]
    public void Schemas_That_Lose_Or_Cannot_Fill_Released_Data_Are_Reported_With_The_Migration()
    {
        var published = People(false);
        var current = new DataDefinitions();
        current.Tables["people"] = Schema.Builder().Key("id", DataType.String).Add("age", DataType.Int32, nullable: false).Build();
        var issues = ContentValidator.Validate(current, PlatformValidator.Desktop, new ContentValidationOptions { Published = published });
        Assert.Contains(issues, i => i.Kind == "schema" && i.Severity == PlatformIssueSeverity.Warning && i.Message.Contains("'email' was removed"));
        Assert.Contains(issues, i => i.Kind == "schema" && i.Severity == PlatformIssueSeverity.Warning && i.Message.Contains("'id' changes type"));
        Assert.Contains(issues, i => i.Kind == "schema" && i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("'age'"));
        Assert.All(issues.Where(i => i.Kind == "schema"), i => Assert.Contains("migration:", i.Remedy ?? "migration:"));
        Assert.Contains(issues, i => i.Remedy != null && i.Remedy.Contains("drop email") && i.Remedy.Contains("convert id"));
        var dropped = ContentValidator.CheckSchemas(published, new DataDefinitions());
        Assert.Single(dropped, i => i.Message.Contains("no longer declared"));
    }

    [Fact]
    public void Data_Files_Are_Checked_Against_The_Declared_Schema()
    {
        var (fs, project, shipped) = Files();
        var d = new DataDefinitions();
        d.Tables["cities"] = Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Add("pop", DataType.Int64, nullable: false).Build();
        project.Write("Assets/defs.json", Encoding.UTF8.GetBytes(d.ToJson().ToJson()));
        shipped.Write("good.csv", Encoding.UTF8.GetBytes("id,name,pop\n1,Oslo,700000\n"));
        var good = new ContentSet().Add("shipped:/defs.json", "Assets/defs.json");
        good.Items.Add(new ContentItem("shipped:/good.csv") { Dataset = "cities" });
        Assert.Empty(Check(good, fs));
        var bad = new ContentSet().Add("shipped:/defs.json", "Assets/defs.json");
        bad.Items.Add(new ContentItem("shipped:/cities.csv") { Dataset = "cities" });
        Assert.Single(Of(Check(bad, fs), "schema", PlatformIssueSeverity.Error), i => i.Message.Contains("'pop'"));
    }

    // ── manifests ──────────────────────────────────────────────

    [Fact]
    public void Manifests_Check_Shipped_Files_For_Changes_Formats_And_Secrets()
    {
        var shipped = new InMemoryFileSystem();
        shipped.Write("DataCore/cities.csv", Encoding.UTF8.GetBytes("id,name\n1,Oslo\n"));
        shipped.Write("DataCore/defs.json", Encoding.UTF8.GetBytes(new DataDefinitions().ToJson().ToJson()));
        var m = ContentManifest.Build(shipped, "DataCore", "v1");
        Assert.Empty(ContentValidator.Validate(m, shipped, "DataCore", PlatformValidator.Mobile));

        shipped.Write("DataCore/cities.csv", Encoding.UTF8.GetBytes("id,name\n1," + Token + "\n"));
        var issues = ContentValidator.Validate(m, shipped, "DataCore", PlatformValidator.Mobile);
        Assert.Contains(issues, i => i.Kind == "location" && i.Name == "cities.csv" && i.Message.Contains("manifest"));
        Assert.Contains(issues, i => i.Kind == "secret" && i.Name == "cities.csv");
        Assert.All(issues, i => Assert.DoesNotContain(Token, i.ToString()));
    }

    [Fact]
    public void The_Platform_Validator_Is_Unchanged_For_Contexts()
    {
        using var ctx = DataContext.Create();
        Assert.DoesNotContain(PlatformValidator.Validate(ctx, PlatformValidator.Desktop), i => i.Severity == PlatformIssueSeverity.Error);
    }
}
