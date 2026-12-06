using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>A sample dataset that can be loaded into a context (SPEC §20: extends through the extension registry).</summary>
    public interface ISampleDataset
    {
        string Name { get; }
        string Description { get; }

        /// <summary>Datasets it creates when loaded.</summary>
        IReadOnlyList<string> Datasets { get; }

        /// <summary>Creates the datasets in <paramref name="context"/>.</summary>
        void Load(DataContext context);
    }

    /// <summary>
    /// Sample datasets of a context. Built-ins and third-party samples are registered the same
    /// way, at <see cref="ExtensionPoints.SampleDataset"/>, and are discoverable in the catalog.
    /// </summary>
    public sealed class SampleDatasetCatalog
    {
        private readonly DataContext _context;

        internal SampleDatasetCatalog(DataContext context)
        {
            _context = context;
            Register(new Anscombe());
            Register(new SensorNetwork());
        }

        public void Register(ISampleDataset sample, string version = "1.0.0")
        {
            if (sample == null) throw new ArgumentNullException(nameof(sample));
            if (List().Any(s => s.Name == sample.Name)) throw new InvalidOperationException($"A sample named '{sample.Name}' already exists.");
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.SampleDataset, sample.Name, version, sample.Description,
                capabilities: sample.Datasets), sample);
        }

        public IReadOnlyList<ISampleDataset> List()
            => _context.Extensions.For(ExtensionPoints.SampleDataset).Select(e => e.Instance).OfType<ISampleDataset>().ToList();

        /// <summary>Loads a sample. If loading fails, the datasets it created are dropped again.</summary>
        public IReadOnlyList<Dataset> Load(string name)
        {
            var s = List().FirstOrDefault(x => x.Name == name) ?? throw new ResourceNotFoundException("sample dataset", name);
            var existing = s.Datasets.Where(_context.Datasets.Contains).ToList();
            if (existing.Count > 0) throw new InvalidOperationException($"Sample '{name}' would replace existing datasets: {string.Join(", ", existing)}.");
            try { s.Load(_context); }
            catch
            {
                foreach (var d in s.Datasets) _context.Datasets.Drop(d);
                throw;
            }
            return s.Datasets.Select(d => _context.Datasets[d]).ToList();
        }

        private static Dictionary<string, object> Row(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

        /// <summary>Anscombe's quartet: four x/y sets with nearly identical statistics and very different shapes.</summary>
        private sealed class Anscombe : ISampleDataset
        {
            public string Name => "anscombe";
            public string Description => "Anscombe's quartet (Anscombe 1973): four x/y series with the same mean, variance, correlation and regression line.";
            public IReadOnlyList<string> Datasets { get; } = new[] { "anscombe" };

            public void Load(DataContext context)
            {
                double[] x123 = { 10, 8, 13, 9, 11, 14, 6, 4, 12, 7, 5 };
                double[] x4 = { 8, 8, 8, 8, 8, 8, 8, 19, 8, 8, 8 };
                double[][] ys =
                {
                    new[] { 8.04, 6.95, 7.58, 8.81, 8.33, 9.96, 7.24, 4.26, 10.84, 4.82, 5.68 },
                    new[] { 9.14, 8.14, 8.74, 8.77, 9.26, 8.10, 6.13, 3.10, 9.13, 7.26, 4.74 },
                    new[] { 7.46, 6.77, 12.74, 7.11, 7.81, 8.84, 6.08, 5.39, 8.15, 6.42, 5.73 },
                    new[] { 6.58, 5.76, 7.71, 8.84, 8.47, 7.04, 5.25, 12.50, 5.56, 7.91, 6.89 }
                };
                var t = context.Datasets.CreateTable("anscombe", Schema.Builder().Key("id", DataType.Int32).Add("series", DataType.String)
                    .Add("x", DataType.Float64).Add("y", DataType.Float64).Build(), Description);
                var rows = new List<IDictionary<string, object>>();
                int id = 0;
                string[] names = { "I", "II", "III", "IV" };
                for (int s = 0; s < 4; s++)
                    for (int i = 0; i < 11; i++)
                        rows.Add(Row(("id", ++id), ("series", names[s]), ("x", s == 3 ? x4[i] : x123[i]), ("y", ys[s][i])));
                t.InsertMany(rows);
            }
        }

        /// <summary>A small synthetic plant: machines, a week of temperature readings and how machines feed each other.</summary>
        private sealed class SensorNetwork : ISampleDataset
        {
            public string Name => "sensor-network";
            public string Description => "Synthetic plant (deterministic): 12 machines, hourly temperature readings for 7 days with injected anomalies, and a feed graph.";
            public IReadOnlyList<string> Datasets { get; } = new[] { "sample_machines", "sample_readings", "sample_feeds" };

            public void Load(DataContext context)
            {
                var machines = context.Datasets.CreateTable("sample_machines", Schema.Builder()
                    .Add(new Field("machine_id", DataType.String, false).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
                    .Add("site", DataType.String).Add(new Field("risk", DataType.Float64).WithDescription("0 (low) … 1 (high)"))
                    .PrimaryKey("machine_id").Build(), "Machines (synthetic)");
                var readings = context.Datasets.CreateTable("sample_readings", Schema.Builder()
                    .Key("id", DataType.Int64)
                    .Add("machine_id", DataType.String)
                    .Add(new Field("time", DataType.Timestamp).WithRole(FieldRoles.EventTime))
                    .Add(new Field("temperature", DataType.Float64).WithUnit("degC").WithSemanticType("temperature"))
                    .ForeignKey(new ForeignKey(new[] { "machine_id" }, "sample_machines")).Build(), "Hourly temperature readings (synthetic)");
                var feeds = context.Datasets.CreateGraph("sample_feeds", description: "Which machine feeds which (synthetic)");
                var rng = new Random(20240601);
                var ids = Enumerable.Range(1, 12).Select(i => $"M{i:00}").ToList();
                machines.InsertMany(ids.Select((m, i) => (IDictionary<string, object>)Row(("machine_id", m), ("site", i < 6 ? "north" : "south"), ("risk", Math.Round(rng.NextDouble(), 2)))));
                var start = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
                var rows = new List<IDictionary<string, object>>();
                long n = 0;
                foreach (var m in ids)
                    for (int h = 0; h < 7 * 24; h++)
                    {
                        double temp = 55 + 5 * Math.Sin(h * Math.PI / 12) + rng.NextDouble() * 2;
                        if ((m == "M03" && h == 100) || (m == "M09" && h == 150)) temp += 40; // anomalies
                        rows.Add(Row(("id", ++n), ("machine_id", m), ("time", start.AddHours(h)), ("temperature", Math.Round(temp, 2))));
                    }
                readings.InsertMany(rows);
                foreach (var m in ids) feeds.AddNode(m);
                for (int i = 0; i + 1 < ids.Count; i++) if (i != 5) feeds.AddEdge(ids[i], ids[i + 1], "feeds");
                feeds.AddEdge("M03", "M08", "feeds");
                context.Identity.Map("machine", "sample_readings", "machine_id");
            }
        }
    }
}
