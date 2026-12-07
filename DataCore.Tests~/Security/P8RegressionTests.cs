using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Sync;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Security;

public class P8RegressionTests
{
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static readonly DataPrincipal Mgr = new("mgr", new[] { "mgr" });
    private static readonly DataPrincipal Root = new("root", new[] { "admin" });

    private static DataContext Secured()
    {
        var ctx = DataContext.Create();
        var staff = ctx.Datasets.CreateTable("staff", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String)
            .Add(new Field("salary", DataType.Decimal).WithRole(FieldRoles.Sensitive)).Build());
        staff.Insert(R(("id", 1), ("name", "Ada"), ("salary", 120_000m)));
        ctx.Security.AddPolicy(new RolePolicy().Grant("mgr", DataAction.Read).Grant("mgr", DataAction.ManageWorkspace).GrantAll("admin").GrantAll("application"));
        return ctx;
    }

    // 1. Fork copies sensitive data into a context that has no policies.
    [Fact]
    public void Fork_By_Principal_Without_ReadSensitive_Does_Not_Expose_Salary()
    {
        using var ctx = Secured();
        using (ctx.Security.As(Mgr))
        {
            Workspace ws = null;
            try { ws = ctx.Workspaces.Fork("f"); } catch (AccessDeniedException) { return; }   // refusing is acceptable
            var r = ws.Context.Queries.Execute(Query.From("staff").Plan);
            Assert.Null(r[0, "salary"]);
        }
    }

    // 2. Merge from a workspace writes into the root without a Write grant.
    [Fact]
    public void Merge_Into_Root_Requires_Write_On_Datasets()
    {
        using var ctx = Secured();
        using (ctx.Security.As(Mgr))
        {
            Workspace ws;
            try { ws = ctx.Workspaces.Fork("f"); } catch (AccessDeniedException) { return; }
            try { ws.Context.Datasets.GetTable("staff").Patch(1, R(("name", "HACKED"))); }   // workspaces share the base's rules: no Write, no edit
            catch (AccessDeniedException) { }
            try { ws.MergeIntoBase(); } catch (AccessDeniedException) { }
        }
        Assert.Equal("Ada", ctx.Datasets.GetTable("staff").Find(1)["name"]);
    }

    // 3. A view defined by a privileged principal serves sensitive values to others.
    [Fact]
    public void View_Result_Is_Masked_For_Reader_Without_ReadSensitive()
    {
        using var ctx = Secured();
        using (ctx.Security.As(Root)) ctx.Views.Define("v_staff", Query.From("staff").Plan);
        using (ctx.Security.As(Mgr))
        {
            var r = ctx.Queries.Execute(Query.From("v_staff").Plan);
            Assert.Null(r[0, "salary"]);
        }
    }

    // 4. Local edit while a push is in flight must still be sent later.
    private sealed class EditDuringPush : ISyncProvider
    {
        private readonly ISyncProvider _inner; public Action OnPushed;
        public EditDuringPush(ISyncProvider i) { _inner = i; }
        public string Name => "edit";
        public Task<IReadOnlyList<SyncDatasetInfo>> ListAsync(CancellationToken ct) => _inner.ListAsync(ct);
        public Task<SyncPage> PullAsync(string d, long s, string c, int p, CancellationToken ct) => _inner.PullAsync(d, s, c, p, ct);
        public async Task<SyncPushResult> PushAsync(string d, JsonNode schema, IReadOnlyList<SyncPush> ch, CancellationToken ct)
        { var r = await _inner.PushAsync(d, schema, ch, ct); var a = OnPushed; OnPushed = null; a?.Invoke(); return r; }
    }

    private static DataTable Notes(DataContext c) => c.Datasets.CreateTable("notes", Schema.Builder().Key("id", DataType.Int32).Add("title", DataType.String).Build());

    [Fact]
    public async Task Edit_Made_While_Push_Is_In_Flight_Is_Not_Lost()
    {
        var server = new SyncServer();
        using var a = DataContext.Create();
        var t = Notes(a); t.Insert(R(("id", 1), ("title", "v1")));
        var p = new EditDuringPush(server);
        a.Sync.Track("notes", p);
        p.OnPushed = () => t.Patch(1, R(("title", "v2")));
        await a.Sync.SyncAsync("notes");
        await a.Sync.SyncAsync("notes");
        using var b = DataContext.Create();
        b.Sync.Track("notes", server);
        await b.Sync.SyncAsync("notes");
        Assert.Equal("v2", b.Datasets.GetTable("notes").Find(1)["title"]);
        Assert.Equal(0, a.Sync.Pending("notes"));
    }

    // 5. Unseen tombstone + composite keys.
    [Fact]
    public async Task Composite_Keys_And_Foreign_Tombstones_Sync_Correctly()
    {
        var server = new SyncServer();
        Schema S() => Schema.Builder().Key("a", DataType.Int32).Key("b", DataType.String).Add("v", DataType.Int32).Build();
        using var a = DataContext.Create(); using var b = DataContext.Create();
        var ta = a.Datasets.CreateTable("c", S());
        ta.Insert(R(("a", 1), ("b", "x"), ("v", 1))); ta.Insert(R(("a", 1), ("b", "y"), ("v", 2))); ta.Insert(R(("a", 2), ("b", "x"), ("v", 3)));
        a.Sync.Track("c", server); await a.Sync.SyncAsync("c");
        ta.Delete(1, "y"); await a.Sync.SyncAsync("c");
        b.Sync.Track("c", server); var res = await b.Sync.SyncAsync("c");
        Assert.Equal("ok", res.Status);
        var tb = b.Datasets.GetTable("c");
        Assert.Equal(2, tb.Count);
        Assert.Null(tb.Find(1, "y"));
        tb.Patch(new object[] { 2, "x" }, R(("v", 30)));
        await b.Sync.SyncAsync("c"); await a.Sync.SyncAsync("c");
        Assert.Equal(30, ta.Find(2, "x")["v"]);
    }

    // 6. A configuration mistake must surface, not look like "offline".
    [Fact]
    public async Task Custom_Policy_Without_Resolver_Is_Not_Reported_As_Offline()
    {
        var server = new SyncServer();
        using var a = DataContext.Create(); using var b = DataContext.Create();
        var ta = Notes(a); ta.Insert(R(("id", 1), ("title", "o")));
        a.Sync.Track("notes", server, new SyncOptions { Conflicts = AroAro.DataCore.Sync.ConflictPolicy.Custom });
        await a.Sync.SyncAsync("notes");
        b.Sync.Track("notes", server); await b.Sync.SyncAsync("notes");
        b.Datasets.GetTable("notes").Patch(1, R(("title", "b"))); await b.Sync.SyncAsync("notes");
        ta.Patch(1, R(("title", "a")));
        SyncResult r = null; Exception thrown = null;
        try { r = await a.Sync.SyncAsync("notes"); } catch (Exception e) { thrown = e; }
        Assert.True(thrown != null || r.Status != "offline", "InvalidOperationException swallowed as offline: " + r?.Error);
    }

    // 7. Server policies must not fail open when no identity provider is configured.
    [Fact]
    public void SyncServer_With_Policies_But_No_IdentityProvider_Does_Not_Allow_Anonymous()
    {
        var s = new SyncServer(); s.Policies.Add(new RolePolicy());   // grants nothing
        var (status, _) = s.Handle("POST", "/sync/x", "{\"schema\":{},\"changes\":[{\"key\":\"[1]\",\"values\":null,\"base\":0}]}");
        Assert.NotEqual(200, status);
    }

    // 8. Storage server derives authorization from what the commit touches, not from client-supplied 'expected'.
    private sealed class TokenId : IIdentityProvider { public DataPrincipal Authenticate(string c) => c == "Bearer t" ? new DataPrincipal("u", new[] { "u" }) : null; }
    [Fact]
    public void StorageServer_Authorizes_Writes_Even_When_Expected_Omits_The_Dataset()
    {
        var s = new StorageServer { IdentityProvider = new TokenId() };
        s.Policies.Add(new RolePolicy().Grant("u", DataAction.Read));      // may read, never write
        var body = "{\"transaction\":\"t\",\"expected\":{},\"catalog\":[{\"id\":\"d1\",\"name\":\"secret\",\"kind\":\"table\",\"version\":1,\"definition\":null}],\"dropped\":[],"
                 + "\"writes\":[{\"dataset\":\"d1\",\"collection\":\"rows\",\"truncate\":false,\"upserts\":{\"1\":{\"x\":1}},\"deletes\":[]}]}";
        var (status, _) = s.Handle("POST", "/storage/commit", body, "Bearer t");
        Assert.Equal(403, status);
    }

    // 9. Two creators of the same dataset name (different ids) must not both be accepted.
    [Fact]
    public void StorageServer_Rejects_Second_Dataset_With_Same_Name()
    {
        var s = new StorageServer();
        string Body(string id) => "{\"transaction\":\"t\",\"expected\":{\"" + id + "\":null},\"catalog\":[{\"id\":\"" + id + "\",\"name\":\"same\",\"kind\":\"table\",\"version\":1,\"definition\":null}],\"dropped\":[],\"writes\":[]}";
        Assert.Equal(200, s.Handle("POST", "/storage/commit", Body("d1")).Status);
        Assert.NotEqual(200, s.Handle("POST", "/storage/commit", Body("d2")).Status);
    }

    // 10. ColumnBatch.Values must return values "as they are" (decimal stays decimal, int stays int).
    [Fact]
    public void ColumnBatch_Values_Preserve_Decimal_And_Int32()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("d", DataType.Decimal).Add("n", DataType.Int32).Build());
        t.Insert(R(("id", 1), ("d", 12345678901234567.891m), ("n", 7))); t.Insert(R(("id", 2), ("d", null), ("n", null)));
        var b = ctx.Queries.Stream(Query.From("t").OrderBy("id").Plan).ColumnBatches().First();
        Assert.Equal(12345678901234567.891m, b.Values("d")[0]);
        Assert.Null(b.Values("d")[1]);
        Assert.Equal(7, b.Values("n")[0]);
    }

    // 11. Legacy Skip/Limit arithmetic.
    [Fact]
    public void Legacy_Skip_Limit_Arithmetic()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        for (int i = 1; i <= 10; i++) t.Insert(R(("id", i)));
        var q = t.AsTabularQuery();
        Assert.Equal(new[] { 3, 4, 5 }, q.OrderBy("id").Limit(5).Skip(2).ToDictionaries().Select(d => (int)d["id"]));
        Assert.Equal(new[] { 3, 4 }, q.OrderBy("id").Skip(2).Limit(2).ToDictionaries().Select(d => (int)d["id"]));
        Assert.Equal(new[] { 6, 7, 8, 9, 10 }, q.OrderBy("id").Skip(2).Skip(3).ToDictionaries().Select(d => (int)d["id"]));
        // A negative Skip must not enlarge the window.
        Assert.Equal(5, q.OrderBy("id").Limit(5).Skip(-3).Count());
    }

    // 12. Equal values must have equal hashes and consistent comparisons across numeric representations.
    [Fact]
    public void Numeric_Equality_And_Hash_Agree_Across_Types()
    {
        var c = ValueEqualityComparer.Instance;
        var vals = new object[] { 0, 0L, 0.0, 0m, -0.0, 5, 5L, 5.0, 5m, (short)5, 1L << 53, (double)(1L << 53), (decimal)(1L << 53), long.MaxValue, 0.1, 0.1m, double.NaN };
        foreach (var a in vals) foreach (var b in vals)
        {
            bool eq = c.Equals(a, b);
            Assert.Equal(eq, c.Equals(b, a));
            if (eq) Assert.True(c.GetHashCode(a) == c.GetHashCode(b), $"{a} ({a.GetType().Name}) == {b} ({b.GetType().Name}) but hashes differ");
            if (eq) Assert.Equal(0, DataValues.Compare(a, b));
            Assert.Equal(Math.Sign(DataValues.Compare(a, b)), -Math.Sign(DataValues.Compare(b, a)));
        }
        var d1 = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromHours(2)); var d2 = d1.ToUniversalTime();
        Assert.True(c.Equals(d1, d2)); Assert.Equal(c.GetHashCode(d1), c.GetHashCode(d2));
    }

    // 13. Pending() must not scan the whole key table.
    [Fact]
    public void Sync_Pending_Is_Not_Linear_In_Tracked_Keys()
    {
        var server = new SyncServer();
        using var a = DataContext.Create();
        var t = Notes(a);
        for (int i = 1; i <= 20000; i++) t.Insert(R(("id", i), ("title", "x")));
        a.Sync.Track("notes", server);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) a.Sync.Pending("notes");
        Assert.True(sw.ElapsedMilliseconds < 1000, $"100 Pending calls took {sw.ElapsedMilliseconds} ms");
    }

    // 14. Change feed must not hand sensitive values to a reader who may not see them.
    [Fact]
    public void Change_Feed_Does_Not_Leak_Sensitive_Values_To_Restricted_Subscriber()
    {
        using var ctx = Secured();
        object seen = "none";
        using (ctx.Security.As(Mgr)) ctx.Changes.Subscribe(cs => { foreach (var c in cs.Changes) seen = c.After?["salary"]; }, "staff");
        using (ctx.Security.As(Root)) ctx.Datasets.GetTable("staff").Patch(1, R(("salary", 1m)));
        Assert.Null(seen);
    }
}
