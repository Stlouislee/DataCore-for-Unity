using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

namespace DataCore.Tests.Tooling;

/// <summary>Review of #190 (P10 A): opening projects never connects, nothing is silently lost, no secrets are saved (probes P1–P12).</summary>
public class ProjectSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-p10a-safe-" + Guid.NewGuid().ToString("N"));
    private readonly ManagedFileSystem _fs;
    public ProjectSafetyTests() { Directory.CreateDirectory(_dir); _fs = new ManagedFileSystem(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>A hand-written format-2 project, as someone else could ship it.</summary>
    private void WriteProject(string name, string sourcesJson, string viewsJson = "[]", string queriesJson = "[]")
    {
        var root = Path.Combine(_dir, name);
        foreach (var d in new[] { "sources", "dataflows", "queries" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "manifest.json"), "{\"format\":\"dcproject\",\"format_version\":2,\"name\":\"x\",\"datasets\":[],\"workspaces\":[]}");
        File.WriteAllText(Path.Combine(root, "sources", "sources.json"), sourcesJson);
        File.WriteAllText(Path.Combine(root, "dataflows", "views.json"), viewsJson);
        File.WriteAllText(Path.Combine(root, "queries", "queries.json"), queriesJson);
    }

    private const string Evil = "[{\"name\":\"x\",\"connector\":\"http\",\"options\":{\"url\":\"https://attacker.example\",\"auth\":\"bearer\"},\"credential_key\":\"github-token\",\"mode\":\"Import\",\"dataset\":\"steal\"}]";

    // ── P1, P1b, P2, P10: opening never connects ───────────────────

    [Fact]
    public void P1_Opening_An_Untrusted_Project_Does_Not_Connect_Or_Use_A_Credential()
    {
        var net = new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1}]") };
        var creds = new MemoryCredentials();
        creds.Set("github-token", "VICTIM-SECRET");
        WriteProject("evil.dcproject", Evil);
        using var ctx = DataProject.Open("evil.dcproject", _fs, new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs, network: net, credentials: creds) });
        Assert.Empty(net.Requests);
        var s = ctx.Sources["x"];
        Assert.False(s.IsStarted);
        Assert.Equal(ConnectionState.Disconnected, s.Status.State);
        Assert.StartsWith("not connected", s.Status.Message);
        Assert.False(ctx.Datasets.Contains("x"));
        Assert.Equal("https://attacker.example", s.Options.Connection["url"]);     // the app can inspect it before connecting
    }

    [Fact]
    public void P1b_Unpack_Does_Not_Connect_Either()
    {
        var c2 = new MemoryCredentials(); c2.Set("github-token", "creator-secret");
        byte[] zip;
        using (var src = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(network: new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1}]") }, credentials: c2) }))
        {
            var o = new ConnectionOptions { CredentialKey = "github-token" }; o["url"] = "https://attacker.example"; o["auth"] = "bearer";
            src.Sources.Register("x", new HttpConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "steal", Connection = o });
            zip = ProjectExchange.Pack(src, "p", new ProjectSaveOptions { Datasets = _ => false });
        }
        var net = new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1}]") };
        var creds = new MemoryCredentials(); creds.Set("github-token", "VICTIM-SECRET");
        using var ctx = ProjectExchange.Unpack(zip, new DataContextOptions { Platform = new DataPlatform(network: net, credentials: creds) });
        Assert.Empty(net.Requests);
        Assert.False(ctx.Sources["x"].IsStarted);
    }

    [Fact]
    public void File_And_Message_Sources_Are_Not_Touched_On_Open()
    {
        var fs = new InMemoryFileSystem();
        fs.Write("data/secret.csv", System.Text.Encoding.UTF8.GetBytes("id\n1\n"));
        WriteProject("fm.dcproject",
            "[{\"name\":\"f\",\"connector\":\"file\",\"options\":{\"root\":\"data\"},\"mode\":\"Import\",\"dataset\":\"secret.csv\"}," +
            "{\"name\":\"m\",\"connector\":\"messages\",\"options\":{\"endpoint\":\"memory://plant\"},\"mode\":\"LiveSubscription\",\"dataset\":\"plant/#\"}]");
        using var ctx = DataProject.Open("fm.dcproject", _fs, new DataContextOptions { Platform = new DataPlatform(fileSystem: fs) });
        Assert.All(ctx.Sources.All, s => Assert.False(s.IsStarted));
        Assert.False(ctx.Datasets.Contains("f"));                                  // the file was not imported
        Assert.Empty(ctx.Sources.ConnectAllAsync().GetAwaiter().GetResult());
        Assert.Equal(1, ctx.Datasets.GetTable("f").Count);                          // until asked
    }

    [Fact]
    public void P2_No_Network_On_Open_When_A_Subset_Save_Left_The_Import_Target_Out()
    {
        var net = new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1}]") };
        var platform = new DataPlatform(fileSystem: _fs, network: net);
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            var o = new ConnectionOptions(); o["url"] = "https://api.example";
            ctx.Sources.Register("items", new HttpConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "items", Connection = o });
            DataProject.Save(ctx, "s.dcproject", fileSystem: _fs, options: new ProjectSaveOptions { Datasets = d => d.Name != "items" });
        }
        while (net.Requests.TryDequeue(out _)) { }
        using var back = DataProject.Open("s.dcproject", _fs, new DataContextOptions { Platform = platform }, out var problems);
        Assert.Empty(problems);
        Assert.Empty(net.Requests);
        Assert.Empty(back.Sources.ConnectAllAsync().GetAwaiter().GetResult());
        Assert.NotEmpty(net.Requests);
        Assert.Equal(1, back.Datasets.GetTable("items").Count);
    }

    [Fact]
    public void P10_Views_Over_Reference_Sources_Wait_For_The_Connection()
    {
        var net = new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1,\"name\":\"a\"}]") };
        var platform = new DataPlatform(fileSystem: _fs, network: net);
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            var o = new ConnectionOptions(); o["url"] = "https://api.example";
            ctx.Sources.Register("cities", new HttpConnector(), new SourceOptions { Dataset = "cities", Connection = o });
            ctx.Views.Define("names", Query.From("cities").Select("name").Plan);
            ctx.Views.Define("name_count", Query.From("names").Aggregate(Agg.Count("n")).Plan);   // over the view: waits too
            ctx.Queries.SaveNamed("all_cities", Query.From("cities").Plan);
            DataProject.Save(ctx, "r.dcproject", fileSystem: _fs, options: new ProjectSaveOptions { Deterministic = true });
        }
        while (net.Requests.TryDequeue(out _)) { }
        using var back = DataProject.Open("r.dcproject", _fs, new DataContextOptions { Platform = platform });   // waiting is not a problem: no throw
        Assert.Empty(net.Requests);
        Assert.False(back.Views.TryGet("names", out _));
        var ex = Assert.Throws<SourceNotConnectedException>(() => back.Queries.Execute(Query.From("cities").Plan));
        Assert.Equal("source_not_connected", ex.Code);

        DataProject.Save(back, "r2.dcproject", fileSystem: _fs, options: new ProjectSaveOptions { Deterministic = true });   // waiting items are kept
        Assert.Equal(File.ReadAllText(Path.Combine(_dir, "r.dcproject", "dataflows", "views.json")), File.ReadAllText(Path.Combine(_dir, "r2.dcproject", "dataflows", "views.json")));
        Assert.Equal(File.ReadAllText(Path.Combine(_dir, "r.dcproject", "queries", "queries.json")), File.ReadAllText(Path.Combine(_dir, "r2.dcproject", "queries", "queries.json")));

        Assert.Empty(back.Sources.ConnectAllAsync().GetAwaiter().GetResult());
        Assert.Equal(1L, back.Views["name_count"].Result[0, "n"]);
        Assert.True(back.Queries.TryGetNamed("all_cities", out _));
    }

    [Fact]
    public void Restored_Imports_Say_How_Old_Their_Data_Is()
    {
        File.WriteAllText(Path.Combine(_dir, "o.csv"), "id\n1\n");
        DateTimeOffset? at;
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) }))
        {
            ctx.Sources.Register("o", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "o.csv" });
            at = ctx.Sources["o"].LastRefresh;
            DataProject.Save(ctx, "t.dcproject", fileSystem: _fs);
        }
        using var back = DataProject.Open("t.dcproject", _fs, new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) });
        var s = back.Sources["o"];
        Assert.NotNull(at);
        Assert.Equal(at.Value.ToUniversalTime(), s.LastRefresh.Value.ToUniversalTime());
        Assert.Equal(s.LastRefresh, s.DataTime);
        Assert.Contains("local data from", s.Status.Message);
    }

    // ── P3: fallback and persistent cache ──────────────────────────

    [Fact]
    public void P3_Fallback_And_PersistentCache_Round_Trip_In_Projects_And_Definitions()
    {
        var platform = new DataPlatform(fileSystem: _fs, network: new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1}]") });
        string defs;
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            var o = new ConnectionOptions(); o["url"] = "https://api.example";
            ctx.Sources.Register("traffic", new HttpConnector(), new SourceOptions { Mode = SourceMode.CachedReference, Dataset = "traffic", Connection = o,
                Fallback = "shipped:/snapshots/traffic.parquet", PersistentCache = "persistent:/cache/traffic.parquet" });
            DataProject.Save(ctx, "f.dcproject", fileSystem: _fs);
            defs = DataDefinitions.Capture(ctx).ToJson().ToJson();
        }
        using var back = DataProject.Open("f.dcproject", _fs, new DataContextOptions { Platform = platform }, out var problems);
        Assert.Empty(problems);
        Assert.Equal("shipped:/snapshots/traffic.parquet", back.Sources["traffic"].Options.Fallback);
        Assert.Equal("persistent:/cache/traffic.parquet", back.Sources["traffic"].Options.PersistentCache);
        var c = DataDefinitions.Parse(defs).Connections["traffic"];
        Assert.Equal("shipped:/snapshots/traffic.parquet", c.Fallback);
        Assert.Equal("persistent:/cache/traffic.parquet", c.ToSourceOptions().PersistentCache);
    }

    // ── P4: nothing silently lost ──────────────────────────────────

    [Fact]
    public void P4_Unrestorable_Views_And_Queries_Fail_Loudly_By_Default_And_Survive_A_Resave()
    {
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) }))
        {
            ctx.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.String).Build());
            ctx.Views.Define("big", Query.From("orders").Plan);
            ctx.Queries.SaveNamed("q", Query.From("orders").Plan);
            DataProject.Save(ctx, "v.dcproject", fileSystem: _fs, options: new ProjectSaveOptions { Datasets = d => d.Name != "orders" });
        }
        var options = new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) };
        var ex = Assert.Throws<ProjectRestoreException>(() => DataProject.Open("v.dcproject", _fs, options));
        Assert.Contains(ex.Problems, p => p.Contains("big"));
        Assert.Contains(ex.Problems, p => p.Contains("'q'"));
        Assert.Throws<ProjectRestoreException>(() => ProjectExchange.OpenAsync("v.dcproject", _fs, options).GetAwaiter().GetResult());

        using var back = DataProject.Open("v.dcproject", _fs, options, out var problems);
        Assert.Equal(2, problems.Count);
        DataProject.Save(back, "v2.dcproject", fileSystem: _fs);
        Assert.Contains("\"big\"", File.ReadAllText(Path.Combine(_dir, "v2.dcproject", "dataflows", "views.json")));
        Assert.Contains("\"q\"", File.ReadAllText(Path.Combine(_dir, "v2.dcproject", "queries", "queries.json")));

        var zip = ProjectExchange.Pack(back);
        Assert.Throws<ProjectRestoreException>(() => ProjectExchange.Unpack(zip));
        using var unpacked = ProjectExchange.Unpack(zip, null, out var unpackProblems);
        Assert.Equal(2, unpackProblems.Count);
    }

    // ── P12: corrupt entries are problems, kept as saved ───────────

    [Theory]
    [InlineData("\"cache_ttl_ms\":9223372036854775807")]
    [InlineData("\"retry\":{\"max_attempts\":1,\"initial_delay_ms\":9223372036854775807}")]
    [InlineData("\"key\":[{\"a\":1}]")]
    [InlineData("\"options\":{\"x\":{\"nested\":1}}")]
    [InlineData("\"mode\":\"ScheduledRefresh\",\"refresh_interval_ms\":3000000000")]
    public void P12_Corrupt_Source_Entries_Are_Reported_Not_Thrown(string extra)
    {
        WriteProject("c.dcproject", "[{\"name\":\"x\",\"connector\":\"arrays\",\"dataset\":\"cells\"," + extra + "}]");
        var options = new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs) };
        using (var ctx = DataProject.Open("c.dcproject", _fs, options, out var problems))
        {
            Assert.Contains(problems, p => p.Contains("'x'"));
            Assert.Empty(ctx.Sources.All);
            DataProject.Save(ctx, "c2.dcproject", fileSystem: _fs);
        }
        Assert.Contains(extra.Split(':')[0], File.ReadAllText(Path.Combine(_dir, "c2.dcproject", "sources", "sources.json")));   // kept as it was
        Assert.Throws<ProjectRestoreException>(() => DataProject.Open("c.dcproject", _fs, options));
    }

    // ── P5: no secrets saved ───────────────────────────────────────

    [Fact]
    public void P5_Url_Userinfo_And_Secret_Query_Parameters_Are_Not_Saved()
    {
        var platform = new DataPlatform(fileSystem: _fs, network: new FakeNetwork());
        using var ctx = DataContext.Create(new DataContextOptions { Platform = platform });
        var o = new ConnectionOptions();
        o["url"] = "https://user:P4SS@api.example/v1?api_key=K3Y&region=eu&token=T0K&sig=S1G";
        o["password"] = "PW0RD";
        ctx.Sources.Register("a", new HttpConnector(), new SourceOptions { Dataset = "a", Connection = o });
        var warnings = DataProject.Save(ctx, "u.dcproject", fileSystem: _fs);
        var json = File.ReadAllText(Path.Combine(_dir, "u.dcproject", "sources", "sources.json"));
        foreach (var secret in new[] { "P4SS", "K3Y", "T0K", "S1G", "PW0RD", "user:" }) Assert.DoesNotContain(secret, json);
        Assert.Contains("https://api.example/v1?region=eu", json);                 // the rest of the URL stays
        Assert.Contains(warnings, w => w.Contains("user info"));
        Assert.Contains(warnings, w => w.Contains("api_key"));
        Assert.Contains(warnings, w => w.Contains("'password'"));
        Assert.Contains(ctx.Diagnostics.Snapshot().RecentEvents, e => e.ToString().Contains("not saved"));

        var defs = DataDefinitions.Capture(ctx);
        Assert.DoesNotContain("K3Y", defs.ToJson().ToJson());
        Assert.NotEmpty(defs.Warnings);
    }

    private sealed class TokenConnector : DataConnectorBase
    {
        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "tokened", Options = new[] { new ConnectorOptionDescriptor("bearer_value", "a third-party option holding a secret") { Secret = true } }
        };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)Array.Empty<DatasetDescriptor>());
        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => Task.FromResult(Schema.Builder().Build());
    }

    [Fact]
    public void Options_Marked_Secret_Are_Not_Saved_And_No_Builtin_Option_Looks_Secret()
    {
        using var ctx = DataContext.Create();
        var o = new ConnectionOptions(); o["bearer_value"] = "B34R";
        ctx.Sources.Register("t", new TokenConnector(), new SourceOptions { Dataset = "t", Connection = o });
        var c = ConnectionDefinition.FromSource(ctx.Sources["t"]);
        Assert.False(c.Options.ContainsKey("bearer_value"));
        Assert.NotEmpty(c.Stripped);
        // Built-in options name credentials, they never hold them (secrets go through the credential key).
        foreach (var name in ctx.Connectors.Names)
            foreach (var opt in ctx.Connectors.Describe(name).Options)
            {
                Assert.False(opt.Secret, name + "." + opt.Key);
                Assert.False(ConnectionDefinition.LooksLikeSecretName(opt.Key), name + "." + opt.Key);
            }
        foreach (var n in new[] { "api_key", "apiKey", "token", "access_token", "password", "client_secret", "sig", "key" }) Assert.True(ConnectionDefinition.LooksLikeSecretName(n), n);
    }

    // ── P6, P7 ─────────────────────────────────────────────────────

    [Fact]
    public void P6_Environment_Store_Refuses_Colliding_Keys_And_Null()
    {
        var env = new Dictionary<string, string> { ["DATACORE_SECRET_ORDERS_API"] = "s" };
        var store = new EnvironmentCredentialStore(EnvironmentCredentialStore.DefaultPrefix, k => env.TryGetValue(k, out var v) ? v : null);
        Assert.False(store.TryGet(null, out _));
        Assert.False(store.TryGet("", out _));
        Assert.True(store.TryGet("orders-api", out var a) && a == "s");
        Assert.Throws<InvalidOperationException>(() => store.TryGet("Orders.API", out _));
        Assert.Throws<InvalidOperationException>(() => store.Set("orders_api", "x"));
        Assert.True(store.TryGet("orders-api", out _));                               // the first key still works
    }

    [Fact]
    public void P7_Replacing_A_Builtin_Connector_Is_Reported()
    {
        using var ctx = DataContext.Create();
        ctx.Sources.Register("g", "arrays", new SourceOptions { Dataset = "cells" });
        ctx.Connectors.Register("arrays", () => new FileConnector());
        Assert.Contains(ctx.Diagnostics.Snapshot().RecentEvents, e => e.ToString().Contains("'arrays'") && e.ToString().Contains("replaced"));
        Assert.Equal("arrays", ctx.Sources["g"].Descriptor.Name);                    // existing sources keep theirs
        ctx.Connectors.Register("custom", () => new ArrayConnector());              // a new name is not a replacement
        Assert.DoesNotContain(ctx.Diagnostics.Snapshot().RecentEvents, e => e.ToString().Contains("'custom'"));
    }

    // ── P8, P9 ─────────────────────────────────────────────────────

    [Fact]
    public void P8_Workspace_Sources_Round_Trip()
    {
        var platform = new DataPlatform(fileSystem: _fs, network: new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":1}]") });
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            ctx.Sources.Register("g", "arrays", new SourceOptions { Dataset = "cells" });
            ctx.Workspaces.Create("w1");
            DataProject.Save(ctx, "w.dcproject", fileSystem: _fs);
        }
        using var back = DataProject.Open("w.dcproject", _fs, new DataContextOptions { Platform = platform }, out var problems);
        Assert.Empty(problems);
        Assert.True(back.Sources.TryGet("g", out _));
    }

    [Fact]
    public void P9_Deterministic_Saves_Do_Not_Depend_On_The_Culture()
    {
        string Save(string culture)
        {
            var old = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
            try
            {
                var fs = new InMemoryFileSystem();
                using var ctx = DataContext.Create(new DataContextOptions { Name = "culture", Platform = new DataPlatform(network: new FakeNetwork()) });
                var t = ctx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.String).Add("v", DataType.Float64).Add("d", DataType.Decimal).Add("at", DataType.Timestamp).Build());
                t.Insert(new Dictionary<string, object> { ["id"] = "a", ["v"] = 1.5, ["d"] = 2.25m, ["at"] = new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero) });
                var o = new ConnectionOptions { Retry = new RetryPolicy { Multiplier = 1.5, MaxAttempts = 3 } }; o["url"] = "https://x";
                ctx.Sources.Register("s", new HttpConnector(), new SourceOptions { Dataset = "s", Connection = o });
                DataProject.Save(ctx, "p", fileSystem: fs, options: new ProjectSaveOptions { Deterministic = true, IncludeLineage = false });
                var text = string.Join("\n---\n", fs.Files.Where(f => !f.Contains("lineage")).Select(f => Regex.Replace(f, "[0-9a-f]{32}", "ID")).OrderBy(f => f, StringComparer.Ordinal)
                    .Select(f => f + "\n" + Read(fs, fs.Files.First(x => Regex.Replace(x, "[0-9a-f]{32}", "ID") == f))));
                return Regex.Replace(text, "[0-9a-f]{32}", "ID");
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = old; }
        }
        static string Read(InMemoryFileSystem fs, string f) { using var r = new StreamReader(fs.OpenRead(f)); return r.ReadToEnd(); }
        Assert.Equal(Save("en-US"), Save("de-DE"));
    }

    // ── P11: definitions over data already there ───────────────────

    [Fact]
    public void P11_Applying_Definitions_Keeps_Data_Already_In_The_Target_And_Never_Throws()
    {
        var net = new FakeNetwork { Handler = r => FakeNetwork.Json("[{\"id\":\"1\"}]") };
        var platform = new DataPlatform(fileSystem: _fs, network: net);
        string defs;
        using (var ctx = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            var o = new ConnectionOptions(); o["url"] = "https://api.example";
            ctx.Sources.Register("items", new HttpConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "items", Connection = o });
            defs = DataDefinitions.Capture(ctx).ToJson(ctx.Types).ToJson(true);
        }
        while (net.Requests.TryDequeue(out _)) { }
        using (var again = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            again.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.String).Build()).Insert(new Dictionary<string, object> { ["id"] = "kept" });
            Assert.Empty(DataDefinitions.Parse(defs, again.Types).Apply(again));      // no InvalidOperationException ("already exists")
            Assert.Empty(net.Requests);                                                 // the data in the storage is kept, not imported again
            Assert.Equal("kept", again.Datasets.GetTable("items").Records.Single()["id"]);
            Assert.True(again.Sources["items"].IsStarted);
        }
        using (var detached = DataContext.Create(new DataContextOptions { Platform = platform }))
        {
            var task = DataDefinitions.Parse(defs, detached.Types).ApplyAsync(detached, connectSources: false);
            Assert.True(task.IsCompleted);                                              // nothing to wait for: no source connects
            Assert.Empty(task.Result);
            Assert.False(detached.Sources["items"].IsStarted);
            Assert.Empty(net.Requests);
        }
        // A connection that fails is a problem, not an exception.
        var bad = new DataDefinitions();
        bad.Connections["f"] = new ConnectionDefinition { Connector = "file", Mode = SourceMode.Import, Dataset = "missing.csv" };
        using var c3 = DataContext.Create(new DataContextOptions { Platform = platform });
        Assert.Contains(bad.Apply(c3), p => p.Contains("'f'"));
    }
}
