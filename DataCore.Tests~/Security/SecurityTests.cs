using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AroAro.DataCore;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Workspaces;
using DataCore.Tests.Connectivity;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Security;

/// <summary>CHECKLIST P8 (security): 19-01, 19-02, 19-04, 19-06, 19-08, 19-09, 19-13, 19-14, 20-13, 24-14.</summary>
public class SecurityTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static readonly DataPrincipal Analyst = new("ana", new[] { "analyst" });
    private static readonly DataPrincipal Hr = new("hr", new[] { "hr", "analyst" });
    private static readonly DataPrincipal Admin = new("root", new[] { "admin" });

    public SecurityTests()
    {
        var staff = _ctx.Datasets.CreateTable("staff", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String)
            .Add(new Field("salary", DataType.Decimal).WithRole(FieldRoles.Sensitive)).Add(new Field("email", DataType.String).WithRole(FieldRoles.Sensitive).AsUnique()).Build());
        staff.Insert(R(("id", 1), ("name", "Ada"), ("salary", 120_000m), ("email", "ada@x.org")));
        staff.Insert(R(("id", 2), ("name", "Bo"), ("salary", 80_000m), ("email", "bo@x.org")));
        _ctx.Security.AddPolicy(new RolePolicy()
            .Grant("analyst", DataAction.Read).Grant("analyst", DataAction.Execute, "operator", "describe")
            .Grant("hr", DataAction.ReadSensitive, "dataset", "staff").Grant("hr", DataAction.Write, "dataset", "staff").Grant("hr", DataAction.Export, "dataset", "staff")
            .GrantAll("admin").GrantAll("application"));
    }

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Roles_Control_Datasets_Fields_And_Operations()
    {
        using (_ctx.Security.As(Analyst))
        {
            var r = _ctx.Queries.Execute(Query.From("staff").OrderBy("id").Plan);
            Assert.Equal("Ada", r[0, "name"]);
            Assert.Null(r[0, "salary"]);                                                    // masked
            Assert.Contains("masked: salary, email", _ctx.Queries.Explain(Query.From("staff").Plan));
            // Filters and aggregates cannot probe hidden values either.
            Assert.Equal(0, _ctx.Queries.Execute(Query.From("staff").Where("salary", Greater, 100_000m).Plan).Count);
            Assert.Null(_ctx.Queries.Execute(Query.From("staff").Aggregate(Agg.Sum("salary", "total")).Plan)[0, "total"]);
            var denied = Assert.Throws<AccessDeniedException>(() => _ctx.Datasets.GetTable("staff").Patch(1, R(("name", "x"))));
            Assert.Equal("access_denied", denied.Code);
            Assert.Throws<AccessDeniedException>(() => _ctx.Datasets.CreateTable("mine", Schema.Builder().Key("id", DataType.Int32).Build()));
            Assert.Throws<AccessDeniedException>(() => _ctx.Datasets.Drop("staff"));
            Assert.Throws<AccessDeniedException>(() => _ctx.Jobs.Run("normalize", new Dictionary<string, OperatorInput> { ["input"] = "staff" }, new Dictionary<string, object> { ["fields"] = new[] { "id" } }));
            Assert.NotNull(_ctx.Jobs.RunAndWait("describe", new Dictionary<string, OperatorInput> { ["input"] = "staff" }));
            Assert.Throws<AccessDeniedException>(() => _ctx.Workspaces.Fork("mine"));
            Assert.Throws<AccessDeniedException>(() => DataProject.Save(_ctx, "x.dcproject", fileSystem: new ManagedFileSystem(Path.GetTempPath())));
        }
        using (_ctx.Security.As(Hr))
        {
            Assert.Equal(120_000m, _ctx.Queries.Execute(Query.From("staff").Where("id", Equal, 1).Plan)[0, "salary"]);
            _ctx.Datasets.GetTable("staff").Patch(2, R(("salary", 85_000m)));
        }
    }

    [Fact]
    public void Sensitive_Values_Never_Appear_In_Errors_And_Agents_Respect_Policy()
    {
        using (_ctx.Security.As(Hr))
        {
            var ex = Assert.Throws<ConstraintViolationException>(() => _ctx.Datasets.GetTable("staff").Insert(R(("id", 3), ("name", "C"), ("salary", 1m), ("email", "ada@x.org"))));
            Assert.DoesNotContain("ada@x.org", ex.Message);
        }
        using (_ctx.Security.As(Analyst))
        {
            var tb = new AgentToolbox(_ctx);
            var rows = tb.Invoke("execute_query", JsonNode.Object().Set("plan", Query.From("staff").Plan.ToJson()));
            Assert.True(rows["rows"].Items.All(r => r["salary"].IsNull));
            var export = JsonNode.Parse(tb.InvokeJson("export_result", JsonNode.Object().Set("plan", Query.From("staff").Plan.ToJson()).ToJson()));
            Assert.Equal("access_denied", export["error"]["code"].AsString());       // controlled export
        }
    }

    [Fact]
    public void Everything_Of_Consequence_Is_Audited()
    {
        using (_ctx.Security.As(Hr)) _ctx.Datasets.GetTable("staff").Patch(1, R(("name", "Ada L.")));
        using (_ctx.Security.As(Analyst)) Assert.ThrowsAny<AccessDeniedException>(() => _ctx.Datasets.GetTable("staff").Patch(1, R(("name", "z"))));
        var log = _ctx.Security.AuditLog;
        Assert.Contains(log, e => e.Principal == "hr" && e.Action == DataAction.Write && e.Allowed);
        Assert.Contains(log, e => e.Principal == "ana" && e.Action == DataAction.Write && !e.Allowed);
        var t = _ctx.Security.ExportAudit();
        Assert.Equal(log.Count, t.Count - 0 + (t.Count - log.Count));                     // the export itself is audited after the snapshot
        Assert.True(t.Count >= log.Count);
        Assert.True(_ctx.Queries.Execute(Query.From("_audit").Where("allowed", Equal, false).Plan).Count >= 1);
    }

    [Fact]
    public void Views_Compute_As_The_Principal_That_Defined_Them()
    {
        AroAro.DataCore.Reactive.DataView view;
        using (_ctx.Security.As(Analyst)) view = _ctx.Views.Define("payroll", Query.From("staff").Aggregate(Agg.Sum("salary", "total")).Plan);
        using (_ctx.Security.As(Hr))
        {
            _ctx.Datasets.GetTable("staff").Patch(2, R(("salary", 90_000m)));            // HR's write triggers the recompute …
            Assert.Null(view.Result[0, "total"]);                                         // … still with the analyst's rights
        }
    }

    private sealed class Untrusted : OperatorBase
    {
        public static int LocalRuns;
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "vendor_score", Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
            Backends = new[] { "managed", "remote:isolated" }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            Interlocked.Increment(ref LocalRuns);
            var t = c.Table("input");
            return OperatorResult.Single("output", new RowSet(Schema.Builder().Add("n", DataType.Int64).Build(), new List<object[]> { new object[] { (long)t.Count } }));
        }
    }

    [Fact]
    public void Untrusted_Operators_Run_Only_In_Isolation_And_Servers_Enforce_Their_Own_Policy()
    {
        // The "remote" side: its own context, identity provider and policy.
        using var server = DataContext.Create();
        server.Operators.Register(new Untrusted());
        server.Security.AddPolicy(new RolePolicy().Grant("partner", DataAction.Execute, "operator", "vendor_score"));
        var gateway = new GatewayServer(server) { IdentityProvider = new TokenIdentityProvider().Add("good-token", new DataPrincipal("svc", new[] { "partner" })).Add("weak-token", new DataPrincipal("guest")) };
        var net = new FakeNetwork();
        net.Handler = req =>
        {
            var (status, body) = gateway.Handle(req.Method, req.Url.Substring("https://iso".Length), req.Body == null ? null : Encoding.UTF8.GetString(req.Body),
                req.Headers.TryGetValue("Authorization", out var a) ? a : null);
            return FakeNetwork.Json(body, status);
        };
        var creds = new MemoryCredentials();
        creds.Set("iso", "good-token");
        var options = new ConnectionOptions { CredentialKey = "iso" }; options["url"] = "https://iso"; options["auth"] = "bearer";
        var executor = new GatewayOperatorExecutor("remote:isolated", options, net, creds);

        using var client = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(compute: new IComputeProvider[] { executor }, network: net, credentials: creds) });
        var t = client.Datasets.CreateTable("rows", Schema.Builder().Key("id", DataType.Int32).Build());
        t.InsertMany(Enumerable.Range(1, 7).Select(i => (IDictionary<string, object>)R(("id", i))));
        client.Operators.Register(new Untrusted());
        client.Security.RequireIsolationForUntrusted = true;
        Untrusted.LocalRuns = 0;
        var job = client.Jobs.Run("vendor_score", new Dictionary<string, OperatorInput> { ["input"] = "rows" });
        Assert.Equal("remote:isolated", job.Backend);
        Assert.Equal(7L, job.Wait().Table("output")[0, "n"]);
        Assert.Equal(1, Untrusted.LocalRuns);                                            // the one run happened in the server's context
        Assert.Throws<CapabilityNotSupportedException>(() => client.Queries.Execute(Query.Of(new ComputeNode("vendor_score",
            new Dictionary<string, PlanNode> { ["input"] = new ScanNode("rows") }, JsonNode.Object())).Plan));

        // Client-side policy allows, but the server refuses this caller: reported as a permission error.
        creds.Set("iso", "weak-token");
        var refused = client.Jobs.Run("vendor_score", new Dictionary<string, OperatorInput> { ["input"] = "rows" });
        var err = Assert.ThrowsAny<Exception>(() => refused.Wait());
        Assert.IsType<AccessDeniedException>(err is AggregateException ag ? ag.InnerException : err);
        creds.Set("iso", "nonsense");
        Assert.ThrowsAny<Exception>(() => client.Jobs.Run("vendor_score", new Dictionary<string, OperatorInput> { ["input"] = "rows" }).Wait());

        // Without an isolated executor, untrusted operators do not run at all.
        using var plain = DataContext.Create();
        plain.Datasets.CreateTable("rows", Schema.Builder().Key("id", DataType.Int32).Build());
        plain.Operators.Register(new Untrusted());
        plain.Security.RequireIsolationForUntrusted = true;
        Assert.Throws<CapabilityNotSupportedException>(() => plain.Jobs.Run("vendor_score", new Dictionary<string, OperatorInput> { ["input"] = "rows" }));
        plain.Security.Trust("vendor_score");
        Assert.NotNull(plain.Jobs.RunAndWait("vendor_score", new Dictionary<string, OperatorInput> { ["input"] = "rows" }));
    }

    [Fact]
    public void Write_Back_Needs_An_Explicit_Command_And_Permission()
    {
        var src = _ctx.Sources.Register("crm", new ArrayConnector().Add("crm", Schema.Builder().Add("id", DataType.Int32).Build(), new List<object[]>()),
            new SourceOptions { AllowWrite = true });
        var ex = Assert.ThrowsAny<Exception>(() => src.WriteAsync(Schema.Builder().Add("id", DataType.Int32).Build(), new[] { new object[] { 1 } }).GetAwaiter().GetResult());
        Assert.IsType<CapabilityNotSupportedException>(ex);                              // the array connector cannot write …
        using (_ctx.Security.As(Analyst))
            Assert.Throws<AccessDeniedException>(() => src.WriteAsync(Schema.Builder().Add("id", DataType.Int32).Build(), new[] { new object[] { 1 } }).GetAwaiter().GetResult());
    }

    [Fact]
    public void Sign_In_Through_An_Identity_Provider()
    {
        _ctx.Security.IdentityProvider = new TokenIdentityProvider().Add("t-ana", Analyst);
        using (_ctx.Security.SignIn("t-ana")) Assert.Equal("ana", _ctx.Security.Current.Id);
        Assert.Equal("application", _ctx.Security.Current.Id);
        Assert.Throws<AccessDeniedException>(() => _ctx.Security.SignIn("bad"));
    }

    [Fact]
    public void Sensitive_Values_Do_Not_Leak_Through_Profiles_Validation_Or_Sync()
    {
        using (_ctx.Security.As(Analyst))
        {
            var p = _ctx.Profiles.Get("staff");
            Assert.Equal(true, p["salary"].Metrics["masked"]);
            Assert.DoesNotContain("ada@x.org", p.ToJson().ToJson());
            Assert.Contains("name", p.ToJson().ToJson());
        }
        using (_ctx.Security.As(Hr)) Assert.True(_ctx.Profiles.Get("staff")["salary"].Metrics.ContainsKey("max"));   // allowed: full statistics

        _ctx.Validation.Add(AroAro.DataCore.Quality.ValidationRule.Pattern("staff", "email", "[a-z]+@y[.]org"));
        var report = _ctx.Validation.Run("staff", reportDataset: null);
        Assert.NotEmpty(report.Issues);
        Assert.All(report.Issues.Where(i => i.Field == "email"), i => { Assert.Null(i.Value); Assert.DoesNotContain("@", i.Message); });

        // Sync: exporting a table with sensitive fields needs the right to read them.
        using var device = DataContext.Create();
        var people = device.Datasets.CreateTable("people", Schema.Builder().Key("id", DataType.Int32).Add(new Field("ssn", DataType.String).WithRole(FieldRoles.Sensitive)).Build());
        people.Insert(R(("id", 1), ("ssn", "123")));
        device.Security.AddPolicy(new RolePolicy().GrantAll("application")
            .Grant("syncer", DataAction.Read).Grant("syncer", DataAction.Write).Grant("syncer", DataAction.Create).Grant("syncer", DataAction.Export));
        var server = new AroAro.DataCore.Sync.SyncServer();
        device.Sync.Track("people", server);
        using (device.Security.As(new DataPrincipal("s", new[] { "syncer" })))
            Assert.ThrowsAny<AccessDeniedException>(() => device.Sync.SyncAsync("people").GetAwaiter().GetResult());
        Assert.Empty(server.ListAsync(default).Result);                                               // nothing left the device
        Assert.Equal(1, device.Sync.SyncAsync("people").GetAwaiter().GetResult().Pushed);              // the application may
    }
}
