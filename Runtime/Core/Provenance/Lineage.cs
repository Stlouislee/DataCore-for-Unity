using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Provenance
{
    /// <summary>Package version, recorded in lineage and project manifests.</summary>
    public static class DataCoreInfo
    {
        public const string Version = "0.15.0";
    }

    /// <summary>A dataset (or view) and the version that was read.</summary>
    public readonly struct SourceVersion
    {
        public SourceVersion(string dataset, long version) { Dataset = dataset; Version = version; }
        public string Dataset { get; }
        public long Version { get; }
        public override string ToString() => $"{Dataset}@v{Version}";
    }

    /// <summary>
    /// How a result was produced (SPEC §13.3): sources and their versions, the query or operator
    /// (with version and parameters), times, seed, backend and environment. Records with an
    /// <see cref="Output"/> describe a dataset; those without are execution history.
    /// </summary>
    public sealed class LineageRecord
    {
        public string Id { get; internal set; } = Guid.NewGuid().ToString("N");

        /// <summary><c>operator</c>, <c>query</c>, <c>merge</c> or <c>import</c>.</summary>
        public string Kind { get; internal set; }
        public string Output { get; internal set; }
        public long? OutputVersion { get; internal set; }
        public string OutputPort { get; internal set; }
        public IReadOnlyList<SourceVersion> Sources { get; internal set; } = Array.Empty<SourceVersion>();

        /// <summary>The query plan (IR JSON) for query results.</summary>
        public string Query { get; internal set; }
        public string Operator { get; internal set; }
        public string OperatorVersion { get; internal set; }
        public JsonNode Parameters { get; internal set; } = JsonNode.Object();
        public DateTimeOffset StartedAt { get; internal set; }
        public DateTimeOffset? FinishedAt { get; internal set; }

        /// <summary><c>succeeded</c>, <c>failed</c>, <c>cancelled</c> or <c>running</c>.</summary>
        public string Status { get; internal set; } = "running";
        public int? Seed { get; internal set; }
        public string Backend { get; internal set; }
        public string Environment { get; internal set; }
        public bool Deterministic { get; internal set; } = true;

        /// <summary>True when an external or remote service did (part of) the work.</summary>
        public bool External { get; internal set; }

        /// <summary>Record-level lineage, when the operator provides it: output record key → source record keys.</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> RowMap { get; internal set; }

        internal LineageRecord CopyFor(string output, long? version, string port) => new LineageRecord
        {
            Kind = Kind, Output = output, OutputVersion = version, OutputPort = port, Sources = Sources, Query = Query, Operator = Operator,
            OperatorVersion = OperatorVersion, Parameters = Parameters, StartedAt = StartedAt, FinishedAt = FinishedAt, Status = Status, Seed = Seed,
            Backend = Backend, Environment = Environment, Deterministic = Deterministic, External = External
        };

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("id", Id).Set("kind", Kind).SetIf("output", Output);
            if (OutputVersion.HasValue) o.Set("output_version", OutputVersion.Value);
            o.SetIf("output_port", OutputPort)
             .Set("sources", JsonNode.Array(Sources.Select(s => JsonNode.Object().Set("dataset", s.Dataset).Set("version", s.Version))))
             .SetIf("query", Query).SetIf("operator", Operator).SetIf("operator_version", OperatorVersion).Set("parameters", Parameters)
             .Set("started_at", StartedAt.ToString("o")).SetIf("finished_at", FinishedAt?.ToString("o")).Set("status", Status)
             .SetIf("backend", Backend).SetIf("environment", Environment).Set("deterministic", Deterministic).Set("external", External);
            if (Seed.HasValue) o.Set("seed", (long)Seed.Value);
            if (RowMap != null)
            {
                var m = JsonNode.Object();
                foreach (var kv in RowMap) m.Set(kv.Key, JsonNode.Array(kv.Value.Select(JsonNode.From)));
                o.Set("row_map", m);
            }
            return o;
        }

        public static LineageRecord FromJson(JsonNode n) => new LineageRecord
        {
            Id = n.Required("id").AsString(), Kind = n.GetString("kind"), Output = n.GetString("output"),
            OutputVersion = n.Has("output_version") ? n.GetInt64("output_version") : (long?)null, OutputPort = n.GetString("output_port"),
            Sources = n.Required("sources").Items.Select(s => new SourceVersion(s.Required("dataset").AsString(), s.GetInt64("version"))).ToList(),
            Query = n.GetString("query"), Operator = n.GetString("operator"), OperatorVersion = n.GetString("operator_version"),
            Parameters = n["parameters"] ?? JsonNode.Object(),
            StartedAt = DateTimeOffset.Parse(n.Required("started_at").AsString(), System.Globalization.CultureInfo.InvariantCulture),
            FinishedAt = n.Has("finished_at") ? DateTimeOffset.Parse(n.GetString("finished_at"), System.Globalization.CultureInfo.InvariantCulture) : (DateTimeOffset?)null,
            Status = n.GetString("status", "succeeded"), Seed = n.Has("seed") ? (int)n.GetInt64("seed") : (int?)null, Backend = n.GetString("backend"),
            Environment = n.GetString("environment"), Deterministic = n.GetBoolean("deterministic", true), External = n.GetBoolean("external"),
            RowMap = n.Has("row_map") ? n["row_map"].Members.ToDictionary(m => m.Key, m => (IReadOnlyList<string>)m.Value.Items.Select(i => i.AsString()).ToList()) : null
        };

        public override string ToString() => $"{Kind} {Operator ?? "query"} → {Output ?? "(not saved)"} from {string.Join(", ", Sources)}";
    }

    /// <summary>Whether a result can be produced again exactly, and if not, why (SPEC §13.3).</summary>
    public sealed class Reproducibility
    {
        internal Reproducibility(IReadOnlyList<string> reasons) { Reasons = reasons; }
        public bool IsReproducible => Reasons.Count == 0;
        public IReadOnlyList<string> Reasons { get; }
    }

    /// <summary>
    /// Lineage of a context (SPEC §13.3): dataset-level and computation-level records, execution
    /// history, upstream/downstream traversal and reproducibility checks.
    /// </summary>
    public sealed class LineageStore
    {
        private readonly DataContext _context;
        private readonly List<LineageRecord> _records = new List<LineageRecord>();

        internal LineageStore(DataContext context) { _context = context; }

        public event Action<LineageRecord> Recorded;

        public void Record(LineageRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            lock (_records)
            {
                _records.Add(record);
                if (_records.Count > 10_000)
                {
                    int i = _records.FindIndex(r => r.Output == null);   // execution history goes first, then the oldest dataset record
                    _records.RemoveAt(i >= 0 ? i : 0);
                }
            }
            Recorded?.Invoke(record);
        }

        /// <summary>Every record, newest first (execution history, SPEC §15.1 Provenance).</summary>
        public IReadOnlyList<LineageRecord> History { get { lock (_records) return _records.AsEnumerable().Reverse().ToList(); } }

        /// <summary>Records that produced versions of a dataset, newest first.</summary>
        public IReadOnlyList<LineageRecord> For(string dataset) => History.Where(r => r.Output == dataset).ToList();

        public LineageRecord Latest(string dataset) => For(dataset).FirstOrDefault();

        /// <summary>Every dataset a dataset was (transitively) derived from.</summary>
        public IReadOnlyList<string> Upstream(string dataset)
        {
            var seen = new List<string>();
            var queue = new Queue<string>(new[] { dataset });
            while (queue.Count > 0)
            {
                var d = queue.Dequeue();
                foreach (var s in Latest(d)?.Sources ?? Array.Empty<SourceVersion>())
                    if (s.Dataset != dataset && !seen.Contains(s.Dataset)) { seen.Add(s.Dataset); queue.Enqueue(s.Dataset); }
            }
            return seen;
        }

        /// <summary>Every dataset derived (transitively) from a dataset.</summary>
        public IReadOnlyList<string> Downstream(string dataset)
        {
            var outputs = History.Where(r => r.Output != null).GroupBy(r => r.Output).Select(g => g.First()).ToList();
            var seen = new List<string>();
            var queue = new Queue<string>(new[] { dataset });
            while (queue.Count > 0)
            {
                var d = queue.Dequeue();
                foreach (var r in outputs.Where(r => r.Sources.Any(s => s.Dataset == d)))
                    if (r.Output != dataset && !seen.Contains(r.Output)) { seen.Add(r.Output); queue.Enqueue(r.Output); }
            }
            return seen;
        }

        /// <summary>
        /// Can this record be reproduced exactly? Not when a source version is no longer available
        /// (neither current nor pinned), when a non-deterministic step ran without a seed, or when
        /// an external service did the work.
        /// </summary>
        public Reproducibility Check(LineageRecord r)
        {
            var reasons = new List<string>();
            foreach (var s in r.Sources)
                if (!_context.Versions.IsAvailable(s.Dataset, s.Version))
                    reasons.Add($"source '{s.Dataset}' v{s.Version} is no longer available" +
                        (_context.Datasets.TryGet(s.Dataset, out var d) ? $" (now v{d.Version}; pin versions to keep them)" : " (dataset removed)"));
            if (!r.Deterministic && !r.Seed.HasValue) reasons.Add("a non-deterministic step ran without a seed");
            if (r.External) reasons.Add($"an external service ran it ({r.Backend})");
            if (r.Status != "succeeded") reasons.Add("it did not complete");
            return new Reproducibility(reasons);
        }

        internal void Load(IEnumerable<LineageRecord> records)
        {
            lock (_records) _records.AddRange(records);
        }

        internal static JsonNode ValueJson(object v)
        {
            switch (v)
            {
                case null: return JsonNode.Null;
                case string s: return JsonNode.From(s);
                case bool b: return JsonNode.From(b);
                case IEnumerable<object> list: return JsonNode.Array(list.Select(ValueJson));
                default:
                    try { return DataValues.ToJson(v, Plan.LiteralExpr.InferType(v)); }
                    catch (ArgumentException) { return JsonNode.From(v.ToString()); }
            }
        }

        internal string Environment(string backend)
            => $"DataCore {DataCoreInfo.Version}; platform {_context.Platform.Capabilities.Platform}; backend {backend ?? "managed"}";
    }
}
