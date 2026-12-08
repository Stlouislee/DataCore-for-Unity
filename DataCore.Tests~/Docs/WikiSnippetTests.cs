using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Quality;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Streaming;
using AroAro.DataCore.Sync;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Docs;

/// <summary>The recipes in Documentation~/wiki/Usage-Guides.md, kept compiling and running.</summary>
public class WikiSnippetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-wiki-" + Guid.NewGuid().ToString("N"));
    public WikiSnippetTests() { Directory.CreateDirectory(_dir); File.WriteAllText(Path.Combine(_dir, "sales.csv"), "id,region,amount\n1,North,120\n2,South,80\n3,North,45\n"); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Importing_And_Connecting_Data()
    {
        var folder = _dir;
        // ── wiki: Import a file / keep a reference ──
        using var dc = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(folder)) });
        dc.Sources.Register("sales", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "sales.csv", Key = new[] { "id" } });
        dc.Sources.Register("sales_live", new FileConnector(), new SourceOptions { Mode = SourceMode.Reference, Dataset = "sales.csv" });
        // ────
        Assert.Equal(3, dc.Datasets.GetTable("sales").Count);
        Assert.Equal(3, dc.Queries.Execute(Query.From("sales_live").Plan).Count);
    }

    [Fact]
    public async Task Connecting_A_Sql_Database()
    {
        var cs = $"Data Source={Path.Combine(_dir, "shop.sqlite")}";
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE orders (id INTEGER PRIMARY KEY, qty INTEGER NOT NULL, version INTEGER NOT NULL DEFAULT 1); INSERT INTO orders (id, qty) VALUES (1, 2);";
            cmd.ExecuteNonQuery();
        }
        Func<System.Data.Common.DbConnection> connect = () => new Microsoft.Data.Sqlite.SqliteConnection(cs);
        var dialect = SqlDialect.Sqlite;
        using var dc = DataContext.Create();
        // ── wiki: Connect a SQL database ──
        var options = new ConnectionOptions { Timeout = TimeSpan.FromSeconds(30) };
        options["version_field"] = "version";
        var orders = dc.Sources.Register("orders", new SqlConnector(connect, dialect), new SourceOptions
        {
            Mode = SourceMode.Synchronization, Dataset = "orders", Key = new[] { "id" }, AllowWrite = true, Connection = options
        });
        dc.Datasets.GetTable("orders").Patch(1L, new Dictionary<string, object> { ["qty"] = 5L });
        await orders.PushChangesAsync();
        // ────
        var row = dc.Datasets.GetTable("orders").Records.Single();
        Assert.Equal((5L, 2L), ((long)row["qty"], (long)row["version"]));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void Querying_Three_Ways()
    {
        using var dc = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(_dir)) });
        dc.Sources.Register("sales", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "sales.csv", Key = new[] { "id" } });
        // ── wiki: Query ──
        var byRegion = Query.From("sales").GroupBy("region").Aggregate(Agg.Sum("amount", "total")).OrderBy("region");
        var a = dc.Queries.Execute(byRegion.Plan);
        var b = dc.Queries.ExecuteSql("SELECT region, SUM(amount) AS total FROM sales GROUP BY region ORDER BY region");
        var c = dc.Queries.Execute(PlanNode.FromJson(JsonNode.Parse(byRegion.Plan.ToJsonText())));
        Console.WriteLine(dc.Queries.Explain(byRegion.Plan));
        var diagnosis = dc.Queries.Diagnose(byRegion.Plan);       // plan, per-operator timings, or the error and where
        // ────
        Assert.Equal(a.Column("total"), b.Column("total"));
        Assert.Equal(a.Column("total"), c.Column("total"));
        Assert.True(diagnosis.Succeeded);
    }

    private sealed class Doubler : OperatorBase
    {
        // ── wiki: Write an operator ──
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "double_values", Domain = "example", Description = "Doubles a numeric field.",
            Inputs = new[] { new PortDescriptor("input", PortKind.Table) },
            Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
            Parameters = new[] { new OperatorParameter("field", DataType.String, "Numeric field", true) }
        };

        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> inputs, IReadOnlyDictionary<string, object> p) => inputs["input"];

        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var t = c.Table("input");
            int i = t.Index(c.Param<string>("field"));
            var rows = t.Rows.Select(r => { var x = (object[])r.Clone(); if (x[i] != null) x[i] = TypeRules.ToDouble(x[i]) * 2; return x; }).ToList();
            return OperatorResult.Single("output", new RowSet(t.Schema, rows));
        }
        // ────
    }

    [Fact]
    public async Task Operators_Jobs_And_Dataflows()
    {
        using var dc = DataContext.Create();
        var t = dc.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int32).Add("v", DataType.Float64).Build());
        t.Insert(new Dictionary<string, object> { ["id"] = 1, ["v"] = 2.0 });
        // ── wiki: Run operators ──
        dc.Operators.Register(new Doubler());
        var job = dc.Jobs.Run("double_values", new Dictionary<string, OperatorInput> { ["input"] = "m" },
            new Dictionary<string, object> { ["field"] = "v" });
        job.Changed += j => Console.WriteLine($"{j.Status} {j.Progress:P0}");
        var output = (await job.Task).Table("output");
        var doubled = dc.Views.Define("doubled", new ComputeNode("double_values",
            new Dictionary<string, PlanNode> { ["input"] = new ScanNode("m") }, JsonNode.Parse("{\"field\":\"v\"}")));
        // ────
        Assert.Equal(4.0, output[0, "v"]);
        Assert.Equal(4.0, doubled.Result[0, "v"]);
    }

    private sealed class SlowSum : SlicedOperatorBase
    {
        // ── wiki: Heavy compute on WebGL (sliced operator) ──
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "slow_sum", Inputs = new[] { new PortDescriptor("input", PortKind.Table) },
            Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
            Parameters = new[] { new OperatorParameter("field", DataType.String, required: true) }
        };

        protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
        {
            var t = c.Table("input");
            int i = t.Index(c.Param<string>("field"));
            double sum = 0;
            for (int r = 0; r < t.Count; r++)
            {
                if (t.Rows[r][i] != null) sum += TypeRules.ToDouble(t.Rows[r][i]);
                if (c.Slicer.Tick()) { c.Report((double)r / t.Count); yield return null; }   // the frame may end here
            }
            var schema = Schema.Builder().Add("sum", DataType.Float64).Build();
            yield return OperatorResult.Single("output", new RowSet(schema, new List<object[]> { new object[] { sum } }));
        }
        // ────
    }

    [Fact]
    public async Task Heavy_Compute_On_WebGL()
    {
        using var dc = DataContext.Create();
        var t = dc.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("customer", DataType.String).Add("amount", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(0, 20_000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = i, ["customer"] = "c" + (i % 7), ["amount"] = i * 0.5 }));
        dc.Operators.Register(new SlowSum());
        var job = dc.Jobs.Run("slow_sum", new Dictionary<string, OperatorInput> { ["input"] = "orders" }, new Dictionary<string, object> { ["field"] = "amount" },
            new ExecutionOptions { Cooperative = true });
        while (!job.Task.IsCompleted) AroAro.DataCore.Reactive.DataCoreFrameLoop.Pump(TimeSpan.FromTicks(1));   // what the Unity host does every frame
        Assert.Equal(Enumerable.Range(0, 20_000).Sum(i => i * 0.5), (await job.Task).Table("output")[0, "sum"]);
        Assert.True(job.Slices > 1);

        // ── wiki: Heavy compute on WebGL (DuckDB) — with a worker double in place of WebWorkerExecutor ──
        var workers = new ArrowWorkerExecutor("duckdb-native", new DataCore.Tests.Compute.DuckDbProviderTests.NativeDuckDbWorker());
        var duck = new DuckDbExecutionProvider(dc, workers);
        var rows = await duck.QueryAsync(Query.From("orders").GroupBy("customer").Aggregate(Agg.Sum("amount", "total")));
        // ────
        Assert.Equal(7, rows.Count);
    }

    [Fact]
    public void Workspaces_Projects_Streams_Sync_Security_Quality()
    {
        using var dc = DataContext.Create();
        var t = dc.Datasets.CreateTable("people", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String)
            .Add(new Field("salary", DataType.Decimal).WithRole(FieldRoles.Sensitive)).Build());
        t.Insert(new Dictionary<string, object> { ["id"] = 1, ["name"] = "Ada", ["salary"] = 100m });

        // ── wiki: Workspaces ──
        var ws = dc.Workspaces.Fork("raise");
        ws.Checkpoint("before");
        ws.Context.Datasets.GetTable("people").Patch(1, new Dictionary<string, object> { ["salary"] = 110m });
        Console.WriteLine(ws.CompareToBase().Summary);
        ws.Rollback("before");
        // ────

        // ── wiki: Projects across devices ──
        byte[] archive = ProjectExchange.Pack(dc);
        using (var elsewhere = ProjectExchange.Unpack(archive)) Assert.Equal(1, elsewhere.Datasets.GetTable("people").Count);
        // ────

        // ── wiki: Streams ──
        var ticks = dc.Streams.Create("ticks", Schema.Builder().Add("sensor", DataType.String).Add("at", DataType.Timestamp).Add("v", DataType.Float64).Build(),
            new StreamOptions { EventTimeField = "at", Retention = TimeSpan.FromHours(1) });
        ticks.TryAppend(new Dictionary<string, object> { ["sensor"] = "s1", ["at"] = DateTimeOffset.UtcNow, ["v"] = 1.5 });
        ticks.Process();                                     // also runs by itself on the scheduler
        // ────
        Assert.Equal(1, dc.Datasets.GetTable("ticks").Count);

        // ── wiki: Sync ──
        var service = new SyncServer();                      // or new HttpSyncProvider(options, network)
        dc.Sync.Track("people", service, new SyncOptions { Conflicts = AroAro.DataCore.Sync.ConflictPolicy.Merge });
        SyncResult r = dc.Sync.SyncAsync("people").GetAwaiter().GetResult();   // Status "offline" when the service is unreachable
        // ────
        Assert.Equal(1, r.Pushed);

        // ── wiki: Security ──
        dc.Security.AddPolicy(new RolePolicy()
            .Grant("analyst", DataAction.Read)
            .Grant("hr", DataAction.Read).Grant("hr", DataAction.ReadSensitive)
            .GrantAll("application"));
        using (dc.Security.As(new DataPrincipal("ana", new[] { "analyst" })))
        {
            var rows = dc.Queries.Execute(Query.From("people").Plan);   // salary is null for analysts
            Assert.Null(rows[0, "salary"]);
        }
        Console.WriteLine(dc.Security.AuditLog.Count);
        // ────

        // ── wiki: Profiles and validation ──
        var profile = dc.Profiles.Get("people");
        dc.Validation.Add(ValidationRule.Range("people", "salary", min: 0m));
        var report = dc.Validation.Run();                    // issues also land in the "_validation" table
        // ────
        Assert.Equal(1, profile.TotalRows);
        Assert.True(report.IsValid);
    }

    [Fact]
    public async Task Projects_Keep_Their_Connections()
    {
        var fs = new ManagedFileSystem(_dir);
        var options = new DataContextOptions { Platform = new DataPlatform(fileSystem: fs) };
        using (var dc = DataContext.Create(options))
        {
            dc.Sources.Register("cities", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "sales.csv", Key = new[] { "id" } });
            DataProject.Save(dc, "City.dcproject", fileSystem: fs);
            // ── wiki: Projects keep connections ──
            using var city = DataProject.Open("City.dcproject", fs, options, out var problems);
            foreach (var p in problems) Console.WriteLine(p);    // e.g. "connection 'orders': connector 'sql': … needs a connection factory"
            foreach (var s in city.Sources.All) Console.WriteLine($"{s.Name} → {s.Options.Connection["url"] ?? s.Options.Dataset}");
            await city.Sources.ConnectAllAsync();                // explicit: connects, reads, uses credentials

            // Version control and shipping: same content → same bytes; only what you choose.
            DataProject.Save(dc, "City.dcproject", fileSystem: fs, options: new ProjectSaveOptions { Deterministic = true });
            byte[] seed = ProjectExchange.Pack(dc, "seed", new ProjectSaveOptions
            {
                Deterministic = true, Datasets = d => d.Name == "cities", IncludeWorkspaces = false, IncludeLineage = false
            });
            // ────
            Assert.Empty(problems);
            Assert.True(city.Sources["cities"].IsStarted);
            using var shipped = ProjectExchange.Unpack(seed);
            Assert.Equal(3, shipped.Datasets.GetTable("cities").Count);
        }
        var store = new EnvironmentCredentialStore();
        Assert.Equal("DATACORE_SECRET_ORDERS_API", store.VariableFor("orders-api"));
    }

    [Fact]
    public async Task Feeding_A_Stream_From_Mqtt()
    {
        var broker = new DataCore.Tests.Connectivity.FakeMqttBroker();
        broker.Users["hmi"] = "pw";
        var password = "pw";
        using var dc = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(credentials: new InMemoryCredentialStore()) });
        // ── wiki: Feed a stream from MQTT ──
        dc.UseRuntimeConnectivity();                         // mqtt://, mqtts://, mqtt+ws://, mqtt+wss://
        dc.Transports.Register(new MqttTransport(dc.Platform, (ep, p, ct) => broker.Dial(ct)));   // (test only: the in-memory broker stands in for broker.example.com)
        dc.Platform.Credentials.Set("plant-broker", password);   // the secret stays in the credential store

        var temps = dc.Streams.Create("temps", Schema.Builder().Add("machine", DataType.String).Add("temp", DataType.Float64).Add("at", DataType.Timestamp).Build(),
            new StreamOptions { EventTimeField = "at", KeyField = "machine", Overflow = OverflowPolicy.DropOldest, Capacity = 5000 });
        var feed = new StreamFeedOptions { Topic = "plant/+/temp", PublishTopic = "plant/setpoints", AllowPublish = true };
        feed.Connection["endpoint"] = "mqtts://broker.example.com";
        feed.Connection["client_id"] = "hmi-01";             // a stable id keeps a persistent session
        feed.Connection["username"] = "hmi";
        feed.Connection.CredentialKey = "plant-broker";
        StreamFeed live = await temps.ConnectAsync(feed);

        // Write-back: needs AllowPublish and the WriteBack permission; audited.
        await live.PublishAsync(new Dictionary<string, object> { ["machine"] = "m1", ["temp"] = 65.0 });
        // ────
        Assert.True(SpinWait.SpinUntil(() => live.Status.State == ConnectionState.Connected, 5000));
        broker.Publish("plant/m1/temp", "{\"machine\":\"m1\",\"temp\":70,\"at\":\"2024-06-01T12:00:00Z\"}");
        Assert.True(SpinWait.SpinUntil(() => temps.Table.Count == 1, 5000));
        Assert.Contains(broker.FromClients.OfType<MqttPublishPacket>(), p => p.Topic == "plant/setpoints");
    }
}
