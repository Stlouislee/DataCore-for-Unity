using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// A compiled, executable plan node: knows its output fields and produces rows on demand.
    /// Pipelined operators (scan, filter, project, limit) stream; others materialize.
    /// </summary>
    public abstract class PhysicalNode
    {
        protected PhysicalNode(string op, IReadOnlyList<QueryField> fields, params PhysicalNode[] children)
        {
            Operator = op;
            Fields = fields;
            Children = children;
        }

        public string Operator { get; }
        public IReadOnlyList<QueryField> Fields { get; }
        public IReadOnlyList<PhysicalNode> Children { get; }

        /// <summary>Which engine runs this node (<c>managed</c>, or a provider name).</summary>
        public virtual string Engine => "managed";

        /// <summary>One-line detail for EXPLAIN.</summary>
        public virtual string Detail => "";

        /// <summary>Rows produced in the last run (EXPLAIN ANALYZE).</summary>
        public long RowsProduced { get; private set; }

        /// <summary>Time spent in this operator and its inputs in the last run (EXPLAIN ANALYZE).</summary>
        public TimeSpan Elapsed => TimeSpan.FromTicks((long)(_ticks * (TimeSpan.TicksPerSecond / (double)System.Diagnostics.Stopwatch.Frequency)));

        /// <summary>Time spent in this operator itself (inputs excluded).</summary>
        public TimeSpan SelfTime { get { var t = Elapsed - TimeSpan.FromTicks(Children.Sum(c => c.Elapsed.Ticks)); return t < TimeSpan.Zero ? TimeSpan.Zero : t; } }

        private long _ticks;

        /// <summary>Whether this node runs on column chunks in the current plan (see <see cref="Columnar.Mark"/>).</summary>
        public bool IsColumnar => Columnar;

        internal bool Columnar { get; set; }

        /// <summary>Whether the node can produce chunks (<see cref="ProduceChunks"/>).</summary>
        internal virtual bool SupportsChunks => false;

        private protected virtual IEnumerable<Chunk> ProduceChunks(QueryEnvironment env) => throw new NotSupportedException(Operator + " has no columnar form.");

        /// <summary>The output as rows (converted from chunks when the node runs columnar).</summary>
        internal IEnumerable<object[]> Run(QueryEnvironment env) => Columnar ? RowsFromChunks(env) : RunRows(env);

        /// <summary>The output as chunks (batched from rows when the node runs row by row).</summary>
        internal IEnumerable<Chunk> RunChunks(QueryEnvironment env) => Columnar ? TimedChunks(env) : Batch(RunRows(env));

        private IEnumerable<object[]> RowsFromChunks(QueryEnvironment env)
        {
            foreach (var ch in TimedChunks(env))
                for (int k = 0; k < ch.Active; k++) yield return ch.RowAt(ch.Row(k));
        }

        private IEnumerable<Chunk> Batch(IEnumerable<object[]> rows)
        {
            var buffer = new List<object[]>(Chunk.Size);
            foreach (var r in rows)
            {
                buffer.Add(r);
                if (buffer.Count == Chunk.Size) { yield return Plan.Columnar.FromRows(Fields, buffer); buffer = new List<object[]>(Chunk.Size); }
            }
            if (buffer.Count > 0) yield return Plan.Columnar.FromRows(Fields, buffer);
        }

        private IEnumerable<Chunk> TimedChunks(QueryEnvironment env)
        {
            env.TickChunk();
            RowsProduced = 0;
            _ticks = 0;
            using (var e = ProduceChunks(env).GetEnumerator())
            {
                while (true)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool more = e.MoveNext();
                    _ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    if (!more) yield break;
                    env.TickChunk();
                    RowsProduced += e.Current.Active;
                    yield return e.Current;
                }
            }
        }

        private IEnumerable<object[]> RunRows(QueryEnvironment env)
        {
            env.Tick();
            RowsProduced = 0;
            _ticks = 0;
            using (var e = Produce(env).GetEnumerator())
            {
                while (true)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool more = e.MoveNext();
                    _ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    if (!more) yield break;
                    env.Tick();
                    RowsProduced++;
                    yield return e.Current;
                }
            }
        }

        /// <summary>The operator tree with rows and timings of the last run, for debuggers.</summary>
        public QueryProfile Profile() => new QueryProfile(Operator, Detail, Engine, RowsProduced, Elapsed, SelfTime, Children.Select(c => c.Profile()).ToList(), Columnar);

        private protected abstract IEnumerable<object[]> Produce(QueryEnvironment env);

        internal void Explain(System.Text.StringBuilder sb, int depth, bool analyze)
        {
            sb.Append(' ', depth * 2).Append(Operator);
            if (Detail.Length > 0) sb.Append(' ').Append(Detail);
            sb.Append("  [").Append(Engine).Append(Columnar ? ", columnar" : "").Append("] -> (").Append(string.Join(", ", Fields.Select(f => f.Name + ":" + f.Type))).Append(')');
            if (analyze) sb.Append("  rows=").Append(RowsProduced).Append(" time=").Append(Elapsed.TotalMilliseconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append("ms");
            sb.Append('\n');
            foreach (var c in Children) c.Explain(sb, depth + 1, analyze);
        }
    }

    /// <summary>One operator of an executed plan (SPEC §16 Query Debugger: 查询计划、算子耗时).</summary>
    public sealed class QueryProfile
    {
        internal QueryProfile(string op, string detail, string engine, long rows, TimeSpan elapsed, TimeSpan self, IReadOnlyList<QueryProfile> children, bool columnar = false)
        { Operator = op; Detail = detail; Engine = engine; Rows = rows; Elapsed = elapsed; SelfTime = self; Children = children; Columnar = columnar; }
        /// <summary>Whether the operator ran on column chunks rather than row by row.</summary>
        public bool Columnar { get; }
        public string Operator { get; }
        public string Detail { get; }
        public string Engine { get; }
        public long Rows { get; }
        public TimeSpan Elapsed { get; }
        public TimeSpan SelfTime { get; }
        public IReadOnlyList<QueryProfile> Children { get; }
        public IEnumerable<QueryProfile> All() => new[] { this }.Concat(Children.SelectMany(c => c.All()));
        public AroAro.DataCore.Serialization.JsonNode ToJson() => AroAro.DataCore.Serialization.JsonNode.Object().Set("operator", Operator).Set("detail", Detail).Set("engine", Engine)
            .Set("rows", Rows).Set("columnar", Columnar).Set("ms", AroAro.DataCore.Serialization.JsonNode.From(Elapsed.TotalMilliseconds)).Set("self_ms", AroAro.DataCore.Serialization.JsonNode.From(SelfTime.TotalMilliseconds))
            .Set("children", AroAro.DataCore.Serialization.JsonNode.Array(Children.Select(c => c.ToJson())));
    }

    /// <summary>Execution limits and controls (SPEC §7.2, §19 Query Safety).</summary>
    public sealed class QueryOptions
    {
        public static QueryOptions Default => new QueryOptions();

        /// <summary>Fail when the result has more rows (protects UI and memory). Default 1,000,000.</summary>
        public long MaxResultRows { get; set; } = 1_000_000;

        /// <summary>Fail when more source rows than this are read. Default unlimited.</summary>
        public long? MaxScannedRows { get; set; }

        /// <summary>Fail when execution takes longer. Default none.</summary>
        public TimeSpan? Timeout { get; set; }

        public CancellationToken Cancellation { get; set; }

        /// <summary>Allow pushing work to execution providers (off: everything runs in the managed reference engine).</summary>
        public bool AllowPushdown { get; set; } = true;

        /// <summary>Allow execution providers that send data off the device (SPEC §17.2).</summary>
        public bool AllowRemoteExecution { get; set; }

        /// <summary>
        /// Run operators that support it on column chunks (default). Off: everything runs row by row in the
        /// reference engine. Results are the same either way.
        /// </summary>
        public bool Columnar { get; set; } = DefaultColumnar;

        /// <summary>Process-wide default for <see cref="Columnar"/> (tests run the suite both ways).</summary>
        internal static bool DefaultColumnar = true;

        /// <summary>Memory budget for operators run inside the query (compute nodes), like <c>ExecutionOptions.MemoryBudgetMB</c>.</summary>
        public long? MemoryBudgetMB { get; set; }
    }

    /// <summary>Everything compilation and execution need: context, parameters, functions, limits.</summary>
    internal sealed class QueryEnvironment
    {
        private readonly DateTime _started = DateTime.UtcNow;
        private long _ticks;
        private long _scanned;

        public QueryEnvironment(DataContext context, ParameterValues parameters, QueryOptions options, FunctionRegistry functions, QueryEngine engine)
        {
            Context = context;
            Parameters = parameters ?? ParameterValues.None;
            Options = options ?? QueryOptions.Default;
            Functions = functions;
            Engine = engine;
        }

        public DataContext Context { get; }
        public ParameterValues Parameters { get; }
        public QueryOptions Options { get; }
        public FunctionRegistry Functions { get; }
        public QueryEngine Engine { get; }
        public TypeResolver Types => Context.Types;

        /// <summary>Set when a non-deterministic function (e.g. <c>now()</c>) is used.</summary>
        public bool NonDeterministic { get; set; }

        /// <summary>When true, parameters may be declared without values (validation only).</summary>
        public bool ValidateOnly { get; set; }

        public bool UsesRemote { get; set; }

        public HashSet<string> SourcesRead { get; } = new HashSet<string>(StringComparer.Ordinal);

        public HashSet<string> DatasetsRead { get; } = new HashSet<string>(StringComparer.Ordinal);
        public Dictionary<string, long> VersionsRead { get; } = new Dictionary<string, long>(StringComparer.Ordinal);

        public Dictionary<string, long> ParametersRead { get; } = new Dictionary<string, long>(StringComparer.Ordinal);

        /// <summary>Global stamp of every input read, keyed <c>dataset:…</c>, <c>parameter:…</c>, <c>selection:…</c>, <c>view:…</c>, <c>identity</c>.</summary>
        public Dictionary<string, long> Stamps { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
        public Dictionary<string, long> SelectionsRead { get; } = new Dictionary<string, long>(StringComparer.Ordinal);

        public (object Value, DataType Type) Parameter(string name, string path, bool list = false)
        {
            if (!Parameters.TryGet(name, out var value, out var type, out bool hasValue))
            {
                // Not supplied with the call: use the context's reactive parameter of that name (SPEC §8).
                if (Context.Parameters.TryGet(name, out var dp))
                {
                    var (v, t, stamp) = dp.Read();
                    ParametersRead[name] = dp.Version;
                    Stamps["parameter:" + name] = stamp;
                    return (v, t);
                }
                if (list && Context.Selections.TryGet(name, out var sel))
                {
                    if (sel.Kind != Reactive.SelectionKind.Point && sel.Kind != Reactive.SelectionKind.Graph && sel.Kind != Reactive.SelectionKind.Empty)
                        throw new QueryValidationException($"Selection '{name}' is a {sel.Kind} selection; only id (point or graph) selections can be used as a list of ids.", path);
                    SelectionsRead[name] = sel.Version;
                    Stamps["selection:" + name] = sel.Stamp;
                    return (sel.Kind == Reactive.SelectionKind.Graph ? sel.NodeIds : sel.Ids, null);
                }
                // Validation without values (named queries, explain): the type is unknown until run time.
                if (ValidateOnly) return (null, DataType.Null);
                throw new QueryValidationException($"Parameter '{name}' has no value.", path);
            }
            if (!hasValue && !ValidateOnly)
                throw new QueryValidationException($"Parameter '{name}' is declared but has no value.", path);
            if (list) return (value, type);
            if (type == null) type = LiteralExpr.InferType(value); // null without a declared type is an untyped NULL
            if (!DataValues.TryNormalize(value, type, out var normalized, out var err, Types))
                throw new QueryValidationException($"Parameter '{name}': {err}", path);
            return (normalized, type);
        }

        public PhysicalNode CompileSubplan(PlanNode plan, string path) => Engine.Compile(plan, this, path);

        /// <summary>Called per produced row: cancellation and timeout checks.</summary>
        public void Tick()
        {
            Options.Cancellation.ThrowIfCancellationRequested();
            if ((++_ticks & 63) != 0) return;
            if (Options.Timeout.HasValue && DateTime.UtcNow - _started > Options.Timeout.Value)
                throw new QueryLimitException("timeout", (long)Options.Timeout.Value.TotalMilliseconds, $"Query exceeded its timeout of {Options.Timeout.Value.TotalMilliseconds:0} ms.");
        }

        /// <summary>Called per chunk: cancellation and timeout checks.</summary>
        public void TickChunk()
        {
            Options.Cancellation.ThrowIfCancellationRequested();
            if (Options.Timeout.HasValue && DateTime.UtcNow - _started > Options.Timeout.Value)
                throw new QueryLimitException("timeout", (long)Options.Timeout.Value.TotalMilliseconds, $"Query exceeded its timeout of {Options.Timeout.Value.TotalMilliseconds:0} ms.");
        }

        public void Scanned(long rows)
        {
            _scanned += rows;
            if (Options.MaxScannedRows.HasValue && _scanned > Options.MaxScannedRows.Value)
                throw new QueryLimitException("max_scanned_rows", Options.MaxScannedRows.Value, $"Query read more than {Options.MaxScannedRows.Value} source rows.");
        }

        public long ScannedRows => _scanned;
    }

    /// <summary>Null-safe composite key for grouping, distinct and hash joins.</summary>
    internal readonly struct ValuesKey : IEquatable<ValuesKey>
    {
        private readonly object[] _values;
        private readonly int _hash;

        public ValuesKey(object[] values)
        {
            _values = values;
            unchecked
            {
                int h = 17;
                foreach (var v in values) h = h * 31 + ValueEqualityComparer.Instance.GetHashCode(v);
                _hash = h;
            }
        }

        public object[] Values => _values;

        public bool Equals(ValuesKey other)
        {
            if (_hash != other._hash || _values.Length != other._values.Length) return false;
            for (int i = 0; i < _values.Length; i++)
            {
                var a = _values[i]; var b = other._values[i];
                if (a == null || b == null) { if (a != b) return false; continue; }
                if (!ValueEqualityComparer.Instance.Equals(a, b)) return false;
            }
            return true;
        }

        public override bool Equals(object obj) => obj is ValuesKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    // ── Sources ─────────────────────────────────────────────────────

    /// <summary>
    /// Something a plan can scan besides a context dataset: a connector table, a legacy store, a
    /// remote service (SPEC §6). Sources that can filter or limit near the data say so through
    /// <see cref="IPushdownSource"/>; everything else is done by the managed engine.
    /// </summary>
    public interface IQuerySource
    {
        string Name { get; }
        Schema Schema { get; }

        /// <summary>Whether the source sends queries off the device (subject to <see cref="QueryOptions.AllowRemoteExecution"/>).</summary>
        bool IsRemote { get; }

        IEnumerable<object[]> Scan(CancellationToken ct);
    }

    /// <summary>A source whose content has a global stamp (views): scans capture rows and stamp together.</summary>
    internal interface IStampedSource : IQuerySource
    {
        (QueryResult Result, long Stamp) Capture();
    }

    /// <summary>A source that can evaluate some filters and limits itself (SPEC §7.2 算子下推).</summary>
    /// <remarks>
    /// Contract: a pushed-down filter must keep exactly the rows the managed engine would keep.
    /// A source that cannot guarantee that for a predicate must decline it (return false) —
    /// declining is always correct, just slower.
    /// </remarks>
    public interface IPushdownSource : IQuerySource
    {
        /// <summary>Name of the engine for EXPLAIN, e.g. <c>litedb</c>.</summary>
        string EngineName { get; }

        bool CanFilter(ScalarExpr predicate);

        /// <summary>
        /// Rows matching <paramref name="predicate"/> (if not null), at most <paramref name="limit"/>
        /// (if set) — or <c>null</c> to decline at run time (e.g. the data changed so equivalence can
        /// no longer be proven); the engine then scans and filters itself.
        /// </summary>
        IEnumerable<object[]> ScanWhere(ScalarExpr predicate, long? limit, CancellationToken ct);
    }

    internal sealed class SourceScan : PhysicalNode
    {
        private readonly IQuerySource _source;
        private readonly ScalarExpr _pushedFilter;
        private readonly long? _pushedLimit;
        private readonly Compiled _fallbackFilter;
        private bool _declined;

        public SourceScan(IQuerySource source, IReadOnlyList<QueryField> fields, ScalarExpr pushedFilter = null, long? pushedLimit = null, Compiled fallbackFilter = null)
            : base("scan", fields)
        {
            _source = source;
            _pushedFilter = pushedFilter;
            _pushedLimit = pushedLimit;
            _fallbackFilter = fallbackFilter;
        }

        public override string Engine => _source is IPushdownSource p && (_pushedFilter != null || _pushedLimit != null) && !_declined ? p.EngineName : "managed";

        /// <summary>Columnar sources are read in columns unless the scan pushes work to the source.</summary>
        internal override bool SupportsChunks => _source is IColumnarQuerySource && _pushedFilter == null && _pushedLimit == null && _fallbackFilter == null;

        private protected override IEnumerable<Chunk> ProduceChunks(QueryEnvironment env)
        {
            foreach (var batch in ((IColumnarQuerySource)_source).ScanColumns(env.Options.Cancellation))
            {
                if (batch.Count == 0) continue;
                if (batch.Schema.Fields.Count != Fields.Count)
                    throw new QueryExecutionException($"Source '{_source.Name}' returned {batch.Schema.Fields.Count} columns; its schema has {Fields.Count}.");
                env.Scanned(batch.Count);
                yield return batch.ToChunk();
            }
        }

        public override string Detail => _source.Name
            + (_pushedFilter != null ? " where " + QueryEngine.Describe(_pushedFilter) : "")
            + (_pushedLimit != null ? " limit " + _pushedLimit : "")
            + (_declined ? " (declined at run time; filtered here)" : "");

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            IEnumerable<object[]> rows = null;
            if (_source is IPushdownSource p && (_pushedFilter != null || _pushedLimit != null))
            {
                rows = p.ScanWhere(_pushedFilter, _pushedLimit, env.Options.Cancellation);
                _declined = rows == null;
            }
            if (rows == null)
            {
                rows = _source.Scan(env.Options.Cancellation);
                if (_fallbackFilter != null) rows = rows.Where(r => _fallbackFilter.Eval(r) is bool b && b);
                if (_pushedLimit.HasValue) rows = rows.Take((int)Math.Min(_pushedLimit.Value, int.MaxValue));
            }
            foreach (var r in rows)
            {
                env.Scanned(1);
                yield return r;
            }
        }
    }

    /// <summary>Reads a context dataset's snapshot, optionally through a key or index lookup.</summary>
    internal sealed class DatasetScan : PhysicalNode
    {
        private readonly Func<IEnumerable<DataRecord>> _records;
        private readonly string _detail;
        private readonly string _cacheKey;
        private readonly Func<long> _version;
        private bool _cached;

        /// <param name="cacheKey">For full scans: where column vectors of the snapshot may be cached (with <paramref name="version"/>).</param>
        public DatasetScan(IReadOnlyList<QueryField> fields, Func<IEnumerable<DataRecord>> records, string detail, string cacheKey = null, Func<long> version = null)
            : base("scan", fields)
        {
            _records = records;
            _detail = detail;
            _cacheKey = cacheKey == null ? null : cacheKey + "|" + string.Join(",", fields.Select(f => f.Type.ToString()));
            _version = version;
        }

        public override string Detail => _detail + (_cached ? " (cached columns)" : "");

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            foreach (var r in _records())
            {
                env.Scanned(1);
                var row = new object[Fields.Count];
                for (int i = 0; i < row.Length; i++) row[i] = r[i];
                yield return row;
            }
        }

        internal override bool SupportsChunks => true;

        private protected override IEnumerable<Chunk> ProduceChunks(QueryEnvironment env)
        {
            var records = _records();
            var cache = _cacheKey != null && env.Context.CurrentTransaction == null ? env.Engine.ColumnCache : null;
            long version = _version?.Invoke() ?? 0;
            var hit = cache?.TryGet(_cacheKey, records, version);
            _cached = hit != null;
            if (hit != null)
            {
                foreach (var ch in hit) { env.Scanned(ch.Count); yield return ch; }
                yield break;
            }
            var built = cache != null ? new List<Chunk>() : null;
            long bytes = 0;
            int w = Fields.Count;
            var boxes = NewBoxes(w);
            int n = 0;
            foreach (var r in records)
            {
                for (int c = 0; c < w; c++) boxes[c][n] = r[c];
                if (++n == Chunk.Size)
                {
                    var ch = Build(boxes, n);
                    if (built != null) { built.Add(ch); bytes += Plan.Columnar.Bytes(ch); if (bytes > cache.BudgetBytes) built = null; }
                    env.Scanned(n);
                    yield return ch;
                    boxes = NewBoxes(w); n = 0;
                }
            }
            if (n > 0)
            {
                var ch = Build(boxes, n);
                if (built != null) { built.Add(ch); bytes += Plan.Columnar.Bytes(ch); }
                env.Scanned(n);
                yield return ch;
            }
            if (built != null && bytes <= cache.BudgetBytes) cache.Put(_cacheKey, records, version, built, bytes); // only a complete scan is kept
        }

        private static object[][] NewBoxes(int w)
        {
            var b = new object[w][];
            for (int c = 0; c < w; c++) b[c] = new object[Chunk.Size];
            return b;
        }

        private Chunk Build(object[][] boxes, int n)
        {
            var cols = new ColumnVector[boxes.Length];
            for (int c = 0; c < cols.Length; c++)
            {
                var b = boxes[c];
                if (n < b.Length) Array.Resize(ref b, n);
                cols[c] = Plan.Columnar.FromBoxes(b, Fields[c].Type);
            }
            return new Chunk(n, cols, null, n);
        }
    }

    internal sealed class ValuesScan : PhysicalNode
    {
        private readonly IReadOnlyList<object[]> _rows;
        public ValuesScan(IReadOnlyList<QueryField> fields, IReadOnlyList<object[]> rows) : base("values", fields) { _rows = rows; }
        public override string Detail => _rows.Count + " rows";
        private protected override IEnumerable<object[]> Produce(QueryEnvironment env) => _rows.Select(r => (object[])r.Clone());
    }

    // ── Relational operators ─────────────────────────────────────────

    internal sealed class FilterOp : PhysicalNode
    {
        private readonly Compiled _predicate;
        private readonly string _text;

        public FilterOp(PhysicalNode input, Compiled predicate, string text) : base("filter", input.Fields, input)
        {
            _predicate = predicate;
            _text = text;
        }

        public override string Detail => _text;

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            foreach (var row in Children[0].Run(env))
                if (_predicate.Eval(row) is bool b && b) yield return row;
        }

        internal override bool SupportsChunks => true;

        private protected override IEnumerable<Chunk> ProduceChunks(QueryEnvironment env)
        {
            var arena = new Arena();
            foreach (var ch in Children[0].RunChunks(env))
            {
                int n = ch.Active;
                if (n == 0) continue;
                int[] sel = null;
                int m = 0;
                Exception failed = null;
                try
                {
                    // The predicate's vectors die here, so they come from the arena (no allocation per chunk once warm).
                    using (arena.Enter())
                    {
                        arena.Reset();
                        var v = Plan.Columnar.Eval(_predicate, ch, ch.Sel, n);
                        var scratch = Arena.Ints(n);
                        if (v is BoolVec bv)
                        {
                            for (int k = 0; k < n; k++) { int i = ch.Row(k); if (!bv.Nulls[i] && bv.Values[i]) scratch[m++] = i; }
                        }
                        else
                        {
                            for (int k = 0; k < n; k++) { int i = ch.Row(k); if (v.Get(i) is bool b && b) scratch[m++] = i; }
                        }
                        if (m > 0) { sel = new int[m]; Array.Copy(scratch, sel, m); } // escapes with the chunk
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { failed = ex; }
                if (failed != null)
                {
                    // Replay the chunk row by row: rows before the failing one go on, then the row engine's error.
                    var kept = new List<int>();
                    Exception error = null;
                    for (int k = 0; k < n && error == null; k++)
                    {
                        int i = ch.Row(k);
                        try { if (_predicate.Eval(ch.RowAt(i)) is bool b && b) kept.Add(i); }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) { error = ex; }
                    }
                    if (kept.Count > 0) yield return new Chunk(ch.Count, ch.Columns, kept.ToArray(), kept.Count);
                    if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                    continue;
                }
                if (m > 0) yield return new Chunk(ch.Count, ch.Columns, sel, m);
            }
        }
    }

    internal sealed class ProjectOp : PhysicalNode
    {
        private readonly Compiled[] _exprs;

        public ProjectOp(PhysicalNode input, IReadOnlyList<QueryField> fields, Compiled[] exprs) : base("project", fields, input) { _exprs = exprs; }

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            foreach (var row in Children[0].Run(env))
            {
                var o = new object[_exprs.Length];
                for (int i = 0; i < o.Length; i++) o[i] = _exprs[i].Eval(row);
                yield return o;
            }
        }

        internal override bool SupportsChunks => true;

        private protected override IEnumerable<Chunk> ProduceChunks(QueryEnvironment env)
        {
            foreach (var ch in Children[0].RunChunks(env))
            {
                int n = ch.Active;
                if (n == 0) continue;
                var cols = new ColumnVector[_exprs.Length];
                Exception failed = null;
                try { using (Arena.None()) for (int i = 0; i < cols.Length; i++) cols[i] = Plan.Columnar.Eval(_exprs[i], ch, ch.Sel, n); }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { failed = ex; }
                if (failed != null)
                {
                    // Replay row by row so the first error is the row engine's (row order, then field order).
                    var rows = new List<object[]>();
                    Exception error = null;
                    for (int k = 0; k < n && error == null; k++)
                    {
                        var input = ch.RowAt(ch.Row(k));
                        var o = new object[_exprs.Length];
                        try { for (int i = 0; i < o.Length; i++) o[i] = _exprs[i].Eval(input); rows.Add(o); }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) { error = ex; }
                    }
                    if (rows.Count > 0) yield return Plan.Columnar.FromRows(Fields, rows);
                    if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                    continue;
                }
                yield return new Chunk(ch.Count, cols, ch.Sel, n);
            }
        }
    }

    internal sealed class LimitOp : PhysicalNode
    {
        private readonly long? _limit;
        private readonly long _offset;

        public LimitOp(PhysicalNode input, long? limit, long offset) : base("limit", input.Fields, input) { _limit = limit; _offset = offset; }

        public override string Detail => (_limit.HasValue ? "limit " + _limit : "") + (_offset > 0 ? " offset " + _offset : "");

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            long skipped = 0, taken = 0;
            if (_limit == 0) yield break;
            foreach (var row in Children[0].Run(env))
            {
                if (skipped < _offset) { skipped++; continue; }
                yield return row;
                if (_limit.HasValue && ++taken >= _limit.Value) yield break;
            }
        }
    }

    internal sealed class DistinctOp : PhysicalNode
    {
        public DistinctOp(PhysicalNode input) : base("distinct", input.Fields, input) { }

        internal override bool SupportsChunks => true;

        private protected override IEnumerable<Chunk> ProduceChunks(QueryEnvironment env)
        {
            var seen = new HashSet<ValuesKey>();
            foreach (var ch in Children[0].RunChunks(env))
            {
                var sel = new int[ch.Active];
                int m = 0;
                for (int k = 0; k < ch.Active; k++)
                {
                    int i = ch.Row(k);
                    if (seen.Add(new ValuesKey(ch.RowAt(i)))) sel[m++] = i;
                }
                if (m > 0) yield return new Chunk(ch.Count, ch.Columns, sel, m);
            }
        }

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var seen = new HashSet<ValuesKey>();
            foreach (var row in Children[0].Run(env))
                if (seen.Add(new ValuesKey(row))) yield return row;
        }
    }

    internal sealed class SortOp : PhysicalNode
    {
        private readonly (Compiled Key, bool Desc, bool NullsFirst)[] _keys;
        private readonly string _text;

        public SortOp(PhysicalNode input, (Compiled, bool, bool)[] keys, string text) : base("sort", input.Fields, input) { _keys = keys; _text = text; }

        private int _runs;
        public override string Detail => _text + (_runs > 0 ? $" (spilled {_runs} sorted runs to disk)" : "");

        /// <summary>Past the query's memory budget: sorted runs on disk, merged (9A-06).</summary>
        private IEnumerable<object[]> ProduceSpilling(QueryEnvironment env, long budget)
        {
            var keyFns = _keys.Select(k => k.Key).ToArray();
            using (var sorter = new ExternalSorter(env, budget, Fields.Select(f => f.Type).ToList(), keyFns.Select(k => k.Type).ToList(), (a, b) => CompareKeys(a, b, _keys), "sort"))
            {
                foreach (var (row, keys) in JoinOp.Keyed(Children[0], keyFns, env)) sorter.Add(row, keys);
                _runs = sorter.Runs;
                foreach (var item in sorter.Sorted()) yield return item.Row;
            }
        }

        internal static int CompareKeys(object[] a, object[] b, (Compiled Key, bool Desc, bool NullsFirst)[] keys)
        {
            for (int k = 0; k < keys.Length; k++)
            {
                var x = a[k]; var y = b[k];
                int c;
                if (x == null || y == null)
                {
                    if (x == y) continue;
                    c = x == null ? -1 : 1;
                    if (!keys[k].NullsFirst) c = -c;
                    return c;
                }
                c = DataValues.Compare(x, y);
                if (keys[k].Desc) c = -c;
                if (c != 0) return c;
            }
            return 0;
        }

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var budget = Spill.Budget(env);
            if (budget.HasValue) return ProduceSpilling(env, budget.Value);
            if (!Children[0].Columnar) return ProduceFromRows(env);
            return ProduceFromChunks(env);
        }

        /// <summary>Sort keys evaluated per chunk; one numeric or text key is sorted on its typed values.</summary>
        private IEnumerable<object[]> ProduceFromChunks(QueryEnvironment env)
        {
            var rows = new List<object[]>();
            var keys = new List<object[]>();
            long[] longs = null; double[] doubles = null; bool[] nulls = null;
            bool typed = _keys.Length == 1;
            int count = 0;
            var arena = new Arena();
            foreach (var ch in Children[0].RunChunks(env))
            {
                int n = ch.Active;
                if (n == 0) continue;
                var kv = new ColumnVector[_keys.Length];
                try { using (arena.Enter()) { arena.Reset(); for (int j = 0; j < kv.Length; j++) kv[j] = Plan.Columnar.Eval(_keys[j].Key, ch, ch.Sel, n); } } // copied below, so scratch
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    // Raise the row engine's first error (the sort reads everything, so earlier rows don't matter).
                    for (int k = 0; k < n; k++) { var row = ch.RowAt(ch.Row(k)); foreach (var key in _keys) key.Key.Eval(row); }
                    throw; // the vectors disagreed with the rows: keep the vectorized error
                }
                if (typed && !(kv[0] is Vec<long> || kv[0] is Vec<double>)) typed = false;
                if (typed)
                {
                    if (kv[0] is Vec<long> && doubles != null || kv[0] is Vec<double> && longs != null) typed = false;
                    else
                    {
                        int need = count + n;
                        if (kv[0] is Vec<long>) { if (longs == null || longs.Length < need) Array.Resize(ref longs, Math.Max(need, (longs?.Length ?? 0) * 2)); }
                        else if (doubles == null || doubles.Length < need) Array.Resize(ref doubles, Math.Max(need, (doubles?.Length ?? 0) * 2));
                        if (nulls == null || nulls.Length < need) Array.Resize(ref nulls, Math.Max(need, (nulls?.Length ?? 0) * 2));
                    }
                }
                for (int k = 0; k < n; k++)
                {
                    int i = ch.Row(k);
                    rows.Add(ch.RowAt(i));
                    var o = new object[kv.Length];
                    for (int j = 0; j < o.Length; j++) o[j] = kv[j].Get(i);
                    keys.Add(o);
                    if (typed)
                    {
                        nulls[count] = kv[0].IsNull(i);
                        if (kv[0] is Vec<long> l) longs[count] = l.Values[i]; else doubles[count] = ((Vec<double>)kv[0]).Values[i];
                    }
                    count++;
                }
            }
            var index = new int[count];
            for (int i = 0; i < count; i++) index[i] = i;
            Comparison<int> cmp;
            if (typed && count > 0)
            {
                var (_, desc, nullsFirst) = _keys[0];
                cmp = (a, b) =>
                {
                    int c;
                    if (nulls[a] || nulls[b])
                    {
                        if (nulls[a] && nulls[b]) return a.CompareTo(b);
                        c = nulls[a] ? -1 : 1;
                        return nullsFirst ? c : -c;
                    }
                    c = longs != null ? longs[a].CompareTo(longs[b]) : doubles[a].CompareTo(doubles[b]);
                    if (desc) c = -c;
                    return c != 0 ? c : a.CompareTo(b);
                };
            }
            else cmp = (a, b) => { int c = CompareKeys(keys[a], keys[b], _keys); return c != 0 ? c : a.CompareTo(b); };
            Array.Sort(index, cmp);
            foreach (int i in index) yield return rows[i];
        }

        private IEnumerable<object[]> ProduceFromRows(QueryEnvironment env)
        {
            var rows = Children[0].Run(env).Select((r, i) => (Row: r, Index: i, Keys: _keys.Select(k => k.Key.Eval(r)).ToArray())).ToList();
            rows.Sort((a, b) =>
            {
                int c = CompareKeys(a.Keys, b.Keys, _keys);
                return c != 0 ? c : a.Index.CompareTo(b.Index); // stable
            });
            foreach (var r in rows) yield return r.Row;
        }
    }

    internal sealed class AggregateOp : PhysicalNode
    {
        private readonly Compiled[] _groups;
        private readonly (IAggregateFunction Fn, Compiled Arg, DataType ArgType, bool Distinct)[] _aggs;

        public AggregateOp(PhysicalNode input, IReadOnlyList<QueryField> fields, Compiled[] groups, (IAggregateFunction, Compiled, DataType, bool)[] aggs)
            : base("aggregate", fields, input)
        {
            _groups = groups;
            _aggs = aggs;
        }


        private sealed class Group
        {
            public object[] Key;
            public IAccumulator[] Accs;
            public ITypedAccumulator[] Typed;
            public HashSet<object>[] Seen;
        }

        /// <summary>A number equal to an int64 (ints, longs, integral floats and decimals), as that int64.</summary>
        private static bool IntegralKey(object v, out long l)
        {
            switch (v)
            {
                case long x: l = x; return true;
                case int x: l = x; return true;
                case uint x: l = x; return true;
                case ulong x when x <= long.MaxValue: l = (long)x; return true;
                case double d when d >= -9.2233720368547758E18 && d < 9.2233720368547758E18 && Math.Floor(d) == d: l = (long)d; return true;
                case float f when f >= -9.223372E18f && f < 9.223372E18f && Math.Floor(f) == f: l = (long)f; return true;
                case decimal m when m >= long.MinValue && m <= long.MaxValue && decimal.Truncate(m) == m: l = (long)m; return true;
            }
            l = 0; return false;
        }

        private Group NewGroup(object[] key)
        {
            var g = new Group { Key = key, Accs = new IAccumulator[_aggs.Length], Typed = new ITypedAccumulator[_aggs.Length], Seen = new HashSet<object>[_aggs.Length] };
            for (int i = 0; i < _aggs.Length; i++)
            {
                g.Accs[i] = _aggs[i].Fn.CreateAccumulator(_aggs[i].ArgType);
                g.Typed[i] = g.Accs[i] as ITypedAccumulator;
                if (_aggs[i].Distinct) g.Seen[i] = new HashSet<object>(ValueEqualityComparer.Instance);
            }
            return g;
        }

        private int _spilled;

        public override string Detail => $"{_groups.Length} key(s), {_aggs.Length} aggregate(s)" + (_spilled > 0 ? $" (spilled groups to {_spilled} partition(s) on disk)" : "");

        /// <summary>
        /// Hash aggregation within a memory budget (9A-06): groups that fit stay in memory; rows of groups
        /// first seen after the budget is reached go to partition files by key hash, and each partition is
        /// aggregated on its own (again partitioned if it does not fit). Groups come out in order of first
        /// appearance, as in memory.
        /// </summary>
        private IEnumerable<object[]> ProduceSpilling(QueryEnvironment env, long budget)
        {
            var results = new List<(long First, object[] Row)>();
            var input = JoinOp.Keyed(Children[0], _groups, env).Select((x, i) => (Seq: (long)i, Keys: x.Key, Args: Args(x.Row)));
            AggregateWithin(env, budget, input, 0, results);
            results.Sort((a, b) => a.First.CompareTo(b.First));
            foreach (var r in results) yield return r.Row;
        }

        private object[] Args(object[] row)
        {
            var a = new object[_aggs.Length];
            for (int j = 0; j < a.Length; j++) a[j] = _aggs[j].Arg != null ? _aggs[j].Arg.Eval(row) : null;
            return a;
        }

        private void AggregateWithin(QueryEnvironment env, long budget, IEnumerable<(long Seq, object[] Keys, object[] Args)> input, int level, List<(long First, object[] Row)> results)
        {
            var groups = new Dictionary<ValuesKey, (Group G, long First)>();
            var order = new List<ValuesKey>();
            long bytes = 0;
            Partitions parts = null;
            var keyTypes = _groups.Select(g => g.Type).ToList();
            var argTypes = _aggs.Select(a => a.Arg?.Type ?? DataType.Null).ToList();
            try
            {
                foreach (var (seq, keys, args) in input)
                {
                    var key = new ValuesKey(keys);
                    if (!groups.TryGetValue(key, out var e))
                    {
                        if (parts != null || (bytes > budget && level < 4))
                        {
                            parts ??= new Partitions(Spill.FileSystem(env, "aggregation"));
                            parts.Write(Partitions.Of(keys, level), JsonNode.Array(new[] { JsonNode.From(seq), Spill.Encode(keys, keyTypes, env.Types), Spill.Encode(args, argTypes, env.Types) }));
                            continue;
                        }
                        e = (NewGroup(keys), seq);
                        groups[key] = e;
                        order.Add(key);
                        bytes += Spill.Estimate(keys) + 96 + 64L * _aggs.Length;
                    }
                    for (int j = 0; j < args.Length; j++)
                    {
                        var v = _aggs[j].Arg == null ? CountRows.Marker : args[j];
                        if (e.G.Seen[j] != null)
                        {
                            if (v == null || !e.G.Seen[j].Add(v)) continue;
                            bytes += Spill.Estimate(new[] { v }) + 16;
                        }
                        e.G.Accs[j].Add(v);
                        if (v != null && e.G.Accs[j] is IGrowingAccumulator) bytes += 24;
                    }
                }
                foreach (var k in order)
                {
                    var (g, first) = groups[k];
                    var o = new object[_groups.Length + _aggs.Length];
                    Array.Copy(g.Key, o, g.Key.Length);
                    for (int i = 0; i < _aggs.Length; i++) o[_groups.Length + i] = DataValues.Normalize(g.Accs[i].Result(), Fields[_groups.Length + i].Type);
                    results.Add((first, o));
                }
                groups = null; order = null;
                if (parts == null) return;
                _spilled = Math.Max(_spilled, Partitions.Count);
                for (int p = 0; p < Partitions.Count; p++)
                {
                    if (parts.Rows(p) == 0) continue;
                    var lines = parts.Read(p).Select(n => (n.Items[0].AsInt64(), Spill.Decode(n.Items[1], keyTypes, env.Types), Spill.Decode(n.Items[2], argTypes, env.Types)));
                    AggregateWithin(env, budget, lines, level + 1, results);
                }
            }
            finally { parts?.Dispose(); }
        }

        /// <summary>Hash aggregation over column chunks: group keys and arguments evaluated per chunk, numbers added unboxed.</summary>
        private IEnumerable<object[]> ProduceFromChunks(QueryEnvironment env)
        {
            var order = new List<Group>();
            Group single = null, nullGroup = null;
            var byValue = _groups.Length == 1 ? new Dictionary<object, Group>(ValueEqualityComparer.Instance) : null;
            var byLong = _groups.Length == 1 ? new Dictionary<long, Group>() : null;
            var byString = _groups.Length == 1 ? new Dictionary<string, Group>(StringComparer.Ordinal) : null; // text never equals non-text
            var byKey = _groups.Length > 1 ? new Dictionary<ValuesKey, Group>() : null;
            var arena = new Arena();
            // One group per key, whichever representation the key arrives in (a long in one chunk, an int or a
            // boxed value in another): integral numbers share the long dictionary, as they are equal values.
            Group Lookup(object[] kv)
            {
                if (kv.Length == 0) { if (single == null) order.Add(single = NewGroup(Array.Empty<object>())); return single; }
                if (kv.Length == 1) return LookupOne(kv[0]);
                var key = new ValuesKey(kv);
                if (!byKey.TryGetValue(key, out var g)) { byKey[key] = g = NewGroup(kv); order.Add(g); }
                return g;
            }
            // One key: no array per row, only when a group is created.
            Group LookupOne(object v)
            {
                Group g;
                if (v == null) { if (nullGroup == null) order.Add(nullGroup = NewGroup(new object[1])); return nullGroup; }
                if (IntegralKey(v, out long l))
                {
                    if (!byLong.TryGetValue(l, out g)) { byLong[l] = g = NewGroup(new[] { v }); order.Add(g); }
                    return g;
                }
                if (v is string str)
                {
                    if (!byString.TryGetValue(str, out g)) { byString[str] = g = NewGroup(new[] { v }); order.Add(g); }
                    return g;
                }
                if (!byValue.TryGetValue(v, out g)) { byValue[v] = g = NewGroup(new[] { v }); order.Add(g); }
                return g;
            }
            foreach (var ch in Children[0].RunChunks(env))
            {
                int n = ch.Active;
                if (n == 0) continue;
                var keys = new ColumnVector[_groups.Length];
                var args = new ColumnVector[_aggs.Length];
                bool failed = false;
                try
                {
                    using (arena.Enter())
                    {
                        // Keys are kept as boxed values (Get) and arguments are folded into accumulators: the vectors are scratch.
                        arena.Reset();
                        for (int j = 0; j < keys.Length; j++) keys[j] = Plan.Columnar.Eval(_groups[j], ch, ch.Sel, n);
                        for (int j = 0; j < args.Length; j++) args[j] = _aggs[j].Arg != null ? Plan.Columnar.Eval(_aggs[j].Arg, ch, ch.Sel, n) : null;
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { failed = true; }
                if (failed)
                {
                    // Replay the chunk exactly as the row engine does: per row, keys, then each argument and its add.
                    for (int k = 0; k < n; k++)
                    {
                        var row = ch.RowAt(ch.Row(k));
                        var kv = new object[_groups.Length];
                        for (int j = 0; j < kv.Length; j++) kv[j] = _groups[j].Eval(row);
                        var g = Lookup(kv);
                        for (int j = 0; j < _aggs.Length; j++)
                        {
                            var v = _aggs[j].Arg != null ? _aggs[j].Arg.Eval(row) : CountRows.Marker;
                            if (g.Seen[j] != null && (v == null || !g.Seen[j].Add(v))) continue;
                            g.Accs[j].Add(v);
                        }
                    }
                    continue;
                }
                var longKey = keys.Length == 1 ? keys[0] as Vec<long> : null;
                for (int k = 0; k < n; k++)
                {
                    int i = ch.Row(k);
                    Group g;
                    if (keys.Length == 1 && longKey != null && !keys[0].IsNull(i))
                    {
                        if (!byLong.TryGetValue(longKey.Values[i], out g)) { byLong[longKey.Values[i]] = g = NewGroup(new[] { longKey.Get(i) }); order.Add(g); }
                    }
                    else if (keys.Length == 0) g = single ?? Lookup(Array.Empty<object>());
                    else if (keys.Length == 1) g = LookupOne(keys[0].Get(i));
                    else
                    {
                        var kv = new object[keys.Length];
                        for (int j = 0; j < kv.Length; j++) kv[j] = keys[j].Get(i);
                        g = Lookup(kv);
                    }
                    for (int j = 0; j < args.Length; j++)
                    {
                        var a = args[j];
                        if (a == null) { g.Accs[j].Add(CountRows.Marker); continue; }
                        if (g.Seen[j] == null && g.Typed[j] != null)
                        {
                            // Built-in accumulators ignore missing values, so skipping them is the same as adding them.
                            switch (a)
                            {
                                case Vec<long> l: if (l.Nulls == null || !l.Nulls[i]) g.Typed[j].AddLong(l.Values[i]); continue;
                                case Vec<double> d: if (d.Nulls == null || !d.Nulls[i]) g.Typed[j].AddDouble(d.Values[i]); continue;
                                case Vec<int> iv when !g.Typed[j].KeepsValue: if (iv.Nulls == null || !iv.Nulls[i]) g.Typed[j].AddLong(iv.Values[i]); continue;
                            }
                        }
                        var v = a.Get(i);
                        if (g.Seen[j] != null && (v == null || !g.Seen[j].Add(v))) continue;
                        g.Accs[j].Add(v);
                    }
                }
            }
            if (order.Count == 0 && _groups.Length == 0)
            {
                yield return _aggs.Select(a => a.Fn.CreateAccumulator(a.ArgType).Result()).ToArray();
                yield break;
            }
            foreach (var g in order)
            {
                var o = new object[_groups.Length + _aggs.Length];
                Array.Copy(g.Key, o, g.Key.Length);
                for (int i = 0; i < _aggs.Length; i++) o[_groups.Length + i] = DataValues.Normalize(g.Accs[i].Result(), Fields[_groups.Length + i].Type);
                yield return o;
            }
        }

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var budget = Spill.Budget(env);
            if (budget.HasValue && _groups.Length > 0) return ProduceSpilling(env, budget.Value);
            if (Children[0].Columnar) return ProduceFromChunks(env);
            return ProduceFromRows(env);
        }

        private IEnumerable<object[]> ProduceFromRows(QueryEnvironment env)
        {
            var groups = new Dictionary<ValuesKey, (object[] Key, IAccumulator[] Accs, HashSet<object>[] Seen)>();
            var order = new List<ValuesKey>();
            foreach (var row in Children[0].Run(env))
            {
                var keyValues = new object[_groups.Length];
                for (int i = 0; i < keyValues.Length; i++) keyValues[i] = _groups[i].Eval(row);
                var key = new ValuesKey(keyValues);
                if (!groups.TryGetValue(key, out var g))
                {
                    g = (keyValues, _aggs.Select(a => a.Fn.CreateAccumulator(a.ArgType)).ToArray(), _aggs.Select(a => a.Distinct ? new HashSet<object>(ValueEqualityComparer.Instance) : null).ToArray());
                    groups[key] = g;
                    order.Add(key);
                }
                for (int i = 0; i < _aggs.Length; i++)
                {
                    var v = _aggs[i].Arg != null ? _aggs[i].Arg.Eval(row) : CountRows.Marker;
                    if (g.Seen[i] != null && (v == null || !g.Seen[i].Add(v))) continue;
                    g.Accs[i].Add(v);
                }
            }
            if (order.Count == 0 && _groups.Length == 0)
            {
                // A global aggregate over no rows still yields one row (count = 0, others missing).
                yield return _aggs.Select(a => a.Fn.CreateAccumulator(a.ArgType).Result()).ToArray();
                yield break;
            }
            foreach (var k in order)
            {
                var g = groups[k];
                var o = new object[_groups.Length + _aggs.Length];
                Array.Copy(g.Key, o, g.Key.Length);
                for (int i = 0; i < _aggs.Length; i++) o[_groups.Length + i] = DataValues.Normalize(g.Accs[i].Result(), Fields[_groups.Length + i].Type);
                yield return o;
            }
        }
    }

    internal sealed class JoinOp : PhysicalNode
    {
        private readonly JoinKind _kind;
        private readonly Compiled[] _leftKeys, _rightKeys;
        private readonly Compiled _residual;
        private readonly int _leftWidth, _rightWidth;
        private readonly int[] _outputMap; // per output field: index into combined row, or -1-k for coalesced using field k
        private readonly (int Left, int Right)[] _coalesce;

        public JoinOp(JoinKind kind, PhysicalNode left, PhysicalNode right, IReadOnlyList<QueryField> fields,
            Compiled[] leftKeys, Compiled[] rightKeys, Compiled residual, int[] outputMap, (int, int)[] coalesce)
            : base("join", fields, left, right)
        {
            _kind = kind;
            _leftKeys = leftKeys;
            _rightKeys = rightKeys;
            _residual = residual;
            _leftWidth = left.Fields.Count;
            _rightWidth = right.Fields.Count;
            _outputMap = outputMap;
            _coalesce = coalesce;
        }


        private object[] Combine(object[] l, object[] r)
        {
            var c = new object[_leftWidth + _rightWidth];
            if (l != null) Array.Copy(l, c, _leftWidth);
            if (r != null) Array.Copy(r, 0, c, _leftWidth, _rightWidth);
            return c;
        }

        private object[] Output(object[] combined)
        {
            var o = new object[_outputMap.Length];
            for (int i = 0; i < o.Length; i++)
            {
                int m = _outputMap[i];
                if (m >= 0) o[i] = combined[m];
                else { var (li, ri) = _coalesce[-1 - m]; var v = combined[li] ?? combined[_leftWidth + ri]; o[i] = DataValues.TryNormalize(v, Fields[i].Type, out var nv, out _) ? nv : v; }
            }
            return o;
        }

        private bool Matches(object[] combined) => _residual == null || _residual.Eval(combined) is bool b && b;

        /// <summary>Rows with their join keys, the keys evaluated per chunk when the input runs columnar.</summary>
        internal static IEnumerable<(object[] Row, object[] Key)> Keyed(PhysicalNode input, Compiled[] keys, QueryEnvironment env)
        {
            if (!input.Columnar)
            {
                foreach (var r in input.Run(env)) yield return (r, keys.Length == 0 ? null : keys.Select(x => x.Eval(r)).ToArray());
                yield break;
            }
            var arena = new Arena();
            foreach (var ch in input.RunChunks(env))
            {
                int n = ch.Active;
                if (n == 0) continue;
                var kv = new ColumnVector[keys.Length];
                Exception failed = null;
                try { using (arena.Enter()) { arena.Reset(); for (int j = 0; j < kv.Length; j++) kv[j] = Plan.Columnar.Eval(keys[j], ch, ch.Sel, n); } } // read (boxed) before the next chunk
                catch (Exception ex) when (!(ex is OperationCanceledException)) { failed = ex; }
                if (failed != null)
                {
                    // Replay row by row: keys of earlier rows first, then the row engine's error.
                    var done = new List<(object[], object[])>();
                    Exception error = null;
                    for (int k = 0; k < n && error == null; k++)
                    {
                        var row = ch.RowAt(ch.Row(k));
                        try { done.Add((row, keys.Select(x => x.Eval(row)).ToArray())); }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) { error = ex; }
                    }
                    foreach (var d in done) yield return d;
                    if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                    continue;
                }
                for (int k = 0; k < n; k++)
                {
                    int i = ch.Row(k);
                    object[] key = null;
                    if (kv.Length > 0) { key = new object[kv.Length]; for (int j = 0; j < key.Length; j++) key[j] = kv[j].Get(i); }
                    yield return (ch.RowAt(i), key);
                }
            }
        }

        private bool _spilled;
        public override string Detail => ScalarExpr.Snake(_kind.ToString()) + (_leftKeys.Length > 0 ? $" hash({_leftKeys.Length} key(s))" : " nested-loop") + (_residual != null ? " + condition" : "")
            + (_spilled ? $" (build side over budget: {Partitions.Count} partitions on disk)" : "");

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var budget = Spill.Budget(env);
            var right = new List<object[]>();
            var rightKeys = new List<object[]>();
            long bytes = 0;
            bool spill = false;
            using (var re = Keyed(Children[1], _rightKeys, env).GetEnumerator())
            {
                while (re.MoveNext())
                {
                    right.Add(re.Current.Row);
                    rightKeys.Add(re.Current.Key);
                    if (budget.HasValue && (bytes += Spill.Estimate(re.Current.Row) + 48) > budget.Value)
                    {
                        if (_leftKeys.Length == 0)
                            throw new CapabilityNotSupportedException("spill-to-disk", $"the join's build side needs more than the query's memory budget ({env.Options.MemoryBudgetMB} MB) and a join without equality keys cannot be partitioned; add an equality condition or raise MemoryBudgetMB.");
                        spill = true;
                        break;
                    }
                }
                if (spill)
                {
                    _spilled = true;
                    foreach (var o in Grace(env, budget.Value, right, rightKeys, re)) yield return o;
                    yield break;
                }
            }
            Dictionary<ValuesKey, List<int>> index = _leftKeys.Length > 0 ? new Dictionary<ValuesKey, List<int>>() : null;
            for (int i = 0; i < right.Count; i++)
            {
                var k = rightKeys[i];
                if (index == null || k.Any(v => v == null)) continue; // missing never equals anything
                var key = new ValuesKey(k);
                if (!index.TryGetValue(key, out var list)) index[key] = list = new List<int>();
                list.Add(i);
            }
            var rightMatched = new bool[right.Count];

            foreach (var (l, lk) in Keyed(Children[0], _leftKeys, env))
            {
                env.Tick();
                IEnumerable<int> candidates;
                if (index != null)
                    candidates = lk.Any(v => v == null) || !index.TryGetValue(new ValuesKey(lk), out var list) ? Enumerable.Empty<int>() : list;
                else candidates = Enumerable.Range(0, right.Count);

                bool matched = false;
                int inner = 0;
                foreach (int ri in candidates)
                {
                    if ((++inner & 255) == 0) env.Tick();
                    var combined = Combine(l, right[ri]);
                    if (!Matches(combined)) continue;
                    matched = true;
                    rightMatched[ri] = true;
                    if (_kind == JoinKind.Semi || _kind == JoinKind.Anti) break;
                    yield return Output(combined);
                }
                if (_kind == JoinKind.Semi && matched) yield return Output(Combine(l, null));
                if (_kind == JoinKind.Anti && !matched) yield return Output(Combine(l, null));
                if ((_kind == JoinKind.Left || _kind == JoinKind.Full) && !matched) yield return Output(Combine(l, null));
            }

            if (_kind == JoinKind.Right || _kind == JoinKind.Full)
                for (int i = 0; i < right.Count; i++)
                    if (!rightMatched[i]) yield return Output(Combine(null, right[i]));
        }

        /// <summary>
        /// Grace hash join (9A-06): both sides partitioned to disk by key hash, joined partition by partition,
        /// and the output put back in the in-memory join's order (left row order, then unmatched right rows).
        /// </summary>
        private IEnumerable<object[]> Grace(QueryEnvironment env, long budget, List<object[]> right, List<object[]> rightKeys, IEnumerator<(object[] Row, object[] Key)> rest)
        {
            var fs = Spill.FileSystem(env, "join");
            var types = env.Types;
            var leftTypes = Children[0].Fields.Select(f => f.Type).ToList();
            var rightTypes = Children[1].Fields.Select(f => f.Type).ToList();
            var lkTypes = _leftKeys.Select(k => k.Type).ToList();
            var rkTypes = _rightKeys.Select(k => k.Type).ToList();
            var orderTypes = new[] { DataType.Int64, DataType.Int64 };
            bool keepUnmatchedRight = _kind == JoinKind.Right || _kind == JoinKind.Full;
            bool keepUnmatchedLeft = _kind == JoinKind.Left || _kind == JoinKind.Full || _kind == JoinKind.Anti;
            using (var rp = new Partitions(fs))
            using (var lp = new Partitions(fs))
            using (var output = new ExternalSorter(env, budget, Fields.Select(f => f.Type).ToList(), orderTypes,
                (a, b) => { int c = ((long)a[0]).CompareTo((long)b[0]); return c != 0 ? c : ((long)a[1]).CompareTo((long)b[1]); }, "join"))
            {
                long rseq = 0;
                void PutRight(object[] r, object[] k)
                {
                    long seq = rseq++;
                    if (k.Any(v => v == null))
                    {
                        if (keepUnmatchedRight) output.Add(Output(Combine(null, r)), new object[] { long.MaxValue, seq }); // matches nothing
                        return;
                    }
                    rp.Write(Partitions.Of(k, 0), JsonNode.Array(new[] { JsonNode.From(seq), Spill.Encode(r, rightTypes, types), Spill.Encode(k, rkTypes, types) }));
                }
                for (int i = 0; i < right.Count; i++) PutRight(right[i], rightKeys[i]);
                right.Clear(); rightKeys.Clear();
                while (rest.MoveNext()) PutRight(rest.Current.Row, rest.Current.Key);

                long lseq = 0;
                foreach (var (l, lk) in Keyed(Children[0], _leftKeys, env))
                {
                    long seq = lseq++;
                    if (lk.Any(v => v == null))
                    {
                        if (keepUnmatchedLeft) output.Add(Output(Combine(l, null)), new object[] { seq, -1L });
                        continue;
                    }
                    lp.Write(Partitions.Of(lk, 0), JsonNode.Array(new[] { JsonNode.From(seq), Spill.Encode(l, leftTypes, types), Spill.Encode(lk, lkTypes, types) }));
                }

                for (int p = 0; p < Partitions.Count; p++)
                {
                    var rows = rp.Read(p).Select(n => (Seq: n.Items[0].AsInt64(), Row: Spill.Decode(n.Items[1], rightTypes, types), Key: Spill.Decode(n.Items[2], rkTypes, types))).ToList();
                    var index = new Dictionary<ValuesKey, List<int>>();
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var key = new ValuesKey(rows[i].Key);
                        if (!index.TryGetValue(key, out var list)) index[key] = list = new List<int>();
                        list.Add(i);
                    }
                    var matchedRight = new bool[rows.Count];
                    foreach (var n in lp.Read(p))
                    {
                        env.Tick();
                        long ls = n.Items[0].AsInt64();
                        var l = Spill.Decode(n.Items[1], leftTypes, types);
                        var lk = Spill.Decode(n.Items[2], lkTypes, types);
                        bool matched = false;
                        if (index.TryGetValue(new ValuesKey(lk), out var candidates))
                            foreach (int ri in candidates)
                            {
                                var combined = Combine(l, rows[ri].Row);
                                if (!Matches(combined)) continue;
                                matched = true;
                                matchedRight[ri] = true;
                                if (_kind == JoinKind.Semi || _kind == JoinKind.Anti) break;
                                output.Add(Output(combined), new object[] { ls, rows[ri].Seq });
                            }
                        if ((_kind == JoinKind.Semi && matched) || (keepUnmatchedLeft && !matched)) output.Add(Output(Combine(l, null)), new object[] { ls, -1L });
                    }
                    if (keepUnmatchedRight)
                        for (int i = 0; i < rows.Count; i++)
                            if (!matchedRight[i]) output.Add(Output(Combine(null, rows[i].Row)), new object[] { long.MaxValue, rows[i].Seq });
                }
                foreach (var item in output.Sorted()) yield return item.Row;
            }
        }
    }

    internal sealed class SetOpExec : PhysicalNode
    {
        private readonly SetOperation _kind;
        private readonly bool _all;

        public SetOpExec(SetOperation kind, bool all, PhysicalNode left, PhysicalNode right, IReadOnlyList<QueryField> fields)
            : base("set", fields, left, right) { _kind = kind; _all = all; }

        internal bool IsUnion => _kind == SetOperation.Union;

        public override string Detail => ScalarExpr.Snake(_kind.ToString()) + (_all ? " all" : "");

        private object[] Fit(object[] row) => row.Select((v, i) => DataValues.Normalize(v, Fields[i].Type)).ToArray();

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            if (_kind == SetOperation.Union)
            {
                var seen = _all ? null : new HashSet<ValuesKey>();
                foreach (var r in Children[0].Run(env).Concat(Children[1].Run(env)).Select(Fit))
                    if (seen == null || seen.Add(new ValuesKey(r))) yield return r;
                yield break;
            }
            var counts = new Dictionary<ValuesKey, int>();
            foreach (var r in Children[1].Run(env).Select(Fit))
            {
                var k = new ValuesKey(r);
                counts[k] = counts.TryGetValue(k, out var n) ? n + 1 : 1;
            }
            var emitted = new HashSet<ValuesKey>();
            foreach (var r in Children[0].Run(env).Select(Fit))
            {
                var k = new ValuesKey(r);
                counts.TryGetValue(k, out var n);
                if (_kind == SetOperation.Intersect)
                {
                    if (n == 0) continue;
                    if (_all) { counts[k] = n - 1; yield return r; }
                    else if (emitted.Add(k)) yield return r;
                }
                else
                {
                    if (_all) { if (n > 0) counts[k] = n - 1; else yield return r; }
                    else if (n == 0 && emitted.Add(k)) yield return r;
                }
            }
        }
    }

    internal sealed class WindowOp : PhysicalNode
    {
        internal sealed class Fn
        {
            public string Function;
            public Compiled[] Args;
            public Compiled[] Partition;
            public (Compiled Key, bool Desc, bool NullsFirst)[] Order;
            public IAggregateFunction Aggregate;
            public DataType ArgType;
            public DataType ResultType;
            public int? Preceding;
            public int Following;
        }

        private readonly Fn[] _fns;

        public WindowOp(PhysicalNode input, IReadOnlyList<QueryField> fields, Fn[] fns) : base("window", fields, input) { _fns = fns; }

        public override string Detail => string.Join(", ", _fns.Select(f => f.Function));

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var rows = Children[0].Run(env).ToList();
            int width = Children[0].Fields.Count;
            var output = rows.Select(r => { var o = new object[width + _fns.Length]; Array.Copy(r, o, width); return o; }).ToList();

            for (int f = 0; f < _fns.Length; f++)
            {
                var fn = _fns[f];
                var partitions = new Dictionary<ValuesKey, List<int>>();
                var order = new List<ValuesKey>();
                for (int i = 0; i < rows.Count; i++)
                {
                    var k = new ValuesKey(fn.Partition.Select(p => p.Eval(rows[i])).ToArray());
                    if (!partitions.TryGetValue(k, out var list)) { partitions[k] = list = new List<int>(); order.Add(k); }
                    list.Add(i);
                }
                foreach (var pk in order)
                {
                    var idx = partitions[pk];
                    var keyed = idx.Select((ri, pos) => (Row: ri, Pos: pos, Keys: fn.Order.Select(o => o.Key.Eval(rows[ri])).ToArray())).ToList();
                    keyed.Sort((a, b) => { int c = SortOp.CompareKeys(a.Keys, b.Keys, fn.Order); return c != 0 ? c : a.Pos.CompareTo(b.Pos); });
                    Compute(fn, keyed.Select(k => k.Row).ToList(), keyed.Select(k => k.Keys).ToList(), rows, output, width + f);
                }
            }
            foreach (var o in output) yield return o;
        }

        private static void Compute(Fn fn, List<int> sorted, List<object[]> keys, List<object[]> rows, List<object[]> output, int col)
        {
            int n = sorted.Count;
            switch (fn.Function)
            {
                case "row_number":
                    for (int i = 0; i < n; i++) output[sorted[i]][col] = (long)(i + 1);
                    return;
                case "rank":
                case "dense_rank":
                    long rank = 0, dense = 0;
                    for (int i = 0; i < n; i++)
                    {
                        bool tie = i > 0 && SortOp.CompareKeys(keys[i], keys[i - 1], fn.Order) == 0;
                        if (!tie) { rank = i + 1; dense++; }
                        output[sorted[i]][col] = fn.Function == "rank" ? rank : dense;
                    }
                    return;
                case "lag":
                case "lead":
                    int offset = fn.Args.Length > 1 ? (int)TypeRules.ToInt64(fn.Args[1].Eval(null)) : 1;
                    for (int i = 0; i < n; i++)
                    {
                        int j = fn.Function == "lag" ? i - offset : i + offset;
                        output[sorted[i]][col] = j >= 0 && j < n ? fn.Args[0].Eval(rows[sorted[j]])
                            : fn.Args.Length > 2 ? DataValues.Normalize(fn.Args[2].Eval(rows[sorted[i]]), fn.ResultType) : null;
                    }
                    return;
            }
            // Aggregate over a frame. Without ORDER BY the frame is the whole partition; with ORDER BY
            // and no explicit bounds it runs from the partition start to the current row's last peer
            // (SQL's default RANGE frame); explicit preceding/following are ROWS bounds.
            object Arg(int j) => fn.Args.Length > 0 ? fn.Args[0].Eval(rows[sorted[j]]) : CountRows.Marker;
            if (fn.Preceding == null && fn.Following == 0)
            {
                if (fn.Order.Length == 0)
                {
                    var whole = fn.Aggregate.CreateAccumulator(fn.ArgType);
                    for (int i = 0; i < n; i++) whole.Add(Arg(i));
                    var total = DataValues.Normalize(whole.Result(), fn.ResultType);
                    for (int i = 0; i < n; i++) output[sorted[i]][col] = total;
                    return;
                }
                var acc = fn.Aggregate.CreateAccumulator(fn.ArgType);
                int k = 0;
                while (k < n)
                {
                    int end = k;
                    while (end + 1 < n && SortOp.CompareKeys(keys[end + 1], keys[k], fn.Order) == 0) end++;
                    for (int j = k; j <= end; j++) acc.Add(Arg(j));
                    var value = DataValues.Normalize(acc.Result(), fn.ResultType);
                    for (int j = k; j <= end; j++) output[sorted[j]][col] = value;
                    k = end + 1;
                }
                return;
            }
            for (int i = 0; i < n; i++)
            {
                int from = fn.Preceding.HasValue ? Math.Max(0, i - fn.Preceding.Value) : 0;
                int to = Math.Min(n - 1, i + fn.Following);
                var acc = fn.Aggregate.CreateAccumulator(fn.ArgType);
                for (int j = from; j <= to; j++) acc.Add(Arg(j));
                output[sorted[i]][col] = DataValues.Normalize(acc.Result(), fn.ResultType);
            }
        }
    }

    internal sealed class PivotOp : PhysicalNode
    {
        private readonly int[] _rowIdx;
        private readonly int _colIdx;
        private readonly object[] _values;
        private readonly IAggregateFunction _agg;
        private readonly Compiled _arg;
        private readonly DataType _argType;

        public PivotOp(PhysicalNode input, IReadOnlyList<QueryField> fields, int[] rowIdx, int colIdx, object[] values, IAggregateFunction agg, Compiled arg, DataType argType)
            : base("pivot", fields, input)
        {
            _rowIdx = rowIdx; _colIdx = colIdx; _values = values; _agg = agg; _arg = arg; _argType = argType;
        }

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var groups = new Dictionary<ValuesKey, IAccumulator[]>();
            var order = new List<ValuesKey>();
            foreach (var row in Children[0].Run(env))
            {
                var key = new ValuesKey(_rowIdx.Select(i => row[i]).ToArray());
                if (!groups.TryGetValue(key, out var accs))
                {
                    groups[key] = accs = _values.Select(_ => _agg.CreateAccumulator(_argType)).ToArray();
                    order.Add(key);
                }
                var c = row[_colIdx];
                for (int v = 0; v < _values.Length; v++)
                    if (c != null && ValueEqualityComparer.Instance.Equals(c, _values[v]))
                        accs[v].Add(_arg != null ? _arg.Eval(row) : CountRows.Marker);
            }
            foreach (var k in order)
            {
                var o = new object[_rowIdx.Length + _values.Length];
                Array.Copy(k.Values, o, _rowIdx.Length);
                for (int v = 0; v < _values.Length; v++) o[_rowIdx.Length + v] = DataValues.Normalize(groups[k][v].Result(), Fields[_rowIdx.Length + v].Type);
                yield return o;
            }
        }
    }

    internal sealed class UnpivotOp : PhysicalNode
    {
        private readonly int[] _keep;
        private readonly int[] _columns;
        private readonly string[] _names;
        private readonly DataType _valueType;

        public UnpivotOp(PhysicalNode input, IReadOnlyList<QueryField> fields, int[] keep, int[] columns, string[] names, DataType valueType)
            : base("unpivot", fields, input) { _keep = keep; _columns = columns; _names = names; _valueType = valueType; }

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            foreach (var row in Children[0].Run(env))
                for (int c = 0; c < _columns.Length; c++)
                {
                    var o = new object[_keep.Length + 2];
                    for (int i = 0; i < _keep.Length; i++) o[i] = row[_keep[i]];
                    o[_keep.Length] = _names[c];
                    o[_keep.Length + 1] = DataValues.Normalize(row[_columns[c]], _valueType);
                    yield return o;
                }
        }
    }

    /// <summary>Rows produced by a function over the environment (graph operators, extensions).</summary>
    internal sealed class GeneratorOp : PhysicalNode
    {
        private readonly Func<QueryEnvironment, IReadOnlyList<object[]>, IEnumerable<object[]>> _produce;
        private readonly string _detail;
        private readonly string _engine;

        public GeneratorOp(string op, IReadOnlyList<QueryField> fields, Func<QueryEnvironment, IReadOnlyList<object[]>, IEnumerable<object[]>> produce, string detail, string engine = "managed", params PhysicalNode[] inputs)
            : base(op, fields, inputs)
        {
            _produce = produce;
            _detail = detail;
            _engine = engine;
        }

        public override string Detail => _detail;
        public override string Engine => _engine;

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            // Generators that take inputs run them themselves (compute nodes); children are listed for EXPLAIN.
            return _produce(env, Array.Empty<object[]>());
        }
    }
}
