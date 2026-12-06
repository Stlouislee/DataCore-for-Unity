using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Model;

/// <summary>Schema (5.3), context isolation (4-01, 14.1-02, 24-01, 8-02, 18-14), catalog (4-02, 4-22), extensions (20-15), platform (17.1-01).</summary>
public class ContextAndSchemaTests
{
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    private const string MachinesJson = @"{
        ""fields"": [
          { ""name"": ""machine_id"", ""type"": ""string"", ""role"": ""primary_key"" },
          { ""name"": ""temperature"", ""type"": ""float64"", ""semantic_type"": ""temperature"", ""unit"": ""celsius"" },
          { ""name"": ""observed_at"", ""type"": ""timestamp"", ""timezone"": ""UTC"", ""role"": ""event_time"" },
          { ""name"": ""location"", ""type"": ""geometry"", ""crs"": ""EPSG:4326"" }
        ]}";

    // ── Schema (5.3) ─────────────────────────────────────────────

    [Fact]
    public void The_Spec_Example_Schema_Parses_With_All_Its_Metadata()
    {
        var s = Schema.Parse(MachinesJson);
        Assert.Equal(new[] { "machine_id" }, s.PrimaryKey);
        Assert.False(s["machine_id"].Nullable);
        Assert.Equal("temperature", s["temperature"].SemanticType);
        Assert.Equal("celsius", s["temperature"].Unit);
        Assert.True(s["observed_at"].HasRole(FieldRoles.EventTime));
        Assert.Equal(DataTypeKind.Timestamp, s["observed_at"].Type.Kind);
        Assert.Equal("EPSG:4326", s["location"].Crs);
        Assert.Equal(DataTypeKind.Geometry, s["location"].Type.Kind);

        var again = Schema.Parse(s.ToJson().ToString());
        Assert.Empty(SchemaCompatibility.Compare(s, again));
    }

    [Fact]
    public void Schema_Captures_Keys_Defaults_Descriptions_Sources_And_Foreign_Keys()
    {
        var s = Schema.Builder()
            .Key("id", DataType.Int64)
            .Add(new Field("machine", DataType.String, false).WithDescription("owning machine").WithSource("erp.assets").AsIndexed())
            .Add(new Field("status", DataType.Categorical).WithDefault("ok"))
            .Add(new Field("serial", DataType.String).AsUnique())
            .ForeignKey("machine", "machines")
            .Description("work orders").Metadata("owner", "ops")
            .Build();
        var back = Schema.Parse(s.ToJson().ToJson(indented: true));
        Assert.Equal("owning machine", back["machine"].Description);
        Assert.Equal("erp.assets", back["machine"].Source);
        Assert.True(back["machine"].Indexed);
        Assert.Equal("ok", back["status"].DefaultValue);
        Assert.True(back["serial"].Unique);
        Assert.Equal("machines", back.ForeignKeys.Single().ReferencedDataset);
        Assert.Equal("ops", back.Metadata["owner"]);
        Assert.Equal(1, back.Version);
    }

    [Fact]
    public void Compatibility_Check_Classifies_Changes()
    {
        var v1 = Schema.Builder().Key("id", DataType.Int32).Add("n", DataType.Int32).Add("s", DataType.String).Build();
        Impact(v1, v1.ToBuilder().Add("extra", DataType.String).Build(), SchemaChangeImpact.Compatible);
        Impact(v1, v1.ToBuilder().Replace(new Field("n", DataType.Int64)).Build(), SchemaChangeImpact.RequiresMigration);
        Impact(v1, v1.ToBuilder().Replace(new Field("n", DataType.String)).Build(), SchemaChangeImpact.Breaking);
        Impact(v1, v1.ToBuilder().Remove("s").Build(), SchemaChangeImpact.Breaking);
        Impact(v1, v1.ToBuilder().Add(new Field("req", DataType.Int32, nullable: false)).Build(), SchemaChangeImpact.Breaking);
        Impact(v1, v1.ToBuilder().Replace(new Field("s", DataType.String).WithDescription("doc")).Build(), SchemaChangeImpact.Metadata);
        Impact(v1, v1.ToBuilder().Replace(new Field("n", DataType.Int32).WithUnit("kg")).Build(), SchemaChangeImpact.Breaking);
    }

    private static void Impact(Schema a, Schema b, SchemaChangeImpact expected)
        => Assert.Equal(expected, SchemaCompatibility.Overall(SchemaCompatibility.Compare(a, b)));

    // ── Context isolation and lifecycle ───────────────────────────

    [Fact]
    public void Contexts_Are_Isolated()
    {
        using var a = DataContext.Create(new DataContextOptions { Name = "a" });
        using var b = DataContext.Create(new DataContextOptions { Name = "b" });
        a.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        b.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.String).Build());

        var seenA = new List<DataChangeSet>();
        var seenB = new List<DataChangeSet>();
        using var sa = a.Changes.Subscribe(seenA.Add);
        using var sb = b.Changes.Subscribe(seenB.Add);
        a.Datasets.GetTable("t").Insert(R(("id", 1)));

        Assert.Single(seenA);
        Assert.Empty(seenB);
        Assert.Equal(0, b.Datasets.GetTable("t").Count);
        Assert.Single(a.Catalog.List(ResourceKinds.Dataset));

        using (var tx = a.BeginTransaction())
        {
            Assert.Null(b.CurrentTransaction); // transactions are per context too
            b.Datasets.GetTable("t").Insert(R(("id", "x")));
            Assert.Single(seenB);
        }
    }

    [Fact]
    public void Disposing_A_Context_Releases_Subscriptions_And_Datasets()
    {
        var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        var sub = ctx.Changes.Subscribe(_ => { });
        Assert.Equal(1, ctx.Changes.SubscriberCount);
        sub.Dispose();
        Assert.Equal(0, ctx.Changes.SubscriberCount);
        ctx.Changes.Subscribe(_ => { });
        ctx.Dispose();
        Assert.Equal(0, ctx.Changes.SubscriberCount);
        Assert.Throws<ResourceNotFoundException>(() => t.Insert(R(("id", 1))));
        Assert.Throws<ObjectDisposedException>(() => ctx.Datasets.Contains("t"));
        ctx.Dispose(); // idempotent
    }

    [Fact]
    public void A_Throwing_Subscriber_Does_Not_Break_Commits_Or_Other_Subscribers()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        int good = 0;
        using var bad = ctx.Changes.Subscribe(_ => throw new InvalidOperationException("boom"));
        using var ok = ctx.Changes.Subscribe(_ => good++);
        t.Insert(R(("id", 1)));
        Assert.Equal(1, good);
        Assert.Equal(1, t.Count);
    }

    [Fact]
    public void Datasets_Have_Stable_Ids_Across_Renames()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("old", Schema.Builder().Key("id", DataType.Int32).Build());
        t.Rename("new");
        Assert.Same(t, ctx.Datasets.GetById(t.Id));
        Assert.True(ctx.Datasets.Contains("new"));
        Assert.False(ctx.Datasets.Contains("old"));
        Assert.Equal("new", ctx.Catalog.Find(ResourceKinds.Dataset, "new").Name);
    }

    // ── Catalog (4-02, 4-22) ───────────────────────────────────────

    [Fact]
    public void Catalog_Finds_Resources_By_Text_Semantic_Type_Role_And_Kind()
    {
        using var ctx = DataContext.Create();
        ctx.Datasets.CreateTable("machines", Schema.Parse(MachinesJson.Replace("geometry", "string")), "Factory machines");
        ctx.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("revenue", DataType.Decimal).Build());
        ctx.Datasets.CreateGraph("plant", description: "machine connections");
        ctx.Catalog.Register(new CatalogEntry(ResourceKinds.Connector, "c1", "mqtt-floor", new object(), "MQTT telemetry", new[] { "iot" }));

        Assert.Equal(new[] { "machines" }, ctx.Catalog.Search(new CatalogQuery { SemanticType = "temperature" }).Select(e => e.Name));
        Assert.Equal(new[] { "machines" }, ctx.Catalog.Search(new CatalogQuery { FieldRole = FieldRoles.EventTime }).Select(e => e.Name));
        Assert.Equal(new[] { "machines", "plant" }, ctx.Catalog.Search("machine").Where(e => e.Kind == ResourceKinds.Dataset).Select(e => e.Name));
        Assert.Equal(new[] { "mqtt-floor" }, ctx.Catalog.Search(new CatalogQuery { Tag = "iot" }).Select(e => e.Name));
        Assert.Equal(3, ctx.Catalog.List(ResourceKinds.Dataset).Count);
        Assert.Equal("graph", ctx.Catalog.Find(ResourceKinds.Dataset, "plant").Metadata["dataset_kind"]);
        Assert.Same(ctx.Datasets["orders"], ctx.Catalog.Find(ResourceKinds.Dataset, "orders").Resource);
    }

    // ── Extensions (20-15) ─────────────────────────────────────────

    [Fact]
    public void Extensions_Declare_Themselves_And_Dependencies_Are_Checked()
    {
        using var ctx = DataContext.Create();
        Assert.Contains(ctx.Extensions.For(ExtensionPoints.Storage), e => e.Descriptor.Name == "in-memory");
        Assert.Throws<InvalidOperationException>(() =>
            ctx.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, "layout", "1.0", dependencies: new[] { "graph-core" }), new object()));
        ctx.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, "graph-core", "2.1", platforms: new[] { "desktop" }), new object());
        ctx.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, "layout", "1.0", dependencies: new[] { "graph-core" }), new object());
        Assert.False(ctx.Extensions.Get<object>(ExtensionPoints.Operator, "graph-core") == null);
        Assert.False(ctx.Extensions.For(ExtensionPoints.Operator).Single(e => e.Descriptor.Name == "graph-core").Descriptor.Supports("webgl"));
        Assert.Throws<InvalidOperationException>(() => ctx.Extensions.Unregister(ExtensionPoints.Operator, "graph-core"));
    }

    // ── Platform (17.1-01, 17.2-05) ────────────────────────────────

    [Fact]
    public void Missing_Platform_Services_Are_Reported_Not_Faked()
    {
        var bare = new DataPlatform();
        var ex = Assert.Throws<CapabilityNotSupportedException>(() => DataPlatform.RequireFileSystem(bare));
        Assert.Equal("file-system", ex.Capability);
        Assert.Equal("capability_not_supported", ex.Code);
        Assert.Throws<CapabilityNotSupportedException>(() => DataPlatform.RequireNetwork(bare));
        Assert.False(bare.Capabilities.FileSystem);
        Assert.NotNull(bare.Scheduler);
    }

    // ── JSON (supporting) ──────────────────────────────────────────

    [Fact]
    public void Json_Preserves_Big_Numbers_And_Rejects_Malformed_Input()
    {
        var n = JsonNode.Parse("{\"big\": 123456789012345678901234567890, \"l\": -9223372036854775808}");
        Assert.Equal("123456789012345678901234567890", n["big"].NumberText);
        Assert.Equal(long.MinValue, n["l"].AsInt64());
        Assert.Throws<FormatException>(() => JsonNode.Parse("{\"a\":1,}"));
        Assert.Throws<FormatException>(() => JsonNode.Parse("{\"a\":1,\"a\":2}"));
        Assert.Throws<FormatException>(() => JsonNode.Parse("[1] x"));
        Assert.Equal("{\"s\":\"\\u0001\\n\"}", JsonNode.Object().Set("s", "\u0001\n").ToString());
    }
}
