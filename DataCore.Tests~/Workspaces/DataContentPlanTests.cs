using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST P10 D: 10D-01 (DataContentPlan: JSON round trip, RunAsync order definitions → seeds, reports).</summary>
public class DataContentPlanTests
{
    private static void Write(InMemoryFileSystem fs, string path, string text)
    {
        using var s = fs.OpenWrite(path);
        var b = Encoding.UTF8.GetBytes(text);
        s.Write(b, 0, b.Length);
    }

    private static string Definitions()
    {
        var defs = new DataDefinitions();
        defs.Tables["cities"] = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int32).Build();
        defs.Queries["big"] = Query.From("cities").Where("pop", CompareOp.Greater, 1000).Plan;
        return defs.ToJson().ToJson();
    }

    private const string CitiesCsv = "id,name,pop\nakl,Auckland,1700\nwlg,Wellington,210\n";

    private static (InMemoryFileSystem Fs, DataContentPlan Plan) Fixture()
    {
        var fs = new InMemoryFileSystem();
        Write(fs, "content/defs.json", Definitions());
        Write(fs, "content/cities.csv", CitiesCsv);
        // Listed data first: the plan still runs definitions first.
        var plan = new DataContentPlan()
            .Add("content/cities.csv", ContentKinds.Data, dataset: "cities", key: new[] { "id" })
            .Add("content/defs.json");
        return (fs, plan);
    }

    [Fact]
    public void Json_Round_Trip_Keeps_Every_Field()
    {
        var plan = new DataContentPlan { Policy = SeedPolicy.UpgradeMerge, ContentVersion = "2026.12", ConnectSources = true };
        plan.Add("shipped:/defs.json", ContentKinds.Definitions);
        plan.Add(new ContentStep(new ContentItem("shipped:/data/cities.csv", "Assets/Data/cities.csv", ContentKinds.Data)
        {
            Dataset = "cities", Format = "csv", Platforms = new[] { "android", "webgl" }, AllowFields = new[] { "token_count" }
        }) { Key = new[] { "id" }, Policy = SeedPolicy.Replace, Name = "cities-seed" });
        plan.Add("asset:/levels", ContentKinds.Data, dataset: "levels");

        var json = plan.ToString();
        var back = DataContentPlan.Parse(json);
        Assert.Equal(json, back.ToString());
        Assert.Equal(SeedPolicy.UpgradeMerge, back.Policy);
        Assert.Equal("2026.12", back.ContentVersion);
        Assert.True(back.ConnectSources);
        var s = back.Steps[1];
        Assert.Equal("shipped:/data/cities.csv", s.Location);
        Assert.Equal("Assets/Data/cities.csv", s.Item.Source);
        Assert.Equal(ContentKinds.Data, s.Kind);
        Assert.Equal("cities", s.Dataset);
        Assert.Equal("csv", s.Item.Format);
        Assert.Equal(new[] { "android", "webgl" }, s.Item.Platforms);
        Assert.Equal(new[] { "id" }, s.Key);
        Assert.Equal(SeedPolicy.Replace, s.Policy);
        Assert.Equal("cities-seed", s.Name);
        Assert.Null(back.Steps[0].Policy);

        // The same steps as a content list for validation and the build; host assets are shipped by the host.
        var set = back.ToContentSet();
        Assert.Equal(new[] { "shipped:/defs.json", "shipped:/data/cities.csv" }, set.Items.Select(i => i.Location));
        Assert.Equal("2026.12", set.ContentVersion);
        Assert.Same(back.Steps[1].Item, set.Items[1]);
    }

    [Fact]
    public void Json_Is_Checked()
    {
        Assert.Throws<FormatException>(() => DataContentPlan.Parse("{\"format\":\"datacore-content\",\"items\":[]}"));
        Assert.Throws<FormatException>(() => DataContentPlan.Parse("{\"format\":\"datacore-content-plan\",\"version\":99}"));
        Assert.Throws<FormatException>(() => DataContentPlan.Parse("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a.csv\",\"policy\":\"Sometimes\"}]}"));
        Assert.Throws<FormatException>(() => DataContentPlan.Parse("{\"format\":\"datacore-content-plan\",\"steps\":[{\"kind\":\"data\"}]}"));
        Assert.True(DataContentPlan.Parse("{\"format\":\"datacore-content-plan\"}").IsEmpty);
    }

    [Fact]
    public async Task Runs_Definitions_First_Then_Seeds_In_Order()
    {
        var (fs, plan) = Fixture();
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });

        Assert.True(report.Succeeded, string.Join("; ", report.Problems));
        Assert.Equal(new[] { 1, 0 }, report.Steps.Select(s => s.Index));                  // definitions → seeds
        Assert.All(report.Steps, s => Assert.Equal(ContentStepStatus.Applied, s.Status));
        Assert.Equal(new[] { "defs", "cities" }, report.Seeds.Select(s => s.Source));

        // The declared table is filled, typed to its declared schema (pop Int32, not the inferred Int64), keyed by id.
        var cities = ctx.Datasets.GetTable("cities");
        Assert.Equal(2, cities.Count);
        Assert.Equal(DataType.Int32, cities.Schema["pop"].Type);
        Assert.Equal(1700, cities.Find("akl")["pop"]);
        Assert.Contains("declared table", report.Steps[1].Note);
        Assert.True(ctx.Queries.TryGetNamed("big", out _));
    }

    [Fact]
    public async Task An_Unchanged_Plan_Writes_Nothing_And_The_Users_Edits_Stay()
    {
        var (fs, plan) = Fixture();
        using var ctx = DataContext.Create();
        await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        ctx.Datasets.GetTable("cities").Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });

        var again = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        Assert.True(again.Succeeded);
        Assert.Equal("Te Whanganui-a-Tara", ctx.Datasets.GetTable("cities").Find("wlg")["name"]);
        Assert.All(again.Steps, s => Assert.NotEqual(ContentStepStatus.Failed, s.Status));
        var third = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        Assert.All(third.Steps, s => Assert.Equal(ContentStepStatus.Unchanged, s.Status));
    }

    [Fact]
    public async Task Failing_Steps_Are_Reported_Not_Thrown_And_Do_Not_Stop_The_Others()
    {
        var (fs, plan) = Fixture();
        plan.Steps.Insert(0, new ContentStep("content/missing.csv", ContentKinds.Data));
        plan.Add("asset:/levels", ContentKinds.Data);                                      // a host asset without a resolver
        plan.Add("content/readme.txt", ContentKinds.File);
        plan.Add(new ContentStep(new ContentItem("content/cities.csv", null, ContentKinds.Data) { Dataset = "mobile_only", Platforms = new[] { "android" } }));
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs, Platform = "desktop" });

        Assert.False(report.Succeeded);
        Assert.Equal(ContentStepStatus.Failed, report.Steps.Single(s => s.Step.Location == "content/missing.csv").Status);
        Assert.Contains("host asset", report.Steps.Single(s => s.Step.Location == "asset:/levels").Problems.Single());
        Assert.Equal(ContentStepStatus.Skipped, report.Steps.Single(s => s.Step.Location == "content/readme.txt").Status);
        Assert.Equal(ContentStepStatus.Skipped, report.Steps.Single(s => s.Step.Dataset == "mobile_only").Status);
        Assert.Equal(2, ctx.Datasets.GetTable("cities").Count);                            // the good steps ran
        Assert.False(ctx.Datasets.TryGet("mobile_only", out _));
        Assert.Equal(2, report.Problems.Count);
    }

    [Fact]
    public async Task A_Resolver_Supplies_Host_Content()
    {
        var plan = new DataContentPlan().Add("asset:/levels", ContentKinds.Data, dataset: "levels");
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, step => DataContentPlan.IsAsset(step.Location)
            ? ContentSource.Definitions("{\"format\":\"datacore-definitions\",\"version\":1,\"tables\":{\"levels\":{\"fields\":[{\"name\":\"n\",\"type\":\"int32\"}]}}}", "levels")
            : null);
        Assert.True(report.Succeeded, string.Join("; ", report.Problems));
        Assert.True(ctx.Datasets.TryGet("levels", out _));
    }

    [Fact]
    public async Task Authoring_Reads_Sources_Before_They_Are_Shipped()
    {
        var project = new InMemoryFileSystem();
        Write(project, "Assets/Data/cities.csv", CitiesCsv);
        var plan = new DataContentPlan().Add("shipped:/cities.csv", ContentKinds.Data, key: new[] { "id" }, source: "Assets/Data/cities.csv");
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, new ContentPlanRunOptions { SourceFileSystem = project });
        Assert.True(report.Succeeded, string.Join("; ", report.Problems));
        Assert.Equal(2, ctx.Datasets.GetTable("cities").Count);

        // Without the source file system, the location is read, and shipped: needs a mount: a failed step, not an exception.
        using var other = DataContext.Create();
        var failed = await plan.RunAsync(other);
        Assert.False(failed.Succeeded);
        Assert.Contains("shipped", failed.Problems.Single());
    }

    [Fact]
    public async Task Reloading_With_Replace_Refreshes_Views()
    {
        var (fs, plan) = Fixture();
        using var ctx = DataContext.Create();
        await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        var view = ctx.Views.Define("all", Query.From("cities").Plan);
        Assert.Equal(2, view.Result.Count);

        fs.Delete("content/cities.csv");
        Write(fs, "content/cities.csv", CitiesCsv + "chc,Christchurch,380\n");
        var reload = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs, Policy = SeedPolicy.Replace, Force = true });
        Assert.True(reload.Succeeded, string.Join("; ", reload.Problems));
        for (int i = 0; i < 100 && view.Result.Count != 3; i++) await Task.Delay(20);
        Assert.Equal(3, view.Result.Count);
        Assert.Equal(DataType.Int32, ctx.Datasets.GetTable("cities").Schema["pop"].Type);    // still the declared types
    }

    [Fact]
    public async Task Cancellation_Throws()
    {
        var (fs, plan) = Fixture();
        using var ctx = DataContext.Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs }, cts.Token));
    }

    // ── review fixes ───────────────────────────────────────────

    [Theory]
    [InlineData("{\"format\":5}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"version\":\"abc\"}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"version\":99999999999999999999999}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"connectSources\":\"yes\"}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"policy\":3}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"policy\":\"1\"}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"policy\":\"99\"}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a.csv\",\"key\":[1,{}]}]}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a.csv\",\"policy\":3}]}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a.csv\",\"policy\":\"-1\"}]}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":7}]}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a.csv\",\"platforms\":[1]}]}")]
    [InlineData("{\"format\":\"datacore-content-plan\",\"steps\":{}}")]
    [InlineData("not json")]
    public void Malformed_Plans_Throw_Only_FormatException(string json)
    {
        var ex = Record.Exception(() => DataContentPlan.Parse(json));
        Assert.IsType<FormatException>(ex);
    }

    [Theory]
    [InlineData("{\"format\":5,\"items\":[]}")]
    [InlineData("{\"format\":\"datacore-content\",\"version\":\"x\"}")]
    [InlineData("{\"format\":\"datacore-content\",\"items\":[{\"location\":1}]}")]
    [InlineData("{\"format\":\"datacore-content\",\"items\":[{\"location\":\"a\",\"platforms\":[{}]}]}")]
    public void Malformed_Content_Lists_Throw_Only_FormatException(string json)
        => Assert.IsType<FormatException>(Record.Exception(() => ContentSet.Parse(json)));

    [Fact]
    public void Policies_Are_Read_By_Name_Only()
    {
        Assert.Equal(SeedPolicy.Replace, DataContentPlan.Parse("{\"format\":\"datacore-content-plan\",\"policy\":\"replace\"}").Policy);
        Assert.Equal(SeedPolicy.UpgradeMerge, DataContentPlan.Parse("{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a.csv\",\"policy\":\"UpgradeMerge\"}]}").Steps[0].Policy);
    }

    [Fact]
    public async Task Rerunning_A_Plan_Keeps_The_Users_Data()
    {
        // What ReloadContentAsync does by default: the plan's own policy, never Replace.
        var (fs, plan) = Fixture();
        Write(fs, "content/towns.csv", "id,name\nt1,Taupo\n");
        plan.Add("content/towns.csv", ContentKinds.Data, key: new[] { "id" });
        using var ctx = DataContext.Create();
        await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        var cities = ctx.Datasets.GetTable("cities");
        cities.Patch("wlg", new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara" });
        cities.Insert(new Dictionary<string, object> { ["id"] = "nsn", ["name"] = "Nelson", ["pop"] = 50 });
        ctx.Datasets.Drop("towns");

        fs.Delete("content/cities.csv");
        Write(fs, "content/cities.csv", CitiesCsv + "chc,Christchurch,380\n");           // new content
        var again = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        Assert.True(again.Succeeded, string.Join("; ", again.Problems));
        Assert.Equal("Te Whanganui-a-Tara", cities.Find("wlg")["name"]);
        Assert.NotNull(cities.Find("nsn"));
        Assert.False(ctx.Datasets.TryGet("towns", out _), "a dataset the user deleted is not brought back");
    }

    [Fact]
    public async Task A_Source_With_Its_Own_Schema_Takes_The_Declared_Types_And_Key()
    {
        var (fs, plan) = Fixture();
        // A DataAsset-like source: its own schema (pop Int64) and the same key as the definitions.
        var own = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int64).Build();
        plan.Steps[0] = new ContentStep("asset:/cities", ContentKinds.Data, "cities");
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, new ContentPlanRunOptions
        {
            FileSystem = fs,
            Resolve = st => DataContentPlan.IsAsset(st.Location) ? ContentSource.File(fs, "content/cities.csv", "cities", new AroAro.DataCore.Connectivity.FormatOptions { Schema = own }, new[] { "id" }).Named("cities") : null
        });
        Assert.True(report.Succeeded, string.Join("; ", report.Problems));
        Assert.Equal(DataType.Int32, ctx.Datasets.GetTable("cities").Schema["pop"].Type);
        Assert.Equal(2, ctx.Datasets.GetTable("cities").Count);
    }

    [Fact]
    public async Task A_Key_That_Conflicts_With_The_Declared_One_Is_Named()
    {
        var (fs, plan) = Fixture();
        plan.Steps[0] = new ContentStep("content/cities.csv", ContentKinds.Data, "cities") { Key = new[] { "name" } };
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        var step = report.Steps.Single(s => s.Index == 0);
        Assert.Equal(ContentStepStatus.Failed, step.Status);
        Assert.Contains("(name) is not the key the definitions declare for 'cities' (id)", step.Problems.Single());
    }

    [Fact]
    public async Task Steps_With_The_Same_Seed_Name_Are_Refused_Until_Named()
    {
        var fs = new InMemoryFileSystem();
        Write(fs, "a/cities.csv", CitiesCsv);
        Write(fs, "b/cities.csv", CitiesCsv);
        var plan = new DataContentPlan().Add("a/cities.csv", ContentKinds.Data, dataset: "a").Add("b/cities.csv", ContentKinds.Data, dataset: "b");
        using var ctx = DataContext.Create();
        var report = await plan.RunAsync(ctx, new ContentPlanRunOptions { FileSystem = fs });
        var second = report.Steps.Single(s => s.Index == 1);
        Assert.Equal(ContentStepStatus.Failed, second.Status);
        Assert.Contains("also the name of step #0", second.Problems.Single());

        plan.Steps[1].Name = "cities-b";
        using var ok = DataContext.Create();
        Assert.True((await plan.RunAsync(ok, new ContentPlanRunOptions { FileSystem = fs })).Succeeded);
        var again = await plan.RunAsync(ok, new ContentPlanRunOptions { FileSystem = fs });
        Assert.All(again.Steps, st => Assert.Equal(ContentStepStatus.Unchanged, st.Status));
    }
}
