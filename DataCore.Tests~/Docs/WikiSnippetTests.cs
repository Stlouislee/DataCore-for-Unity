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
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using AroAro.DataCore.LiteDb;
using Xunit;

namespace DataCore.Tests.Docs;

/// <summary>The recipes in Documentation~/wiki/Usage-Guides.md and Shipped-And-Runtime-Data.md, kept compiling and running.</summary>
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

    // ── Documentation~/wiki/Shipped-And-Runtime-Data.md ─────────────────────────────────────────────
    // Every C# block of that page whose first line is not "// Unity …" is copied below between markers;
    // Shipped_Data_Guide_Snippets_Are_The_Ones_Tested checks that the page and this file agree.

    private const string CitiesCsv = "id,name,pop\n1,Auckland,1700\n2,Wellington,210\n";

    /// <summary>A StreamingAssets/DataCore folder, a persistent data folder and the CSV the CI step packs.</summary>
    private (string Project, string ContentFolder, string AppData, string Inputs) ShippedLayout()
    {
        var project = Path.Combine(_dir, "project");
        var contentFolder = Path.Combine(project, "Assets", "StreamingAssets", "DataCore");
        var appData = Path.Combine(_dir, "persistent");
        var inputs = Path.Combine(_dir, "inputs");
        foreach (var d in new[] { contentFolder, appData, inputs }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(inputs, "cities.csv"), CitiesCsv);
        return (project, contentFolder, appData, inputs);
    }

    private static string CitiesDefinitions()
    {
        var defs = new DataDefinitions();
        defs.Tables["cities"] = Schema.Builder().Key("id", DataType.Int64).Add("name", DataType.String).Add("pop", DataType.Int64).Build();
        defs.Queries["big"] = Query.From("cities").Where("pop", CompareOp.Greater, 1000L).Plan;
        return defs.ToJson().ToJson();
    }

    [Fact]
    public void Shipped_Data_Mounts_And_Locations()
    {
        var (_, contentFolder, appData, _) = ShippedLayout();
        File.WriteAllText(Path.Combine(contentFolder, "cities.csv"), CitiesCsv);
        // ── wiki: Mounts ──
        var mounts = new MountedFileSystem(new ManagedFileSystem(appData));          // plain paths and persistent:/
        mounts.Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
        mounts.Mount(DataLocation.Memory, new InMemoryFileSystem());
        using var app = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: mounts) });

        var cities = new SourceOptions { Mode = SourceMode.Import, Dataset = "cities.csv", Key = new[] { "id" } };
        cities.Connection["root"] = "shipped:/";                                     // the file connector reads the mount
        app.Sources.Register("cities", new FileConnector(), cities);

        var (mount, path) = DataLocation.Parse("shipped:/data/../cities.csv");     // ("shipped", "cities.csv")
        // ────
        Assert.Equal(2, app.Datasets.GetTable("cities").Count);
        Assert.Equal(("shipped", "cities.csv"), (mount, path));
        Assert.Throws<AccessDeniedException>(() => mounts.OpenWrite("shipped:/cities.csv"));
        Assert.Throws<AccessDeniedException>(() => DataLocation.Parse("shipped:/../secrets.txt"));
        Assert.False(DataLocation.NeedsFileSystem("shipped:/cities.csv"));
        Assert.True(DataLocation.NeedsFileSystem("persistent:/cache/x.parquet"));
    }

    [Fact]
    public async Task Shipped_Data_Code_Only_Workflow()
    {
        var (project, contentFolder, appData, inputs) = ShippedLayout();

        // ── wiki: CI: pack, check, write the manifest ──
        using (var ci = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(inputs)) }))
        {
            ci.Sources.Register("cities", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "cities.csv", Key = new[] { "id" } });
            File.WriteAllBytes(Path.Combine(contentFolder, "world.dcpack"),
                ProjectExchange.Pack(ci, "world", new ProjectSaveOptions { Deterministic = true, IncludeConnections = false }));
        }
        var files = new MountedFileSystem(new ManagedFileSystem(project))
            .Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
        var content = new ContentSet().Add("shipped:/world.dcpack");
        int errors = 0;
        foreach (var target in new[] { PlatformValidator.Mobile, PlatformValidator.WebGL })
            foreach (var issue in ContentValidator.Validate(content, files, target))
            {
                Console.WriteLine($"{target.Platform}: {issue}");
                if (issue.Severity == PlatformIssueSeverity.Error) errors++;
            }
        var manifest = ContentManifest.Build(new ManagedFileSystem(contentFolder), "", "2026.12");
        File.WriteAllText(Path.Combine(contentFolder, ContentManifest.DefaultFileName), manifest.ToString());
        int exitCode = errors == 0 ? 0 : 1;
        // ────
        Assert.Equal(0, exitCode);
        Assert.Equal(new[] { "world.dcpack" }, manifest.Files.Select(f => f.Path));
        Assert.Empty(manifest.Verify(new ManagedFileSystem(contentFolder), ""));

        var mounts = new MountedFileSystem(new ManagedFileSystem(appData)).Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
        var platform = new DataPlatform(fileSystem: mounts);
        var db = Path.Combine(appData, "world.db");

        // ── wiki: Seed shipped content ──
        using (var device = DataContext.Create(new DataContextOptions { Platform = platform, Storage = new LiteDbStorageProvider(db) }))
        {
            var report = await DataSeed.ApplyAsync(device, ContentSource.Archive("shipped:/world.dcpack"), new SeedOptions { ContentVersion = "2026.12" });
            foreach (var d in report.Datasets) Console.WriteLine(d);                  // cities: Created (+2 …)
            device.Datasets.GetTable("cities").Patch(2L, new Dictionary<string, object> { ["pop"] = 215L });   // the user edits
        }
        using (var device = DataContext.Create(new DataContextOptions { Platform = platform, Storage = new LiteDbStorageProvider(db) }))
        {
            var again = await DataSeed.ApplyAsync(device, ContentSource.Archive("shipped:/world.dcpack"), new SeedOptions { ContentVersion = "2026.12" });
            Console.WriteLine(again.Status);                                          // Unchanged: nothing written, the edit stays
        // ────
            Assert.Equal(SeedStatus.Unchanged, again.Status);
            Assert.Equal(215L, device.Datasets.GetTable("cities").Find(2L)["pop"]);

            // The next release: the seed fixes a name and adds a city; the user's edit of the same row survives.
            File.WriteAllText(Path.Combine(inputs, "cities.csv"), "id,name,pop\n1,Auckland,1700\n2,Te Whanganui-a-Tara,210\n3,Christchurch,390\n");
            using (var ci = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(inputs)) }))
            {
                ci.Sources.Register("cities", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "cities.csv", Key = new[] { "id" } });
                File.WriteAllBytes(Path.Combine(contentFolder, "world.dcpack"), ProjectExchange.Pack(ci, "world", new ProjectSaveOptions { Deterministic = true, IncludeConnections = false }));
            }
            // ── wiki: Upgrade a seed ──
            var upgrade = await DataSeed.ApplyAsync(device, ContentSource.Archive("shipped:/world.dcpack"), new SeedOptions
            {
                Policy = SeedPolicy.UpgradeMerge, ContentVersion = "2027.1"           // conflicts: Merge.Policy = PreferTarget, the user's value wins
            });
            foreach (var c in upgrade.Conflicts) Console.WriteLine(c);
            SeedRecord last = DataSeed.Recorded(device, "world");                     // version, fingerprint, time, datasets delivered
            // ────
            Assert.Equal(SeedStatus.Applied, upgrade.Status);
            var t = device.Datasets.GetTable("cities");
            Assert.Equal(3, t.Count);
            Assert.Equal("Te Whanganui-a-Tara", t.Find(2L)["name"]);
            Assert.Equal(215L, t.Find(2L)["pop"]);
            Assert.Equal("2027.1", last.ContentVersion);
            Assert.Equal("2026.12", last.PreviousContentVersion);
        }
    }

    [Fact]
    public async Task Shipped_Data_Content_Plan_And_Checks()
    {
        var (project, contentFolder, appData, _) = ShippedLayout();
        File.WriteAllText(Path.Combine(contentFolder, "cities.csv"), CitiesCsv);
        File.WriteAllText(Path.Combine(contentFolder, "defs.json"), CitiesDefinitions());
        var planFile = Path.Combine(project, "world.plan.json");
        var mounts = new MountedFileSystem(new ManagedFileSystem(appData)).Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
        using var app = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: mounts) });

        // ── wiki: A content plan ──
        var plan = new DataContentPlan { ContentVersion = "2026.12" }
            .Add("shipped:/defs.json", ContentKinds.Definitions)
            .Add("shipped:/cities.csv", ContentKinds.Data, dataset: "cities", key: new[] { "id" });
        File.WriteAllText(planFile, plan.ToString());                              // the Inspector, CI and code read the same JSON
        var run = await DataContentPlan.Parse(File.ReadAllText(planFile)).RunAsync(app);
        foreach (var step in run.Steps) Console.WriteLine(step);                    // definitions first, then the data, in list order
        // ────
        Assert.True(run.Succeeded, string.Join("; ", run.Problems));
        Assert.Equal(2, app.Datasets.GetTable("cities").Count);
        Assert.Single(app.Queries.Execute(app.Queries.NamedQueries["big"]).Rows);
        Assert.Equal(ContentStepStatus.Unchanged, (await plan.RunAsync(app)).Steps[0].Status);

        // ── wiki: Check content for a target ──
        var files = new MountedFileSystem(new ManagedFileSystem(project))
            .Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
        var issues = ContentValidator.Validate(plan.ToContentSet(), files, PlatformValidator.WebGL);
        foreach (var issue in issues) Console.WriteLine(issue);                     // kind, name, message, remedy; secret values are never shown
        bool shippable = issues.All(i => i.Severity != PlatformIssueSeverity.Error);
        // ────
        Assert.True(shippable, string.Join("\n", issues));
        Assert.Empty(ContentValidator.ScanSecrets(DataDefinitions.Parse(CitiesDefinitions())));

        // Location rules: an Assets/ path does not exist in a player; files expected in persistent: are not there on a fresh install.
        var wrong = new ContentSet().Add("Assets/Data/cities.csv").Add("persistent:/cities.csv", source: "Assets/StreamingAssets/DataCore/cities.csv");
        var found = ContentValidator.Validate(wrong, files, PlatformValidator.Mobile);
        Assert.Contains(found, i => i.Kind == "location" && i.Name == "Assets/Data/cities.csv" && i.Message.Contains("does not exist in a player build"));
        Assert.Contains(found, i => i.Kind == "location" && i.Name == "persistent:/cities.csv" && i.Message.Contains("empty on a fresh install"));
        Assert.All(found, i => Assert.Equal(PlatformIssueSeverity.Error, i.Severity));
    }

    [Fact]
    public async Task Shipped_Data_Secrets_Snapshots_And_Updates()
    {
        var (project, contentFolder, appData, _) = ShippedLayout();
        bool down = false;
        var net = new DataCore.Tests.Connectivity.FakeNetwork();
        var cdn = new Dictionary<string, byte[]>();
        net.Handler = req =>
        {
            if (req.Url.StartsWith("https://api.example.com/traffic", StringComparison.Ordinal))
                return down ? DataCore.Tests.Connectivity.FakeNetwork.Json("{}", 503) : DataCore.Tests.Connectivity.FakeNetwork.Json("[{\"road\":\"r1\",\"speed\":40.5},{\"road\":\"r2\",\"speed\":61.0}]");
            return cdn.TryGetValue(req.Url, out var b) ? new NetworkResponse { StatusCode = 200, Body = b } : new NetworkResponse { StatusCode = 404 };
        };

        // ── wiki: Secrets by key ──
        var store = new EnvironmentCredentialStore();                                // CI and servers: DATACORE_SECRET_<KEY>
        var orders = new SourceOptions { Mode = SourceMode.Reference, Dataset = "orders" };
        orders.Connection["url"] = "https://api.example.com/orders";
        orders.Connection.CredentialKey = "orders-api";                              // the secret: DATACORE_SECRET_ORDERS_API
        var checks = new ContentValidationOptions { Credentials = store };          // the validator warns about keys without a secret
        // ────
        Assert.Same(store, checks.Credentials);
        Assert.Equal("DATACORE_SECRET_ORDERS_API", store.VariableFor("orders-api"));
        Assert.Null(orders.Connection["password"]);

        using (var ci = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(project), network: net) }))
        {
            var remote = new SourceOptions { Mode = SourceMode.Reference, Dataset = "traffic" };
            remote.Connection["url"] = "https://api.example.com/traffic";
            ci.Sources.Register("traffic", new HttpConnector(), remote);
            // ── wiki: Snapshot a source ──
            var info = await SourceSnapshot.CaptureAsync(ci, "traffic", new ManagedFileSystem(contentFolder), "snapshots/traffic.parquet");
            Console.WriteLine($"{info.Rows} rows at {info.CapturedAt:u}, sha256 {info.Sha256}");
            // ────
            Assert.Equal(2, info.Rows);
        }

        var mounts = new MountedFileSystem(new ManagedFileSystem(appData)).Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
        using var app = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: mounts, network: net) });
        down = true;
        // ── wiki: Fall back when offline ──
        var traffic = new SourceOptions
        {
            Mode = SourceMode.CachedReference, Dataset = "traffic",
            Fallback = "shipped:/snapshots/traffic.parquet",                         // shipped with the build
            PersistentCache = "persistent:/cache/traffic.parquet"                    // the last good data, kept between runs
        };
        traffic.Connection["url"] = "https://api.example.com/traffic";
        var live = app.Sources.Register("traffic", new HttpConnector(), traffic);
        var rows = app.Queries.Execute(Query.From("traffic").Plan);                 // offline: the snapshot's rows
        Console.WriteLine($"{live.Status.State} {live.DataTime}");                  // ServingFallback, and when the data was captured
        // ────
        Assert.Equal(2, rows.Count);
        Assert.Equal(ConnectionState.ServingFallback, live.Status.State);
        Assert.NotNull(live.DataTime);

        // Content updates, signed (the seed would come from a secret store on the build machine; here a random test key).
        var privateSeed = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(privateSeed);
        var publicKey = Ed25519.PublicKeyFromSeed(privateSeed);
        var updateFolder = Path.Combine(_dir, "update");
        Directory.CreateDirectory(updateFolder);
        File.WriteAllText(Path.Combine(_dir, "inputs", "cities.csv"), CitiesCsv);
        using (var build = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(Path.Combine(_dir, "inputs"))) }))
        {
            build.Sources.Register("cities", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "cities.csv", Key = new[] { "id" } });
            File.WriteAllBytes(Path.Combine(updateFolder, "world.dcpack"), ProjectExchange.Pack(build, "world", new ProjectSaveOptions { Deterministic = true, IncludeConnections = false }));
        }
        var manifest = ContentManifest.Build(new ManagedFileSystem(updateFolder), "", "2027.2");
        // ── wiki: Sign a content update ──
        byte[] signed = ContentUpdater.SignManifest(System.Text.Encoding.UTF8.GetBytes(manifest.ToString()), privateSeed);
        // ────
        cdn["https://cdn.example.com/content/manifest.json"] = signed;
        cdn["https://cdn.example.com/content/world.dcpack"] = File.ReadAllBytes(Path.Combine(updateFolder, "world.dcpack"));

        // ── wiki: Apply a content update ──
        var updates = new ContentUpdateOptions { TrustedKeys = new[] { publicKey } };   // public keys built into the app
        updates.Install = DataSeed.Installer(app, "world.dcpack", new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
        var update = await ContentUpdater.CheckAsync(app, "https://cdn.example.com/content/manifest.json", updates);
        if (update.IsAvailable) await ContentUpdater.ApplyAsync(app, update, updates);
        Console.WriteLine(ContentUpdater.Installed(app, updates)?.Version);          // 2027.2
        // ────
        Assert.Equal("2027.2", ContentUpdater.Installed(app, updates).Version);
        Assert.Equal(2, app.Datasets.GetTable("cities").Count);
        Assert.Equal("2027.2", DataSeed.Recorded(app, "world").ContentVersion);

        cdn["https://cdn.example.com/content/manifest.json"] = System.Text.Encoding.UTF8.GetBytes(manifest.ToString());   // unsigned: refused
        var refused = await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(app, "https://cdn.example.com/content/manifest.json", updates));
        Assert.Equal("unsigned", refused.Reason);
    }

    /// <summary>The page's "Known limits" that Core can show: they hold today (if one is lifted, update the page).</summary>
    [Fact]
    public async Task Shipped_Data_Known_Limits_Hold()
    {
        var fs = new InMemoryFileSystem();
        void Put(string p, string text) { using var s = fs.OpenWrite(p); var b = System.Text.Encoding.UTF8.GetBytes(text); s.Write(b, 0, b.Length); }
        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: fs) });
        ctx.UseRuntimeConnectivity();

        // A primary-key change blocks UpgradeMerge (Replace is the way through).
        Put("v1/cities.csv", "id,code,name\n1,akl,Auckland\n");
        Assert.Equal(SeedStatus.Applied, (await DataSeed.ApplyAsync(ctx, ContentSource.File("v1/cities.csv", "cities", key: new[] { "id" }).Named("cities"))).Status);
        Put("v2/cities.csv", "id,code,name\n1,akl,Auckland\n");
        var blocked = await DataSeed.ApplyAsync(ctx, ContentSource.File("v2/cities.csv", "cities", key: new[] { "code" }).Named("cities"), new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
        Assert.Equal(SeedStatus.Blocked, blocked.Status);
        Assert.Contains(blocked.Problems, p => p.Contains("primary key"));
        Assert.Equal(SeedStatus.Applied, (await DataSeed.ApplyAsync(ctx, ContentSource.File("v2/cities.csv", "cities", key: new[] { "code" }).Named("cities"), new SeedOptions { Policy = SeedPolicy.Replace })).Status);

        // Arrow files cannot be seeded, even into a context that reads Arrow.
        var schema = Schema.Builder().Key("id", DataType.Int64).Add("name", DataType.String).Build();
        using (var s = fs.OpenWrite("cities.arrows")) new ArrowIpcFormat().Write(s, schema, new List<object[]> { new object[] { 1L, "Auckland" } }, new FormatOptions());
        var run = await new DataContentPlan().Add("cities.arrows", ContentKinds.Data, dataset: "arrow_cities").RunAsync(ctx);
        Assert.Equal(ContentStepStatus.Failed, run.Steps.Single().Status);
        Assert.False(ctx.Datasets.Contains("arrow_cities"));
    }

    /// <summary>
    /// Each runnable C# block of the page is exactly one of the "// ── wiki: … ──" regions of this file (same lines, same
    /// order, whitespace aside), each region used once; blocks opted out with "// Unity" must really need the engine.
    /// </summary>
    [Fact]
    public void Shipped_Data_Guide_Snippets_Are_The_Ones_Tested()
    {
        var here = ThisFile();
        var page = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here), "..", "..", "Documentation~", "wiki", "Shipped-And-Runtime-Data.md"));
        Assert.True(File.Exists(page), page);
        var testLines = File.ReadAllLines(here);
        var pageLines = File.ReadAllLines(page);
        var problems = GuideSnippetProblems(pageLines, testLines);
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        // The check itself: a changed line, a line that only appears elsewhere in this file, or a wrong opt-out is caught.
        int at = Array.FindIndex(pageLines, l => l.Contains("if (update.IsAvailable) await ContentUpdater.ApplyAsync"));
        Assert.True(at >= 0);
        var changed = (string[])pageLines.Clone();
        changed[at] = changed[at].Replace("IsAvailable", "IsDowngrade");
        Assert.NotEmpty(GuideSnippetProblems(changed, testLines));
        var moved = pageLines.ToList();
        moved.Insert(at, "Assert.Equal(\"2027.2\", ContentUpdater.Installed(app, updates).Version);");   // in this file, outside every region
        Assert.NotEmpty(GuideSnippetProblems(moved.ToArray(), testLines));
        var unmarked = pageLines.Select(l => l.Trim() == "// Unity" ? "// not Unity" : l).ToArray();
        Assert.NotEmpty(GuideSnippetProblems(unmarked, testLines));
    }

    private static readonly string[] UnityApis =
    {
        "MonoBehaviour", "UnityEngine", "UnityEditor", "[RuntimeInitialize", "[InitializeOnLoad", "AssetDatabase", "Application.",
        "GetComponent", "TextAsset", "ShippedContent", "DataContextBehaviour", "UnityHostBootstrap", "Inspector", "Debug.Log"
    };

    private static List<string> GuideSnippetProblems(string[] pageLines, string[] testLines)
    {
        static string Norm(string line) => string.Join(" ", line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        var problems = new List<string>();

        // Regions of this file: "// ── wiki: <name> ──" up to the next "// ────".
        var regions = new List<(string Name, List<string> Lines)>();
        string openName = null;
        List<string> openLines = null;
        foreach (var raw in testLines)
        {
            var l = Norm(raw);
            if (l.StartsWith("// ── wiki: ", StringComparison.Ordinal)) { openName = l; openLines = new List<string>(); continue; }
            if (openLines != null && l == "// ────") { regions.Add((openName, openLines)); openName = null; openLines = null; continue; }
            if (openLines != null && l.Length > 0) openLines.Add(l);
        }

        // C# blocks of the page.
        var blocks = new List<List<string>>();
        List<string> current = null;
        foreach (var line in pageLines)
        {
            if (current == null && line.Trim() == "```csharp") { current = new List<string>(); continue; }
            if (current != null && line.Trim() == "```") { blocks.Add(current); current = null; continue; }
            current?.Add(line);
        }

        var used = new HashSet<int>();
        int runnable = 0;
        foreach (var block in blocks)
        {
            var lines = block.Select(Norm).Where(l => l.Length > 0).ToList();
            var first = lines.FirstOrDefault() ?? "";
            static string Code(string l) { if (l.StartsWith("//", StringComparison.Ordinal)) return ""; int c = l.IndexOf(" // ", StringComparison.Ordinal); return c < 0 ? l : l.Substring(0, c); }
            bool needsUnity = lines.Any(l => UnityApis.Any(a => Code(l).Contains(a, StringComparison.Ordinal)));   // code, not comments
            if (first.StartsWith("// Unity", StringComparison.Ordinal))
            {
                if (!needsUnity) problems.Add("marked // Unity but uses no Unity API: " + string.Join(" | ", lines.Skip(1).Take(2)));
                continue;
            }
            runnable++;
            if (needsUnity) problems.Add("uses a Unity API but is not marked // Unity: " + first);
            int match = regions.FindIndex(r => r.Lines.SequenceEqual(lines, StringComparer.Ordinal));
            if (match < 0) { problems.Add("no wiki region of WikiSnippetTests has exactly this block: " + first); continue; }
            if (!used.Add(match)) problems.Add("two page blocks share the region " + regions[match].Name);
        }
        if (runnable < 10) problems.Add($"only {runnable} runnable blocks");
        return problems;
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = null) => path;
}
