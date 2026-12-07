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
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Acceptance;

/// <summary>CHECKLIST 24-12 (跨设备项目), 24-13 (跨平台运行).</summary>
public class CrossPlatformProjectTests
{
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void A_Project_Moves_Between_Desktop_And_A_Diskless_Browser_And_Back()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-xp-" + Guid.NewGuid().ToString("N"));
        var disk = new ManagedFileSystem(dir);
        // Desktop: file storage, a workspace, a view, a parameter.
        byte[] packed;
        using (var desktop = DataContext.Create(new DataContextOptions { Storage = new FileStorageProvider(disk, "store"), Platform = new DataPlatform(PlatformValidator.Desktop, fileSystem: disk) }))
        {
            var t = desktop.Datasets.CreateTable("readings", Schema.Builder().Key("id", DataType.Int32).Add("at", DataType.Timestamp).Add("v", DataType.Decimal).Add("where", DataType.Geometry).Build());
            t.Insert(R(("id", 1), ("at", new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.FromHours(2))), ("v", 0.1m), ("where", AroAro.DataCore.Models.Geometry.Point(10, 59, "EPSG:4326"))));
            desktop.Parameters.Create("limit", 5);
            desktop.Views.Define("big", Query.From("readings").Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("v"), new LiteralExpr(0m))).Plan);
            desktop.Workspaces.Fork("what-if").Context.Datasets.GetTable("readings").Patch(1, R(("v", 9m)));
            DataProject.Save(desktop, "Project.dcproject", fileSystem: disk);
            packed = ProjectExchange.Pack(desktop, "field-study");
        }
        // Browser: no file system — the same archive opens in memory, through the same API.
        byte[] back;
        using (var browser = ProjectExchange.Unpack(packed, new DataContextOptions { Platform = new DataPlatform(PlatformValidator.WebGL) }))
        {
            var r = browser.Datasets.GetTable("readings").Find(1);
            Assert.Equal(0.1m, r["v"]);                                                                 // exact decimal
            Assert.Equal(new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero), r["at"]);                // the instant survives
            Assert.Equal("EPSG:4326", ((AroAro.DataCore.Models.Geometry)r["where"]).Crs);
            Assert.Equal(1, browser.Views["big"].Result.Count);
            Assert.Equal(5, browser.Parameters["limit"].Value);
            Assert.Equal(9m, browser.Workspaces["what-if"].Context.Datasets.GetTable("readings").Find(1)["v"]);
            browser.Datasets.GetTable("readings").Insert(R(("id", 2), ("v", 0.2m)));
            Assert.DoesNotContain(PlatformValidator.Validate(browser, PlatformValidator.WebGL), i => i.Severity == PlatformIssueSeverity.Error);
            back = ProjectExchange.Pack(browser);
        }
        // Desktop again: the browser's change is there.
        using (var again = ProjectExchange.Unpack(back))
            Assert.Equal(2, again.Datasets.GetTable("readings").Count);
        using (var fromDisk = DataProject.Open("Project.dcproject", disk))
            Assert.Equal(1, fromDisk.Datasets.GetTable("readings").Count);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Archives_Cannot_Write_Outside_The_Project()
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            using (var w = new StreamWriter(zip.CreateEntry("../../evil.json").Open())) w.Write("{}");
        Assert.Throws<InvalidDataException>(() => ProjectExchange.Unpack(ms.ToArray()));
    }

    [Fact]
    public void Unsupported_Capabilities_Fail_With_Clear_Diagnostics_Not_Late_Errors()
    {
        using var web = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(PlatformValidator.WebGL) });
        var ex = Assert.Throws<CapabilityNotSupportedException>(() => web.Sources.Register("f", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "x.csv" }));
        Assert.Contains("file-system", ex.Message);
        Assert.Equal("capability_not_supported", ex.Code);
    }
}

/// <summary>CHECKLIST 24-16 (开放生态), 24-09: third parties add connectors, storage, compute and bindings without touching Core.</summary>
public class OpenEcosystemTests
{
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    private sealed class CountingStorage : IStorageProvider
    {
        private readonly InMemoryStorageProvider _inner = new();
        public int Commits;
        public StorageProviderInfo Info { get; } = new("vendor-kv", "2.1.0", StorageCapabilities.AtomicMultiDataset, description: "A vendor's key-value store");
        public void Open(TypeResolver types) => _inner.Open(types);
        public IReadOnlyList<StoredDataset> LoadCatalog() => _inner.LoadCatalog();
        public IEnumerable<StoredRecord> LoadRecords(string id, string collection, Schema schema) => _inner.LoadRecords(id, collection, schema);
        public void Commit(StorageCommit commit) { Commits++; _inner.Commit(commit); }
        public void Dispose() => _inner.Dispose();
    }

    private sealed class WeatherConnector : DataConnectorBase
    {
        private static readonly Schema S = Schema.Builder().Add("city", DataType.String).Add("temp", DataType.Float64).Build();
        public override ConnectorDescriptor Describe() => new() { Name = "vendor-weather", Capabilities = ConnectorCapabilities.Read, IsRemote = false };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DatasetDescriptor>>(new[] { new DatasetDescriptor(new DatasetRef("now")) });
        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => Task.FromResult(S);
        public override Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
            => Task.FromResult(new DataResult(S, new List<object[]> { new object[] { "Oslo", 3.5 }, new object[] { "Rome", 18.0 } }));
    }

    /// <summary>Two inputs, two outputs.</summary>
    private sealed class Compare : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new()
        {
            Name = "vendor_compare", Domain = "vendor",
            Inputs = new[] { new PortDescriptor("a", PortKind.Table), new PortDescriptor("b", PortKind.Table) },
            Outputs = new[] { new PortDescriptor("only_a", PortKind.Table), new PortDescriptor("both", PortKind.Table) },
            Parameters = new[] { new OperatorParameter("key", DataType.String, "Key field", true) },
            Backends = new[] { "managed", "vendor-gpu" }
        };
        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> inputs, IReadOnlyDictionary<string, object> p) => inputs["a"];

        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var a = c.Table("a"); var b = c.Table("b"); var k = c.Param<string>("key");
            var inB = new HashSet<object>(b.Rows.Select(r => r[b.Index(k)]), ValueEqualityComparer.Instance);
            return new OperatorResult(new Dictionary<string, OperatorValue>
            {
                ["only_a"] = OperatorValue.Of(new RowSet(a.Schema, a.Rows.Where(r => !inB.Contains(r[a.Index(k)])).ToList())),
                ["both"] = OperatorValue.Of(new RowSet(a.Schema, a.Rows.Where(r => inB.Contains(r[a.Index(k)])).ToList()))
            });
        }
    }

    private sealed class VendorGpu : IOperatorExecutor
    {
        public int Runs;
        public string Name => "vendor-gpu";
        public bool IsRemote => false;
        public bool IsIsolated => false;
        public async Task<OperatorResult> ExecuteAsync(string op, IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters, CancellationToken ct)
        {
            await Task.Yield();
            Runs++;
            var a = inputs["a"].Table;
            return new OperatorResult(new Dictionary<string, OperatorValue> { ["only_a"] = OperatorValue.Of(a), ["both"] = OperatorValue.Of(new RowSet(a.Schema, new List<object[]>())) });
        }
    }

    private sealed class Thermometer { public double Reading; }

    private sealed class ThermometerAdapter : IDataBindingAdapter
    {
        public IReadOnlyList<string> Properties { get; } = new[] { "reading" };
        public bool CanBind(object target, string property) => target is Thermometer && property == "reading";
        public void Apply(object target, string property, object value) => ((Thermometer)target).Reading = Convert.ToDouble(value);
    }

    [Fact]
    public void Third_Parties_Plug_In_Without_Changing_Core()
    {
        var storage = new CountingStorage();
        var gpu = new VendorGpu();
        using var ctx = DataContext.Create(new DataContextOptions { Storage = storage, Platform = new DataPlatform(compute: new IComputeProvider[] { gpu }) });
        Assert.Equal("vendor-kv", ctx.StorageInfo.Name);

        ctx.Sources.Register("weather", new WeatherConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "now" });
        Assert.True(storage.Commits > 0);                                                       // storage
        Assert.Equal(2, ctx.Datasets.GetTable("weather").Count);                                  // connector

        var cities = ctx.Datasets.CreateTable("visited", Schema.Builder().Key("city", DataType.String).Build());
        cities.Insert(R(("city", "Oslo")));
        ctx.Operators.Register(new Compare());
        var both = ctx.Views.Define("weather_visited", new ComputeNode("vendor_compare",
            new Dictionary<string, PlanNode> { ["a"] = new ScanNode("weather"), ["b"] = new ScanNode("visited") }, JsonNode.Parse("{\"key\":\"city\"}"), output: "both"));
        Assert.Equal("Oslo", both.Result[0, "city"]);                                             // multi-input/output operator in a dataflow
        cities.Insert(R(("city", "Rome")));
        Assert.Equal(2, both.Result.Count);                                                       // …and reactive

        var job = ctx.Jobs.Run("vendor_compare", new Dictionary<string, OperatorInput> { ["a"] = "weather", ["b"] = "visited" },
            new Dictionary<string, object> { ["key"] = "city" }, new ExecutionOptions { Backend = "vendor-gpu" });
        Assert.Equal(2, job.Wait().Table("only_a").Count);
        Assert.Equal(1, gpu.Runs);                                                                // compute backend

        BindingAdapters.Register(ctx, "vendor-thermometer", new ThermometerAdapter());
        var thermo = new Thermometer();
        var adapter = BindingAdapters.Resolve(ctx, thermo, "reading");
        adapter.Apply(thermo, "reading", new ValueMapping { Kind = MappingKind.Linear, InputMin = 0, InputMax = 20, OutputMin = 0, OutputMax = 1 }.Map(both.Result[1, "temp"]));
        Assert.Equal(0.9, thermo.Reading, 9);                                                     // binding component

        var points = ctx.Extensions.All.Select(e => e.Descriptor.Point).Distinct().ToList();
        Assert.Contains(ExtensionPoints.Storage, points);
        Assert.Contains(ExtensionPoints.Binding, points);
        Assert.Contains(ctx.Extensions.All, e => e.Descriptor.Name.Contains("vendor_compare") || e.Descriptor.Name == "vendor_compare");
    }
}
