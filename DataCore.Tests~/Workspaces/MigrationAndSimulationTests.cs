using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST 5.3-14 (schema migration), 7.3-13 (simulation).</summary>
public class MigrationAndSimulationTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    public void Dispose() => _ctx.Dispose();

    private DataTable People()
    {
        var t = _ctx.Datasets.CreateTable("people", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String)
            .Add("age_text", DataType.String).Add("cm", DataType.Float64).Build());
        t.Insert(R(("id", 1), ("name", "Ann"), ("age_text", "34"), ("cm", 170.0)));
        t.Insert(R(("id", 2), ("name", "Bo"), ("age_text", null), ("cm", 180.0)));
        return t;
    }

    [Fact]
    public void Migrations_Rename_Convert_Compute_Add_And_Drop_Atomically()
    {
        var t = People();
        int before = t.Schema.Version;
        var changes = new List<DataChangeSet>();
        using var sub = _ctx.Changes.Subscribe(changes.Add);
        var m = new SchemaMigration("2024-06-people-v2", "ages as numbers, height in metres")
            .Rename("name", "full_name")
            .Convert("age_text", DataType.Int32)
            .Rename("age_text", "age")
            .Compute(new Field("m", DataType.Float64), Query.Col("cm") / 100.0)
            .Drop("cm")
            .Add(new Field("active", DataType.Bool).WithDefault(true));
        t.Migrate(m);
        Assert.Equal(new[] { "id", "full_name", "age", "m", "active" }, t.Schema.Fields.Select(f => f.Name));
        Assert.Equal(before + 1, t.Schema.Version);
        var ann = t.Find(1);
        Assert.Equal("Ann", ann["full_name"]);
        Assert.Equal(34, ann["age"]);
        Assert.Equal(1.7, (double)ann["m"], 10);
        Assert.Equal(true, ann["active"]);
        Assert.Null(t.Find(2)["age"]);
        Assert.Single(changes);                                       // one atomic change
        Assert.Contains("2024-06-people-v2", t.Metadata["schema.migrations"]);
        Assert.Throws<InvalidOperationException>(() => t.Migrate(m));   // not twice

        // Serializable: the same migration can travel with a project.
        var json = m.ToJson();
        Assert.Equal(json.ToJson(), SchemaMigration.FromJson(json).ToJson().ToJson());
    }

    [Fact]
    public void A_Failing_Step_Changes_Nothing()
    {
        var t = People();
        t.Insert(R(("id", 3), ("name", "Cy"), ("age_text", "unknown"), ("cm", 160.0)));
        var ex = Assert.Throws<ConstraintViolationException>(() => t.Migrate(new SchemaMigration("bad").Drop("cm").Convert("age_text", DataType.Int32)));
        Assert.Contains("unknown", ex.Message);
        Assert.True(t.Schema.Contains("cm"));
        Assert.Equal("34", t.Find(1)["age_text"]);
        Assert.Throws<ConstraintViolationException>(() => t.Migrate(new SchemaMigration("key").Drop("id")));
        Assert.Throws<ConstraintViolationException>(() => t.Migrate(new SchemaMigration("dup").Rename("name", "cm")));
        // Code conversions are allowed but not serializable.
        var custom = new SchemaMigration("custom").Convert("age_text", DataType.Int32, v => (string)v == "unknown" ? null : int.Parse((string)v));
        t.Migrate(custom);
        Assert.Null(t.Find(3)["age_text"]);
        Assert.Throws<InvalidOperationException>(() => custom.ToJson());
    }

    [Fact]
    public void Sir_Simulation_Runs_Scenarios_And_Conserves_Population()
    {
        var d = _ctx.Operators["sir_epidemic"].Descriptor;
        Assert.Equal("simulation", d.Domain);
        var single = _ctx.Jobs.RunAndWait("sir_epidemic", new Dictionary<string, OperatorInput>(),
            new Dictionary<string, object> { ["steps"] = 160, ["dt"] = 1.0 }).Table("trajectory");
        Assert.Equal(161, single.Count);
        foreach (var row in single.Rows)
            Assert.Equal(1000.0, (double)row[3] + (double)row[4] + (double)row[5], 6);
        // R0 = 3: the final epidemic size solves s = exp(-R0 (1 - s)) → about 94 % infected.
        double recovered = (double)single.Rows.Last()[5];
        // Reference: scipy.integrate.solve_ivp (rtol 1e-10) gives peak day 38, peak 300.62, recovered 940.52 at day 160.
        Assert.Equal(940.5161816539054, recovered, 2);
        var peak = single.Rows.OrderByDescending(r => (double)r[4]).First();
        Assert.Equal(38, (int)peak[1]);
        Assert.Equal(300.6229568215819, (double)peak[4], 2);

        var scen = _ctx.Datasets.CreateTable("scenarios", Schema.Builder().Key("scenario", DataType.String).Add("beta", DataType.Float64).Build());
        scen.Insert(R(("scenario", "baseline"), ("beta", 0.3)));
        scen.Insert(R(("scenario", "distancing"), ("beta", 0.15)));
        var multi = _ctx.Jobs.RunAndWait("sir_epidemic", new Dictionary<string, OperatorInput> { ["scenarios"] = "scenarios" },
            new Dictionary<string, object> { ["steps"] = 200 });
        var t = multi.Table("trajectory");
        Assert.Equal(2 * 201, t.Count);
        double PeakOf(string s) => t.Rows.Where(r => (string)r[0] == s).Max(r => (double)r[4]);
        Assert.True(PeakOf("distancing") < PeakOf("baseline") / 2);    // flattened curve
        Assert.Equal(2L, multi.Metrics["scenarios"]);

        var bad = _ctx.Datasets.CreateTable("bad", Schema.Builder().Key("scenario", DataType.String).Add("nope", DataType.Float64).Build());
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("sir_epidemic", new Dictionary<string, OperatorInput> { ["scenarios"] = "bad" }));
    }
}
