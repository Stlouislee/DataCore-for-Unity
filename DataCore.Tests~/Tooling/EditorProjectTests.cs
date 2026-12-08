using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using DataCore.Tests.Connectivity;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Tooling;

/// <summary>CHECKLIST P10 A (editor and project format): 10A-01, 10A-02, 10A-04, 10A-05, 10A-07 (environment store).</summary>
public class EditorProjectTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-p10a-" + Guid.NewGuid().ToString("N"));
    private readonly ManagedFileSystem _fs;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public EditorProjectTests() { Directory.CreateDirectory(_dir); _fs = new ManagedFileSystem(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // ── 10A-01: one connector registry ─────────────────────────────

    [Fact]
    public void Definitions_With_Messages_And_Arrays_Connections_Apply_Without_A_Factory()
    {
        var defs = new DataDefinitions();
        defs.Connections["plant"] = new ConnectionDefinition { Connector = "messages", Mode = SourceMode.Reference, Dataset = "plant/+/temp" };
        defs.Connections["plant"].Options["endpoint"] = "memory://plant";
        defs.Connections["grid"] = new ConnectionDefinition { Connector = "arrays", Mode = SourceMode.Reference, Dataset = "cells" };
        var json = defs.ToJson().ToJson();

        using var ctx = DataContext.Create();
        var problems = DataDefinitions.Parse(json).Apply(ctx);            // no factory passed: context.Connectors knows them
        Assert.Empty(problems);
        Assert.Equal("messages", ctx.Sources["plant"].Descriptor.Name);
        Assert.Equal("arrays", ctx.Sources["grid"].Descriptor.Name);
    }

    [Fact]
    public void Sql_Needs_Code_Registration_And_Then_Applies_From_The_Context_Registry()
    {
        var dbFile = Path.Combine(_dir, "shop.sqlite");
        var cs = $"Data Source={dbFile}";
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items VALUES (1, 'a'), (2, 'b');";
            cmd.ExecuteNonQuery();
        }
        try
        {
            using var source = DataContext.Create();
            source.Sources.Register("items", new SqlConnector(() => new Microsoft.Data.Sqlite.SqliteConnection(cs)), new SourceOptions { Dataset = "items" });
            var json = DataDefinitions.Capture(source).ToJson().ToJson();
            Assert.Contains("sql:sqlite", json);

            using var plain = DataContext.Create();
            Assert.True(plain.Connectors.Describe("sql").RequiresCodeRegistration);
            var problems = DataDefinitions.Parse(json).Apply(plain);
            Assert.Contains(problems, p => p.Contains("items") && p.Contains("connection factory"));

            using var wired = DataContext.Create();
            wired.Connectors.Register("sql", () => new SqlConnector(() => new Microsoft.Data.Sqlite.SqliteConnection(cs)));
            Assert.Empty(DataDefinitions.Parse(json).Apply(wired));
            Assert.Equal(2, wired.Queries.Execute(Query.From("items").Plan).Count);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
    }

    [Fact]
    public void Apply_Prefers_The_Context_Registry_Over_The_Static_Table()
    {
        using var ctx = DataContext.Create();
        int created = 0;
        ctx.Connectors.Register("file", () => { created++; return new ArrayConnector(); });
        var defs = new DataDefinitions();
        defs.Connections["x"] = new ConnectionDefinition { Connector = "file", Dataset = "x" };
        Assert.Empty(defs.Apply(ctx));
        Assert.Equal(1, created);
    }

    // ── 10A-02: option descriptors match what connectors read ─────

    [Fact]
    public void Every_Registered_Connector_Is_Described_Without_Building_It()
    {
        using var ctx = DataContext.Create();
        foreach (var name in ctx.Connectors.Names)
        {
            var d = ctx.Connectors.Describe(name);
            Assert.NotNull(d);
            Assert.Equal(d.Options.Count, d.Options.Select(o => o.Key).Distinct().Count());
            Assert.All(d.Options, o => Assert.False(string.IsNullOrWhiteSpace(o.Description), name + "." + o.Key));
            Assert.All(d.Options.Where(o => o.Type == OptionTypes.Choice), o => Assert.NotEmpty(o.Choices));
        }
        Assert.Contains(ctx.Connectors.Describe("http").Options, o => o.Key == "url" && o.Required);
        Assert.DoesNotContain(ctx.Connectors.Describe("file").Options, o => o.Key == "path");   // nothing reads 'path'
        Assert.Contains("\"options\"", ctx.Connectors.Describe("file").ToJson().ToJson());
    }

    [Theory]
    [InlineData("file")]
    [InlineData("http")]
    [InlineData("gateway")]
    [InlineData("messages")]
    [InlineData("sql")]
    [InlineData("arrays")]
    public void Described_Option_Keys_Equal_The_Keys_The_Connector_Source_Reads(string connector)
    {
        using var ctx = DataContext.Create();
        var described = ctx.Connectors.Describe(connector).Options.Select(o => o.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var read = KeysRead(connector).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.Equal(read, described);
    }

    /// <summary>The connection-property keys a built-in connector's source code reads (and the transports it passes them to).</summary>
    private static HashSet<string> KeysRead(string connector)
    {
        var core = Path.Combine(RepoRoot(), "Runtime", "Core", "Connectivity");
        string Read(string file) => File.ReadAllText(Path.Combine(core, file));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Options(string text) { foreach (Match m in Regex.Matches(text, "Options\\[\"([A-Za-z_]+)\"\\]")) keys.Add(m.Groups[1].Value); }
        void Lookups(string text) { foreach (Match m in Regex.Matches(text, "(?:Get|Num|Flag|TryGetValue)\\(\"([a-z_]+)\"")) keys.Add(m.Groups[1].Value); }
        switch (connector)
        {
            case "file": Options(TypeText(Read("Connectors.cs"), "FileConnector")); break;
            case "http": Options(TypeText(Read("Connectors.cs"), "HttpConnector")); break;
            case "gateway":
                Options(TypeText(Read("Connectors.cs"), "GatewayConnector"));
                var http = TypeText(Read("Connectors.cs"), "HttpConnector");          // its requests go through an HttpConnector: authentication
                int a = http.IndexOf("private void Authenticate", StringComparison.Ordinal);
                Options(http.Substring(a, http.IndexOf("public override IDataSubscription Subscribe", a, StringComparison.Ordinal) - a));
                break;
            case "messages":
                Options(TypeText(Read("Messaging.cs"), "MessageConnector"));
                Lookups(TypeText(Read("MqttTransport.cs"), "MqttTransport"));      // properties pass through to the transports
                Lookups(File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "Composition", "RuntimeConnectivity.cs")));
                Lookups(File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "Unity", "Platform", "BrowserWebSocket.cs")));
                break;
            case "sql": Options(TypeText(Read("Sql.cs"), "SqlConnector")); break;
            case "arrays": Options(TypeText(Read("Messaging.cs"), "ArrayConnector")); break;
        }
        return keys;
    }

    /// <summary>The text of one namespace-level type (up to the next one).</summary>
    private static string TypeText(string source, string type)
    {
        var m = Regex.Match(source, "\\n    (public|internal)[a-z ]* (class|interface) " + type + "\\b");
        Assert.True(m.Success, type);
        var next = Regex.Match(source.Substring(m.Index + 1), "\\n    (///|public |internal |// ──)|\\n}");
        return source.Substring(m.Index, next.Success ? next.Index + 1 : source.Length - m.Index);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "package.json"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    // ── 10A-04: projects keep their connections ────────────────────

    private const string Secret = "TOP-SECRET-7f3a9c";

    [Fact]
    public void Projects_With_Http_And_File_Sources_Round_Trip_Without_Secrets()
    {
        File.WriteAllText(Path.Combine(_dir, "orders.csv"), "id,amount\n1,10\n2,32\n");
        var net = new FakeNetwork { Handler = r => r.Url == "https://api.example.com/cities" ? FakeNetwork.Json("[{\"id\":1,\"name\":\"Auckland\"},{\"id\":2,\"name\":\"Hamilton\"}]") : new NetworkResponse { StatusCode = 404 } };
        var creds = new MemoryCredentials();
        creds.Set("city-api", Secret);
        var platform = new DataPlatform(fileSystem: _fs, network: net, credentials: creds);
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            var http = new ConnectionOptions { CredentialKey = "city-api", Timeout = TimeSpan.FromSeconds(12) };
            http["url"] = "https://api.example.com";
            http["auth"] = "bearer";
            ctx.Sources.Register("cities", new HttpConnector(), new SourceOptions { Dataset = "cities", Connection = http });
            ctx.Sources.Register("orders", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "orders.csv", Key = new[] { "id" } });
            ctx.Sources.Register("orders_live", "file", new SourceOptions { Dataset = "orders.csv" });
            ctx.Views.Define("city_names", Query.From("cities").Select("name").Plan);   // a view over a source comes back too
            DataProject.Save(ctx, "app.dcproject", fileSystem: _fs);
        }
        var root = Path.Combine(_dir, "app.dcproject");
        Assert.All(Directory.GetFiles(root, "*", SearchOption.AllDirectories), f => Assert.DoesNotContain(Secret, File.ReadAllText(f)));
        Assert.Contains("city-api", File.ReadAllText(Path.Combine(root, "sources", "sources.json")));
        Assert.Equal(DataProject.FormatVersion, (int)JsonNode.Parse(File.ReadAllText(Path.Combine(root, "manifest.json"))).GetInt64("format_version"));

        File.WriteAllText(Path.Combine(_dir, "orders.csv"), "id,amount\n1,10\n2,32\n3,7\n");   // the file changed since the save
        int before = net.Requests.Count;
        using var back = DataProject.Open("app.dcproject", _fs, new DataContextOptions { Platform = platform }, out var problems);
        Assert.Empty(problems);
        Assert.Equal(before, net.Requests.Count);                                         // opening connects nothing (review P10)
        Assert.All(back.Sources.All, s => Assert.False(s.IsStarted));
        Assert.Equal(new[] { "cities", "orders", "orders_live" }, back.Sources.All.Select(s => s.Name));
        Assert.Throws<SourceNotConnectedException>(() => back.Queries.Execute(Query.From("cities").Plan));
        Assert.False(back.Views.TryGet("city_names", out _));                               // waits for its source
        Assert.Empty(back.Sources.ConnectAllAsync().GetAwaiter().GetResult());              // the explicit step
        Assert.Equal(SourceMode.Import, back.Sources["orders"].Mode);
        Assert.Equal(new[] { "id" }, back.Sources["orders"].Options.Key);
        Assert.Equal(TimeSpan.FromSeconds(12), back.Sources["cities"].Options.Connection.Timeout);

        Assert.Equal(2, back.Queries.Execute(Query.From("cities").Plan).Count);               // the http source works again …
        Assert.Equal("Bearer " + Secret, net.Requests.Last().Headers["Authorization"]);      // … with the secret from the store
        Assert.Equal(2, back.Views["city_names"].Result.Count);
        Assert.Equal(2, back.Datasets.GetTable("orders").Count);                           // imported data is the project's, not read again
        Assert.Equal(3, back.Queries.Execute(Query.From("orders_live").Plan).Count);           // the reference reads the file
        back.Sources["orders"].RefreshAsync().GetAwaiter().GetResult();
        Assert.Equal(3, back.Datasets.GetTable("orders").Count);
    }

    private sealed class CustomConnector : DataConnectorBase
    {
        public override ConnectorDescriptor Describe() => new ConnectorDescriptor { Name = "custom", Capabilities = ConnectorCapabilities.Read };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)Array.Empty<DatasetDescriptor>());
        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => Task.FromResult(Schema.Builder().Add("v", DataType.Int32).Build());
        public override Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
            => Task.FromResult(new DataResult(Schema.Builder().Add("v", DataType.Int32).Build(), new[] { new object[] { 1 } }));
    }

    [Fact]
    public void Connections_That_Cannot_Be_Restored_Are_Reported_And_Kept()
    {
        using (var ctx = DataContext.Create())
        {
            var o = new ConnectionOptions(); o["mode"] = "fast";
            ctx.Sources.Register("feed", new CustomConnector(), new SourceOptions { Dataset = "feed", Connection = o });
            DataProject.Save(ctx, "c.dcproject", fileSystem: _fs);
        }
        using (var missing = DataProject.Open("c.dcproject", _fs, null, out var problems))     // no 'custom' connector here: reported, not thrown
        {
            Assert.Contains(problems, p => p.Contains("feed") && p.Contains("custom"));
            Assert.Empty(missing.Sources.All);
            Assert.Contains(missing.Diagnostics.Snapshot().RecentEvents, e => e.ToString().Contains("feed"));
            DataProject.Save(missing, "c2.dcproject", fileSystem: _fs);                          // saved again, the connection is not lost
        }
        using var found = DataProject.Open("c2.dcproject", _fs, null, out var none, name => name == "custom" ? new CustomConnector() : null);
        Assert.Empty(none);
        Assert.Equal("fast", found.Sources["feed"].Options.Connection["mode"]);
        Assert.Empty(found.Sources.ConnectAllAsync().GetAwaiter().GetResult());
        Assert.Equal(1, found.Queries.Execute(Query.From("feed").Plan).Count);
    }

    [Fact]
    public void A_Format_1_Project_Opens()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "projects");
        var fs = new ManagedFileSystem(fixtures);
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "v1.dcproject", "manifest.json"))).GetInt64("format_version"));
        using var back = DataProject.Open("v1.dcproject", fs, null, out var problems);
        Assert.Empty(problems);
        Assert.Equal(2, back.Datasets.GetTable("cities").Count);
        Assert.Equal("hello", back.Datasets.GetTable("notes").Find(1)["text"]);
        Assert.Equal(2L, back.Views["city_count"].Result[0, "n"]);
        Assert.True(back.Queries.TryGetNamed("big", out _));
        Assert.Equal("changed", back.Workspaces["draft"].Context.Datasets.GetTable("notes").Find(1)["text"]);
        Assert.Empty(back.Sources.All);                       // format 1 did not save connections
        DataProject.Save(back, "upgraded.dcproject", fileSystem: _fs);
        Assert.Equal(2, (int)JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "upgraded.dcproject", "manifest.json"))).GetInt64("format_version"));
    }

    // ── 10A-05: deterministic and partial saves ────────────────────

    private DataContext Rich()
    {
        File.WriteAllText(Path.Combine(_dir, "suppliers.csv"), "id,name\n2,globex\n1,acme\n");
        var ctx = DataContext.Create(new DataContextOptions { Name = "Rich", Platform = new DataPlatform(fileSystem: _fs) });
        var parts = ctx.Datasets.CreateTable("parts", Schema.Builder().Key("id", DataType.String).Add("cost", DataType.Decimal).Add("supplier", DataType.String).Build());
        foreach (var (id, cost, s) in new[] { ("P3", 5m, "globex"), ("P1", 10m, "acme"), ("P2", 20m, "acme") }) parts.Insert(R(("id", id), ("cost", cost), ("supplier", s)));
        parts.Patch("P1", R(("cost", 11m)));
        var g = ctx.Datasets.CreateGraph("bom");
        g.AddNode("P2"); g.AddNode("P1"); g.AddEdge("P1", "P2", "contains");
        ctx.Parameters.Create("max_cost", 15m);
        ctx.Selections.Create("picked", entityType: "part").SetIds("P2");
        ctx.Queries.SaveNamed("cheap", Query.From("parts").Where("cost", LessOrEqual, Query.Param("max_cost")).Plan);
        ctx.Views.Define("z_first", Query.From("parts").Aggregate(Agg.Count("n")).Plan);
        ctx.Views.Define("a_second", Query.From("z_first").Plan);                 // a view over a view saved before it by name
        ctx.Queries.Materialize(Query.From("parts").Where("supplier", Equal, "acme").Plan, "acme_parts");
        ctx.Versions.Pin("parts", "audit");
        ctx.Artifacts.SaveText("notes.md", "# Findings", "text/markdown");
        ctx.Sources.Register("suppliers", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "suppliers.csv", Key = new[] { "id" } });
        var ws = ctx.Workspaces.Fork("what-if");
        ws.Context.Datasets.GetTable("parts").Patch("P2", R(("cost", 25m)));
        ws.Checkpoint("raised");
        return ctx;
    }

    private static Dictionary<string, byte[]> Files(string root)
        => Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllBytes);

    private static void AssertSameFiles(string a, string b)
    {
        var fa = Files(a); var fb = Files(b);
        Assert.Equal(fa.Keys.OrderBy(k => k, StringComparer.Ordinal), fb.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var kv in fa) Assert.True(kv.Value.SequenceEqual(fb[kv.Key]), $"{kv.Key} differs:\n{Encoding.UTF8.GetString(kv.Value)}\n---\n{Encoding.UTF8.GetString(fb[kv.Key])}");
    }

    [Fact]
    public void Deterministic_Saves_Are_Byte_Identical_Also_After_Open()
    {
        var det = new ProjectSaveOptions { Deterministic = true };
        using (var ctx = Rich())
        {
            DataProject.Save(ctx, "a.dcproject", fileSystem: _fs, options: det);
            Thread.Sleep(20);                                                     // a timestamp would differ now
            DataProject.Save(ctx, "b.dcproject", fileSystem: _fs, options: det);
            var p1 = ProjectExchange.Pack(ctx, "rich", det);
            Thread.Sleep(1100);                                                   // zip entry times have 2 s resolution
            Assert.Equal(p1, ProjectExchange.Pack(ctx, "rich", det));
        }
        AssertSameFiles(Path.Combine(_dir, "a.dcproject"), Path.Combine(_dir, "b.dcproject"));
        Assert.DoesNotContain("\"saved\"", File.ReadAllText(Path.Combine(_dir, "a.dcproject", "manifest.json")));

        using (var back = DataProject.Open("a.dcproject", _fs, new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) }, out var problems))
        {
            Assert.Empty(problems);
            Assert.Equal(3L, back.Views["a_second"].Result[0, "n"]);
            DataProject.Save(back, "c.dcproject", fileSystem: _fs, options: det);
        }
        AssertSameFiles(Path.Combine(_dir, "a.dcproject"), Path.Combine(_dir, "c.dcproject"));   // open → save: no diff
        using (var again = DataProject.Open("c.dcproject", _fs, new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) }))
            DataProject.Save(again, "d.dcproject", fileSystem: _fs, options: det);
        AssertSameFiles(Path.Combine(_dir, "a.dcproject"), Path.Combine(_dir, "d.dcproject"));
    }

    [Fact]
    public void A_Partial_Save_Holds_Only_What_Was_Chosen()
    {
        using (var ctx = Rich())
        {
            var archive = ProjectExchange.Pack(ctx, "ship", new ProjectSaveOptions
            {
                Deterministic = true, Datasets = d => d.Name == "parts", IncludeWorkspaces = false, IncludeLineage = false, IncludeConnections = false
            });
            using var shipped = ProjectExchange.Unpack(archive);
            Assert.Equal(new[] { "parts" }, shipped.Datasets.All.Select(d => d.Name).Where(n => !n.StartsWith("_")).ToArray());
            Assert.Empty(shipped.Workspaces.All);
            Assert.Empty(shipped.Sources.All);
            Assert.Empty(shipped.Lineage.History);
            Assert.Equal(3L, shipped.Views["a_second"].Result[0, "n"]);       // views over saved datasets still work
        }
        using (var ctx = Rich())
        {
            DataProject.Save(ctx, "s.dcproject", fileSystem: _fs, options: new ProjectSaveOptions { Datasets = d => d.Name == "bom" });
            using var back = DataProject.Open("s.dcproject", _fs, new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) }, out var problems);
            Assert.Contains(problems, p => p.Contains("z_first"));             // a view over a dataset left out is reported, not thrown
            Assert.True(back.Datasets.Contains("bom"));
        }
    }

    // ── 10A-07: secrets from the environment ───────────────────────

    [Fact]
    public void The_Environment_Store_Reads_Prefixed_Variables_And_Keeps_Sets_In_Process()
    {
        var env = new Dictionary<string, string> { ["DATACORE_SECRET_ORDERS_API"] = "s1" };
        var store = new EnvironmentCredentialStore(EnvironmentCredentialStore.DefaultPrefix, k => env.TryGetValue(k, out var v) ? v : null);
        Assert.Equal("DATACORE_SECRET_ORDERS_API", store.VariableFor("orders-api"));
        Assert.True(store.TryGet("orders-api", out var s) && s == "s1");
        Assert.False(store.TryGet("missing", out _));
        store.Set("orders-api", "override");
        Assert.True(store.TryGet("orders-api", out s) && s == "override");
        Assert.True(store.Remove("orders-api"));
        Assert.True(store.TryGet("orders-api", out s) && s == "s1");
        Assert.Equal("s1", env["DATACORE_SECRET_ORDERS_API"]);                   // the environment is never written

        var name = "DATACORE_SECRET_P10A_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        Environment.SetEnvironmentVariable(name, "from-env");
        try { Assert.True(new EnvironmentCredentialStore().TryGet(name.Substring(EnvironmentCredentialStore.DefaultPrefix.Length).ToLowerInvariant(), out s) && s == "from-env"); }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }
}
