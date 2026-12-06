using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Sync;
using DataCore.Tests.Connectivity;
using Xunit;

namespace DataCore.Tests.Sync;

/// <summary>A provider in front of a server that can go offline or fail on a chosen call (network trouble).</summary>
internal sealed class FlakyProvider : ISyncProvider
{
    private readonly ISyncProvider _inner;
    public FlakyProvider(ISyncProvider inner) { _inner = inner; }
    public bool Online = true;
    public int FailOnCall = -1;
    public int Calls;
    public int Pulls;
    public string Name => "flaky";
    private void Check()
    {
        int n = Interlocked.Increment(ref Calls);
        if (!Online || n == FailOnCall) throw new IOException("network unreachable");
    }
    public Task<IReadOnlyList<SyncDatasetInfo>> ListAsync(CancellationToken ct) { Check(); return _inner.ListAsync(ct); }
    public Task<SyncPage> PullAsync(string d, long s, string c, int p, CancellationToken ct) { Check(); Pulls++; return _inner.PullAsync(d, s, c, p, ct); }
    public Task<SyncPushResult> PushAsync(string d, JsonNode schema, IReadOnlyList<SyncPush> ch, CancellationToken ct) { Check(); return _inner.PushAsync(d, schema, ch, ct); }
}

/// <summary>CHECKLIST P8 (sync): 12.3-01…06, 12.3-08, 20-12.</summary>
public class SyncTests : IDisposable
{
    private readonly SyncServer _server = new();
    private readonly List<DataContext> _devices = new();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    private DataContext Device(DataContextOptions o = null) { var c = DataContext.Create(o); _devices.Add(c); return c; }
    public void Dispose() { foreach (var d in _devices) d.Dispose(); }

    private static DataTable Notes(DataContext c)
    {
        var t = c.Datasets.CreateTable("notes", Schema.Builder().Key("id", DataType.Int32).Add("title", DataType.String).Add("body", DataType.String).Add("stars", DataType.Int32).Build());
        return t;
    }

    private static SyncResult Sync(DataContext c, string d = "notes") => c.Sync.SyncAsync(d).GetAwaiter().GetResult();

    [Fact]
    public void Devices_Exchange_Only_What_Changed()
    {
        var a = Device(); var b = Device();
        var na = Notes(a);
        for (int i = 1; i <= 50; i++) na.Insert(R(("id", i), ("title", "n" + i), ("body", "…"), ("stars", 0)));
        a.Sync.Track("notes", _server);
        Assert.Equal(50, Sync(a).Pushed);                                                // existing rows go out once

        b.Sync.Track("notes", _server);                                                 // b has no 'notes' yet
        var first = Sync(b);
        Assert.Equal(50, first.Pulled);
        Assert.Equal(50, b.Datasets.GetTable("notes").Count);

        b.Datasets.GetTable("notes").Patch(7, R(("stars", 5)));
        b.Datasets.GetTable("notes").Delete(8);
        var r = Sync(b);
        Assert.Equal((0, 2), (r.Pulled, r.Pushed));                                      // delta: two records
        var back = Sync(a);
        Assert.Equal(2, back.Pulled);
        Assert.Equal(5, na.Find(7)["stars"]);
        Assert.Null(na.Find(8));
        Assert.Equal((0, 0), (Sync(a).Pulled, Sync(a).Pushed));                          // nothing new: nothing moves
    }

    [Fact]
    public void Offline_Edits_Are_Kept_And_Sent_Later()
    {
        var flaky = new FlakyProvider(_server);
        var a = Device();
        var t = Notes(a);
        a.Sync.Track("notes", flaky);
        flaky.Online = false;
        t.Insert(R(("id", 1), ("title", "on the plane"), ("stars", 3)));
        t.Insert(R(("id", 2), ("title", "draft"), ("stars", 1)));
        t.Delete(2);                                                                     // created and removed offline: nothing to send
        var r = Sync(a);
        Assert.Equal("offline", r.Status);
        Assert.Contains("unreachable", r.Error);
        Assert.Equal(1, a.Sync.Pending("notes"));
        Assert.Equal(1, a.Queries.Execute(Query.From("notes").Plan).Count);             // local data stays usable (offline access)
        flaky.Online = true;
        Assert.Equal(1, Sync(a).Pushed);
        Assert.Equal(0, a.Sync.Pending("notes"));
    }

    [Fact]
    public void Interrupted_Pulls_Resume_Where_They_Stopped()
    {
        var a = Device();
        var t = Notes(a);
        t.InsertMany(Enumerable.Range(1, 1000).Select(i => (IDictionary<string, object>)R(("id", i), ("title", "t" + i))));
        a.Sync.Track("notes", _server);
        Sync(a);

        var flaky = new FlakyProvider(_server) { FailOnCall = 4 };                      // the 4th call (3rd page) fails
        var b = Device();
        b.Sync.Track("notes", flaky, new SyncOptions { PageSize = 100 });
        var r1 = Sync(b);
        Assert.Equal("offline", r1.Status);
        Assert.Equal(200, b.Datasets.GetTable("notes").Count);                           // committed pages stay
        var r2 = Sync(b);
        Assert.Equal("ok", r2.Status);
        Assert.Equal(800, r2.Pulled);                                                    // not re-downloaded
        Assert.Equal(1000, b.Datasets.GetTable("notes").Count);
    }

    private (DataContext A, DataContext B) Shared(SyncOptions oa = null, SyncOptions ob = null, SyncServer server = null)
    {
        server ??= _server;
        var a = Device(); var b = Device();
        var t = Notes(a);
        t.Insert(R(("id", 1), ("title", "plan"), ("body", "v1"), ("stars", 1)));
        a.Sync.Track("notes", server, oa);
        Sync(a);
        b.Sync.Track("notes", server, ob);
        Sync(b);
        return (a, b);
    }

    [Fact]
    public void Concurrent_Edits_Are_Detected_And_Held_Until_Resolved()
    {
        var (a, b) = Shared();
        a.Datasets.GetTable("notes").Patch(1, R(("title", "plan A")));
        b.Datasets.GetTable("notes").Patch(1, R(("title", "plan B")));
        Sync(a);
        var r = Sync(b);
        var c = Assert.Single(r.Conflicts);
        Assert.Equal("plan B", c.Local["title"]);
        Assert.Equal("plan A", c.Remote["title"]);
        Assert.Equal("plan", c.Base["title"]);
        Assert.Equal("plan B", b.Datasets.GetTable("notes").Find(1)["title"]);           // rejected: nothing overwritten
        Assert.Single(b.Sync.Conflicts("notes"));
        Assert.Equal(0, Sync(b).Pushed);                                                // held, not sent

        b.Sync.Resolve("notes", c.Key, SyncResolution.Use(R(("id", 1), ("title", "plan A+B"), ("body", "v1"), ("stars", 1))));
        Assert.Equal(1, Sync(b).Pushed);
        Sync(a);
        Assert.Equal("plan A+B", a.Datasets.GetTable("notes").Find(1)["title"]);
        Assert.Empty(b.Sync.Conflicts("notes"));
    }

    [Fact]
    public void Merge_Combines_Different_Fields_And_Holds_The_Same_Field()
    {
        var (a, b) = Shared(new SyncOptions { Conflicts = ConflictPolicy.Merge }, new SyncOptions { Conflicts = ConflictPolicy.Merge });
        a.Datasets.GetTable("notes").Patch(1, R(("title", "plan A")));
        b.Datasets.GetTable("notes").Patch(1, R(("stars", 4)));
        Sync(a);
        var r = Sync(b);
        Assert.Empty(r.Conflicts);
        Assert.Equal(1, r.Resolved);
        Sync(a);
        foreach (var d in new[] { a, b })
        {
            var row = d.Datasets.GetTable("notes").Find(1);
            Assert.Equal(("plan A", 4), ((string)row["title"], (int)row["stars"]));
        }
        a.Datasets.GetTable("notes").Patch(1, R(("body", "x")));
        b.Datasets.GetTable("notes").Patch(1, R(("body", "y")));
        Sync(a);
        Assert.Single(Sync(b).Conflicts);                                               // same field, different values
    }

    [Fact]
    public void Policies_And_Custom_Rules()
    {
        var (a, b) = Shared(ob: new SyncOptions { Conflicts = ConflictPolicy.RemoteWins });
        a.Datasets.GetTable("notes").Patch(1, R(("stars", 2)));
        b.Datasets.GetTable("notes").Patch(1, R(("stars", 9)));
        Sync(a); Sync(b);
        Assert.Equal(2, b.Datasets.GetTable("notes").Find(1)["stars"]);

        var (c, d) = Shared(ob: new SyncOptions { Conflicts = ConflictPolicy.LocalWins }, server: new SyncServer());
        c.Datasets.GetTable("notes").Patch(1, R(("stars", 2)));
        d.Datasets.GetTable("notes").Patch(1, R(("stars", 9)));
        Sync(c); Sync(d); Sync(c);
        Assert.Equal(9, c.Datasets.GetTable("notes").Find(1)["stars"]);

        // A rule: the higher rating wins; a delete loses to an edit.
        var rule = new SyncOptions
        {
            Conflicts = ConflictPolicy.Custom,
            Resolver = k => k.Local == null ? SyncResolution.TakeRemote : k.Remote == null ? SyncResolution.KeepLocal
                : (int)k.Local["stars"] >= (int)k.Remote["stars"] ? SyncResolution.KeepLocal : SyncResolution.TakeRemote
        };
        var server2 = new SyncServer();
        var e = Device(); var f = Device();
        Notes(e).Insert(R(("id", 1), ("title", "x"), ("stars", 1)));
        e.Sync.Track("notes", server2); Sync(e);
        f.Sync.Track("notes", server2, rule); f.Sync.SyncAsync("notes").Wait();
        e.Datasets.GetTable("notes").Patch(1, R(("stars", 7)));
        f.Datasets.GetTable("notes").Delete(1);
        Sync(e);
        Assert.Equal(1, Sync(f).Resolved);
        Assert.Equal(7, f.Datasets.GetTable("notes").Find(1)["stars"]);
    }

    [Fact]
    public void Partial_Sync_Of_Datasets_Workspaces_And_Artifacts()
    {
        var a = Device();
        Notes(a).Insert(R(("id", 1), ("title", "shared")));
        a.Datasets.CreateTable("scratch", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        a.Sync.Track("notes", _server);
        a.Sync.SyncAllAsync().Wait();
        Assert.Equal(new[] { "notes" }, _server.ListAsync(default).Result.Select(d => d.Name));   // untracked data never leaves

        // A workspace syncs on its own, under its own remote name.
        var ws = a.Workspaces.Fork("what-if");
        ws.Context.Datasets.GetTable("notes").Patch(1, R(("title", "what if")));
        ws.Context.Sync.Track("notes", _server, new SyncOptions { RemoteName = "ws/what-if/notes" });
        Sync(ws.Context);
        Assert.Contains("ws/what-if/notes", _server.ListAsync(default).Result.Select(d => d.Name));
        Assert.Equal("shared", a.Datasets.GetTable("notes").Find(1)["title"]);

        // Artifacts, chosen by name; changes on both sides are conflicts.
        a.Artifacts.SaveText("report.md", "# Q3");
        a.Artifacts.SaveText("private.txt", "mine");
        var r = a.Sync.SyncArtifactsAsync(_server, new[] { "report.md" }).Result;
        Assert.Equal(1, r.Pushed);
        Assert.Equal(new[] { "report.md" }, _server.ListArtifactsAsync(default).Result.Select(x => x.Name));
        var b = Device();
        Assert.Equal(1, b.Sync.SyncArtifactsAsync(_server).Result.Pulled);
        Assert.Equal("# Q3", b.Artifacts["report.md"].Text);
        a.Artifacts.SaveText("report.md", "# Q3 (a)");
        b.Artifacts.SaveText("report.md", "# Q3 (b)");
        Assert.Equal(1, a.Sync.SyncArtifactsAsync(_server, new[] { "report.md" }).Result.Pushed);
        Assert.Single(b.Sync.SyncArtifactsAsync(_server).Result.Conflicts);
        Assert.Equal(1, b.Sync.SyncArtifactsAsync(_server, policy: ConflictPolicy.RemoteWins).Result.Pulled);
        Assert.Equal("# Q3 (a)", b.Artifacts["report.md"].Text);
    }

    [Fact]
    public void Sync_State_Survives_A_Restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-sync-" + Guid.NewGuid().ToString("N"));
        var fs = new ManagedFileSystem(dir);
        var flaky = new FlakyProvider(_server);
        try
        {
            using (var a = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(fs, "store") }))
            {
                Notes(a).Insert(R(("id", 1), ("title", "before")));
                a.Sync.Track("notes", flaky);
                Sync(a);
                flaky.Online = false;
                a.Datasets.GetTable("notes").Patch(1, R(("title", "edited offline")));
                a.Datasets.GetTable("notes").Insert(R(("id", 2), ("title", "new offline")));
                Assert.Equal("offline", Sync(a).Status);
            }
            flaky.Online = true;
            using (var again = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(fs, "store") }))
            {
                again.Sync.Track("notes", flaky);
                Assert.Equal(2, again.Sync.Pending("notes"));
                Assert.Equal(2, Sync(again).Pushed);
            }
            var b = Device();
            b.Sync.Track("notes", _server);
            Sync(b);
            Assert.Equal("edited offline", b.Datasets.GetTable("notes").Find(1)["title"]);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Over_Http_The_Service_Authorizes_Each_Caller()
    {
        _server.IdentityProvider = new TokenIdentityProvider().Add("t-editor", new DataPrincipal("ed", new[] { "editor" })).Add("t-viewer", new DataPrincipal("vi", new[] { "viewer" }));
        _server.Policies.Add(new RolePolicy().Grant("editor", DataAction.Read).Grant("editor", DataAction.Write).Grant("viewer", DataAction.Read));
        var net = new FakeNetwork();
        net.Handler = req =>
        {
            var (status, body) = _server.Handle(req.Method, req.Url.Substring("https://sync".Length), req.Body == null ? null : Encoding.UTF8.GetString(req.Body),
                req.Headers.TryGetValue("Authorization", out var h) ? h : null);
            return FakeNetwork.Json(body, status);
        };
        HttpSyncProvider Client(string token)
        {
            var creds = new MemoryCredentials(); creds.Set("sync", token);
            var o = new ConnectionOptions { CredentialKey = "sync" }; o["url"] = "https://sync"; o["auth"] = "bearer";
            return new HttpSyncProvider(o, net, creds);
        }
        var a = Device();
        Notes(a).Insert(R(("id", 1), ("title", "hello")));
        a.Sync.Track("notes", Client("t-editor"));
        Assert.Equal(1, Sync(a).Pushed);

        var viewer = Device();
        viewer.Sync.Track("notes", Client("t-viewer"));
        Assert.Equal(1, Sync(viewer).Pulled);
        viewer.Datasets.GetTable("notes").Patch(1, R(("title", "vandalized")));
        Assert.Throws<AccessDeniedException>(() => Sync(viewer));                         // the service refuses; reported as such, not as "offline"

        var stranger = Device();
        stranger.Sync.Track("notes", Client("nope"));
        Assert.Throws<AccessDeniedException>(() => Sync(stranger));

        a.Artifacts.SaveText("r.txt", "x");
        Assert.Equal(1, a.Sync.SyncArtifactsAsync(Client("t-editor")).Result.Pushed);
        Assert.Equal("x", Encoding.UTF8.GetString(Client("t-viewer").GetArtifactAsync("r.txt", default).Result));
    }

    [Fact]
    public void The_Server_State_Can_Be_Saved_And_Restored()
    {
        var a = Device();
        Notes(a).Insert(R(("id", 1), ("title", "kept")));
        a.Sync.Track("notes", _server);
        Sync(a);
        var copy = new SyncServer();
        copy.Import(JsonNode.Parse(_server.Export().ToJson()));
        var b = Device();
        b.Sync.Track("notes", copy);
        Sync(b);
        Assert.Equal("kept", b.Datasets.GetTable("notes").Find(1)["title"]);
    }
}
