using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Compute
{
    /// <summary>Which backend should run an operator (SPEC §17.2).</summary>
    public enum BackendPreference
    {
        /// <summary>The operator's first available local backend; remote only if allowed and nothing local fits.</summary>
        Auto,
        Managed,
        Gpu,
        Remote
    }

    /// <summary>How an operator job may run (SPEC §17.2 <c>ExecutionOptions</c>).</summary>
    public sealed class ExecutionOptions
    {
        public BackendPreference PreferredBackend { get; set; } = BackendPreference.Auto;

        /// <summary>Exact backend name, overriding <see cref="PreferredBackend"/>.</summary>
        public string Backend { get; set; }

        /// <summary>Estimated input size above this is refused rather than risking the app's memory.</summary>
        public long? MemoryBudgetMB { get; set; }

        /// <summary>Allow sending data to remote compute (SPEC §17.2, §19 Remote Execution Policy). Default false.</summary>
        public bool AllowRemoteExecution { get; set; }

        /// <summary>Allow operators with side effects (writes outside their outputs). Default false.</summary>
        public bool AllowSideEffects { get; set; }

        public TimeSpan? Timeout { get; set; }

        /// <summary>Seed for randomized operators (reproducibility).</summary>
        public int? Seed { get; set; }

        /// <summary>
        /// Run a sliced operator (<see cref="ISlicedOperator"/>) on the frame loop, a step at a time
        /// within <see cref="Reactive.DataCoreFrameLoop.Budget"/>. Default (<c>null</c>): when the
        /// platform has no threads (WebGL). Operators that are not sliced ignore it.
        /// </summary>
        public bool? Cooperative { get; set; }
    }

    public enum JobStatus
    {
        Queued,
        Running,
        Succeeded,
        Failed,
        Cancelled
    }

    /// <summary>One run of an operator and its state (SPEC §4 DataJob, §15.1 Monitoring).</summary>
    public sealed class DataJob
    {
        private readonly CancellationTokenSource _cts;
        private readonly object _sync = new object();

        internal DataJob(string operatorName, string backend, CancellationTokenSource cts)
        {
            Id = Guid.NewGuid().ToString("N");
            Operator = operatorName;
            Backend = backend;
            _cts = cts;
            CreatedAt = DateTimeOffset.UtcNow;
        }

        public string Id { get; }
        public string Operator { get; }
        public string Backend { get; }
        public DateTimeOffset CreatedAt { get; }
        public DateTimeOffset? StartedAt { get; private set; }
        public DateTimeOffset? FinishedAt { get; private set; }
        public JobStatus Status { get; private set; } = JobStatus.Queued;
        public double Progress { get; private set; }
        public string ProgressMessage { get; private set; }
        public OperatorResult Result { get; private set; }
        public Exception Error { get; private set; }
        public Task<OperatorResult> Task { get; internal set; }

        /// <summary>Set when the job runs in frame-loop slices: runs the remaining steps now (blocking waits).</summary>
        internal Action RunToEnd { get; set; }

        /// <summary>The frame-loop driver of a sliced job (diagnostics).</summary>
        internal CooperativeJob Cooperative { get; set; }

        /// <summary>For a job run in frame-loop slices (<see cref="ExecutionOptions.Cooperative"/>): steps taken so far; otherwise 0.</summary>
        public int Slices => Cooperative?.Steps ?? 0;

        /// <summary>For a job run in frame-loop slices: its longest step so far (how well it keeps to the frame budget); otherwise zero.</summary>
        public TimeSpan LongestSlice => Cooperative?.LongestStep ?? TimeSpan.Zero;

        /// <summary>How this run is produced: sources and versions, operator, parameters, seed, backend (SPEC §13.3).</summary>
        public AroAro.DataCore.Provenance.LineageRecord Provenance { get; internal set; }

        /// <summary>Record keys of each dataset table input, in row order (for record-level lineage).</summary>
        internal Dictionary<string, IReadOnlyList<string>> InputKeys { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        /// <summary>Raised when status or progress changes.</summary>
        public event Action<DataJob> Changed;

        public void Cancel() => _cts.Cancel();

        public OperatorResult Wait(TimeSpan? timeout = null)
        {
            if (!Task.IsCompleted) RunToEnd?.Invoke();   // a sliced job on a host without threads: nobody else would finish it
            if (timeout.HasValue ? !Task.Wait(timeout.Value) : !Task.Wait(Timeout.Infinite)) throw new TimeoutException($"Job {Id} did not finish in time.");
            return Task.Result;
        }

        internal void Started() { lock (_sync) { Status = JobStatus.Running; StartedAt = DateTimeOffset.UtcNow; } Raise(); }

        internal void Report(OperatorProgress p) { lock (_sync) { Progress = p.Fraction; ProgressMessage = p.Message; } Raise(); }

        internal void Finished(OperatorResult result, Exception error, bool cancelled)
        {
            lock (_sync)
            {
                FinishedAt = DateTimeOffset.UtcNow;
                Result = result;
                Error = error;
                Status = cancelled ? JobStatus.Cancelled : error != null ? JobStatus.Failed : JobStatus.Succeeded;
                if (Status == JobStatus.Succeeded) Progress = 1;
            }
            Raise();
        }

        private void Raise()
        {
            var h = Changed;
            if (h == null) return;
            try { h(this); } catch (Exception ex) { DataCoreLog.Exception(ex); }
        }

        public override string ToString() => $"job {Id} {Operator} {Status} {Progress:P0}";
    }

    /// <summary>Where an operator input comes from.</summary>
    public sealed class OperatorInput
    {
        private OperatorInput() { }

        public string Dataset { get; private set; }
        public PlanNode Query { get; private set; }
        public OperatorValue Value { get; private set; }

        /// <summary>A context dataset: a table becomes a table input, a graph a graph input.</summary>
        public static OperatorInput FromDataset(string name) => new OperatorInput { Dataset = name };
        public static OperatorInput FromQuery(PlanNode plan) => new OperatorInput { Query = plan };
        public static OperatorInput FromValue(OperatorValue value) => new OperatorInput { Value = value };

        public static implicit operator OperatorInput(string dataset) => FromDataset(dataset);
        public static implicit operator OperatorInput(AroAro.DataCore.Plan.Query query) => FromQuery(query.Plan);
    }

    /// <summary>Runs operators as jobs (SPEC §4 DataJob, §7.3, §17.2).</summary>
    public sealed class JobManager
    {
        private readonly DataContext _context;
        private readonly List<DataJob> _jobs = new List<DataJob>();

        internal JobManager(DataContext context) { _context = context; }

        /// <summary>Recent jobs, newest first (bounded to the last 200).</summary>
        public IReadOnlyList<DataJob> All { get { lock (_jobs) return _jobs.AsEnumerable().Reverse().ToList(); } }

        public DataJob Get(string id) { lock (_jobs) return _jobs.FirstOrDefault(j => j.Id == id) ?? throw new ResourceNotFoundException("job", id); }

        /// <summary>
        /// Validates and starts an operator. Refuses (with <see cref="CapabilityNotSupportedException"/>)
        /// rather than silently changing algorithm, backend or data destination (SPEC §17.2).
        /// </summary>
        public DataJob Run(string operatorName, IReadOnlyDictionary<string, OperatorInput> inputs, IReadOnlyDictionary<string, object> parameters = null,
            ExecutionOptions options = null)
        {
            options ??= new ExecutionOptions();
            var op = _context.Operators[operatorName];
            var d = op.Descriptor;
            _context.Security.Demand(AroAro.DataCore.Security.DataAction.Execute, "operator", d.Name, audit: true);
            if (d.HasSideEffects && !options.AllowSideEffects)
                throw new CapabilityNotSupportedException("side-effects", $"operator '{d.Name}' has side effects; set AllowSideEffects to run it.");
            var bound = OperatorRegistry.BindParameters(d, parameters);
            string backend = SelectBackend(d, options);
            var executor = Isolation(d, ref backend);
            PreCheckMemory(d, inputs ?? new Dictionary<string, OperatorInput>(), options); // before reading anything
            var sources = new List<AroAro.DataCore.Provenance.SourceVersion>();
            var inputKeys = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var values = Resolve(inputs ?? new Dictionary<string, OperatorInput>(), sources, inputKeys);
            var validation = op.Validate(values, bound);
            if (!validation.IsValid) throw new OperatorException($"Operator '{d.Name}': {string.Join(" ", validation.Errors)}");
            CheckMemory(d, values, options);

            var cts = options.Timeout.HasValue ? new CancellationTokenSource(options.Timeout.Value) : new CancellationTokenSource();
            var job = new DataJob(d.Name, backend, cts);
            foreach (var kv in inputKeys) job.InputKeys[kv.Key] = kv.Value;
            bool remote = backend == "remote" || backend.StartsWith("remote:", StringComparison.Ordinal) || _context.Platform.Compute.Any(c => c.Name == backend && c.IsRemote);
            var prm = AroAro.DataCore.Serialization.JsonNode.Object();
            foreach (var kv in bound.OrderBy(k => k.Key, StringComparer.Ordinal)) prm.Set(kv.Key, AroAro.DataCore.Provenance.LineageStore.ValueJson(kv.Value));
            job.Provenance = new AroAro.DataCore.Provenance.LineageRecord
            {
                Kind = "operator", Operator = d.Name, OperatorVersion = d.Version, Parameters = prm, Sources = sources,
                StartedAt = DateTimeOffset.UtcNow, Seed = options.Seed, Backend = backend, Environment = _context.Lineage.Environment(backend),
                Deterministic = d.Deterministic, External = remote
            };
            lock (_jobs)
            {
                _jobs.Add(job);
                if (_jobs.Count > 200) _jobs.RemoveAt(0);
            }
            var progress = new Progress(job);
            var ctx = new OperatorContext(_context, values, bound, options, backend, progress);
            if (executor == null && op is ISlicedOperator sliced && (options.Cooperative ?? !_context.Platform.Scheduler.UsesBackgroundThreads))
            {
                // No threads (or asked for): a step at a time on the frame loop, within the frame budget (SPEC §18).
                var budget = AroAro.DataCore.Reactive.DataCoreFrameLoop.Budget;
                ctx.Slicer = new OperatorSlicer(TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(0.05).Ticks, Math.Min(TimeSpan.FromMilliseconds(4).Ticks, budget.Ticks / 4))));
                var run = new CooperativeJob(sliced, ctx, job, cts.Token, r => Succeed(op, job, r), (e, c) => Fail(op, job, e, c));
                job.Task = run.Task;
                job.RunToEnd = run.RunToEnd;
                job.Cooperative = run;
                AroAro.DataCore.Reactive.DataCoreFrameLoop.Run(run);
            }
            else
                job.Task = executor != null
                    ? RunIsolated(executor, op, values, bound, job, cts.Token)
                    : _context.Platform.Scheduler.Run(() => RunJob(op, ctx, job, cts.Token), CancellationToken.None);
            _context.Diagnostics.Record("job", $"started on {backend}", d.Name);
            return job;
        }

        /// <summary>Runs and waits; convenient for scripts and tests.</summary>
        public OperatorResult RunAndWait(string operatorName, IReadOnlyDictionary<string, OperatorInput> inputs, IReadOnlyDictionary<string, object> parameters = null, ExecutionOptions options = null)
        {
            var job = Run(operatorName, inputs, parameters, options);
            if (!job.Task.IsCompleted) job.RunToEnd?.Invoke();   // sliced on the frame loop: finish here rather than wait for frames
            try { return job.Task.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { throw; }
        }

        private OperatorResult RunJob(IDataOperator op, OperatorContext ctx, DataJob job, CancellationToken ct)
        {
            job.Started();
            OperatorResult result;
            try
            {
                result = op.ExecuteAsync(ctx, ct).GetAwaiter().GetResult();
                ct.ThrowIfCancellationRequested();
                result = Succeed(op, job, result);
            }
            catch (OperationCanceledException ex) { Fail(op, job, ex, true); throw; }
            catch (Exception ex) { Fail(op, job, ex, false); throw; }
            return result;
        }

        /// <summary>Checks the outputs and records success; throws (before recording anything) if an output is missing.</summary>
        private OperatorResult Succeed(IDataOperator op, DataJob job, OperatorResult result)
        {
            foreach (var port in op.Descriptor.Outputs.Where(p => !p.Optional))
                if (!result.Outputs.ContainsKey(port.Name)) throw new OperatorException($"Operator '{op.Descriptor.Name}' did not produce output '{port.Name}'.");
            job.Finished(result, null, false);
            History(job, "succeeded");
            _context.Diagnostics.Record("job", "succeeded", op.Descriptor.Name);
            return result;
        }

        private void Fail(IDataOperator op, DataJob job, Exception ex, bool cancelled)
        {
            job.Finished(null, ex, cancelled);
            History(job, cancelled ? "cancelled" : "failed");
            _context.Diagnostics.Record("job", cancelled ? "cancelled" : "failed: " + ex.Message, op.Descriptor.Name);
        }

        /// <summary>
        /// Untrusted operators (SPEC §19) run only on an isolated executor — another process or a remote
        /// service — never in this process; the chosen backend's executor, if it has one, runs any job.
        /// </summary>
        internal AroAro.DataCore.Platform.IOperatorExecutor Isolation(OperatorDescriptor d, ref string backend)
        {
            string b = backend;
            var executor = _context.Platform.Compute.OfType<AroAro.DataCore.Platform.IOperatorExecutor>().FirstOrDefault(c => c.Name == b);
            var sec = _context.Security;
            if (sec.RequireIsolationForUntrusted && !sec.IsTrusted(d.Name, _context.Operators.IsBuiltIn(d.Name)))
            {
                if (executor == null)
                {
                    executor = _context.Platform.Compute.OfType<AroAro.DataCore.Platform.IOperatorExecutor>().FirstOrDefault(c => c.IsIsolated)
                        ?? throw new CapabilityNotSupportedException("isolated-execution", $"operator '{d.Name}' is not trusted to run in this process and no isolated executor is available.");
                    backend = executor.Name;
                }
                else if (!executor.IsIsolated) throw new CapabilityNotSupportedException("isolated-execution", $"operator '{d.Name}' is not trusted and '{backend}' is not isolated.");
            }
            return executor;
        }

        private async Task<OperatorResult> RunIsolated(AroAro.DataCore.Platform.IOperatorExecutor executor, IDataOperator op, IReadOnlyDictionary<string, OperatorValue> values,
            IReadOnlyDictionary<string, object> parameters, DataJob job, CancellationToken ct)
        {
            await Task.Yield();
            job.Started();
            try
            {
                var result = await executor.ExecuteAsync(op.Descriptor.Name, values, parameters, ct).ConfigureAwait(false);
                job.Finished(result, null, false);
                History(job, "succeeded");
                return result;
            }
            catch (OperationCanceledException ex) { job.Finished(null, ex, true); History(job, "cancelled"); throw; }
            catch (Exception ex) { job.Finished(null, ex, false); History(job, "failed"); throw; }
        }

        private void History(DataJob job, string status)
        {
            var p = job.Provenance;
            if (p == null || _context.IsDisposed) return;
            p.Status = status;
            p.FinishedAt = DateTimeOffset.UtcNow;
            _context.Lineage.Record(p);
        }

        internal IReadOnlyDictionary<string, OperatorValue> Resolve(IReadOnlyDictionary<string, OperatorInput> inputs,
            List<AroAro.DataCore.Provenance.SourceVersion> sources = null, Dictionary<string, IReadOnlyList<string>> inputKeys = null)
        {
            var values = new Dictionary<string, OperatorValue>(StringComparer.Ordinal);
            foreach (var kv in inputs)
            {
                var i = kv.Value;
                if (i.Value != null) values[kv.Key] = i.Value;
                else if (i.Query != null)
                {
                    var qr = _context.Queries.Execute(i.Query);
                    sources?.AddRange(qr.DatasetVersions.Select(v => new AroAro.DataCore.Provenance.SourceVersion(v.Key, v.Value)));
                    values[kv.Key] = OperatorValue.Of(RowSet.From(qr));
                }
                else
                {
                    if (!_context.Datasets.TryGet(i.Dataset, out var ds) && _context.Views.TryGet(i.Dataset, out var view))
                    {
                        var vr = view.Result ?? throw new OperatorException($"View '{i.Dataset}' has no result: {view.Error?.Message}");
                        sources?.AddRange(vr.DatasetVersions.Where(v => v.Key != i.Dataset).Select(v => new AroAro.DataCore.Provenance.SourceVersion(v.Key, v.Value)));
                        values[kv.Key] = OperatorValue.Of(RowSet.From(vr));
                        continue;
                    }
                    ds ??= _context.Datasets[i.Dataset];
                    if (ds is DataTable dt)
                    {
                        var snap = dt.Snapshot();
                        sources?.Add(new AroAro.DataCore.Provenance.SourceVersion(dt.Name, snap.Version));
                        if (inputKeys != null) inputKeys[kv.Key] = snap.Records.Select(r => r.Key.ToString()).ToList();
                        values[kv.Key] = OperatorValue.Of(RowSet.From(snap));
                        continue;
                    }
                    sources?.Add(new AroAro.DataCore.Provenance.SourceVersion(ds.Name, ds.Version));
                    values[kv.Key] = ds is DataGraph g ? OperatorValue.Of(GraphInput.From(g))
                        : ds is DataTable t ? OperatorValue.Of(RowSet.From(t.Snapshot()))
                        : throw new OperatorException($"Dataset '{i.Dataset}' cannot be an operator input.");
                }
            }
            return values;
        }

        /// <summary>Budget check from dataset sizes, before any input is read (query inputs are checked after).</summary>
        private void PreCheckMemory(OperatorDescriptor d, IReadOnlyDictionary<string, OperatorInput> inputs, ExecutionOptions options)
        {
            if (!options.MemoryBudgetMB.HasValue) return;
            long bytes = 0;
            IEnumerable<string> Scanned(AroAro.DataCore.Plan.PlanNode p)
                => (p is AroAro.DataCore.Plan.ScanNode sn ? new[] { sn.Dataset } : Enumerable.Empty<string>()).Concat(p.Inputs.SelectMany(Scanned));
            // Datasets an input reads: a dataset input itself, or every dataset a query input scans (an upper-bound estimate).
            var names = inputs.Values.SelectMany(i => i.Dataset != null ? new[] { i.Dataset } : i.Query != null ? Scanned(i.Query) : Enumerable.Empty<string>());
            foreach (var name in names)
            {
                if (!_context.Datasets.TryGet(name, out var ds)) continue;
                if (ds is DataTable t) bytes += 64 + (long)t.Count * (24 + t.Schema.Fields.Count * 16);
                if (ds is DataGraph g) bytes += 64 + (long)(g.NodeCount + g.EdgeCount) * (24 + 4 * 16);
            }
            long factor = d.Cost >= CostHint.Quadratic ? 4 : 2;
            if (bytes * factor > options.MemoryBudgetMB.Value * 1024 * 1024)
                throw new CapabilityNotSupportedException("memory-budget",
                    $"operator '{d.Name}' needs about {bytes * factor / (1024 * 1024) + 1} MB for this input; the budget is {options.MemoryBudgetMB} MB.");
        }

        internal static void CheckMemory(OperatorDescriptor d, IReadOnlyDictionary<string, OperatorValue> values, ExecutionOptions options)
        {
            if (!options.MemoryBudgetMB.HasValue) return;
            long bytes = values.Values.Sum(v => v.Kind == PortKind.Table ? Estimate(v.Table) : v.Kind == PortKind.Graph ? Estimate(v.Graph.Nodes) + Estimate(v.Graph.Edges) : 64);
            // Quadratic and expensive operators need working memory beyond their input.
            long factor = d.Cost >= CostHint.Quadratic ? 4 : 2;
            if (bytes * factor > options.MemoryBudgetMB.Value * 1024 * 1024)
                throw new CapabilityNotSupportedException("memory-budget",
                    $"operator '{d.Name}' needs about {bytes * factor / (1024 * 1024) + 1} MB for this input; the budget is {options.MemoryBudgetMB} MB.");
        }

        private static long Estimate(RowSet r)
        {
            long bytes = 64 + (long)r.Count * (24 + r.Schema.Fields.Count * 16);
            foreach (var row in r.Rows) foreach (var v in row) if (v is string s) bytes += 24 + s.Length * 2;
            return bytes;
        }

        /// <summary>
        /// Chooses a backend the operator supports and the platform offers, honouring preference and
        /// remote policy. Never falls back silently to a different kind of backend than requested.
        /// </summary>
        internal string SelectBackend(OperatorDescriptor d, ExecutionOptions o)
        {
            var available = new List<(string Name, bool Remote)> { ("managed", false) };
            foreach (var c in _context.Platform.Compute) available.Add((c.Name, c.IsRemote));
            if (_context.Platform.Capabilities.GpuCompute && available.All(a => a.Name != "gpu")) available.Add(("gpu", false));

            bool Usable(string name, out bool remote)
            {
                var a = available.FirstOrDefault(x => x.Name == name || (name == "remote" && x.Remote) || (name.StartsWith("remote:", StringComparison.Ordinal) && x.Name == name));
                remote = a.Remote || name == "remote" || name.StartsWith("remote:", StringComparison.Ordinal);
                return a.Name != null && (!remote || o.AllowRemoteExecution);
            }

            IEnumerable<string> wanted = o.Backend != null ? new[] { o.Backend }
                : o.PreferredBackend switch
                {
                    BackendPreference.Managed => new[] { "managed" },
                    BackendPreference.Gpu => new[] { "gpu" },
                    BackendPreference.Remote => d.Backends.Where(IsRemote),
                    _ => d.Backends.OrderBy(b => IsRemote(b) ? 1 : 0)   // local first
                };
            bool IsRemote(string b) => b == "remote" || b.StartsWith("remote:", StringComparison.Ordinal) || available.Any(a => a.Name == b && a.Remote);
            foreach (var b in wanted)
            {
                if (!d.Backends.Contains(b) && !(b == "remote" && d.Backends.Any(x => x.StartsWith("remote:", StringComparison.Ordinal)))) continue;
                if (Usable(b, out _)) return b;
            }
            string why = o.Backend != null || o.PreferredBackend != BackendPreference.Auto
                ? $"the requested backend is not offered by the operator or the platform{(o.AllowRemoteExecution ? "" : ", or it is remote and remote execution is not allowed")}"
                : $"none of its backends ({string.Join(", ", d.Backends)}) is available here{(o.AllowRemoteExecution ? "" : " without remote execution")}";
            throw new CapabilityNotSupportedException("operator-backend:" + d.Name, why + ".");
        }

        /// <summary>Saves a table output as a new dataset (SPEC §15.1 Materialize).</summary>
        public DataTable Materialize(OperatorResult result, string output, string datasetName, string description = null)
        {
            var rows = result.Table(output);
            var schema = rows.Schema;
            var t = _context.Datasets.CreateTable(datasetName, StripKeys(schema), description);
            var written = t.InsertMany(rows.Rows.Select(r => (IDictionary<string, object>)schema.Fields.Select((f, i) => (f.Name, r[i])).ToDictionary(x => x.Name, x => x.Item2)));
            // Lineage: from the job that produced the result (record-level when the operator maps rows).
            DataJob job;
            lock (_jobs) job = _jobs.LastOrDefault(j => j.Result == result);
            var rec = job?.Provenance?.CopyFor(t.Name, t.Version, output) ?? new AroAro.DataCore.Provenance.LineageRecord
            {
                Kind = "operator", Output = t.Name, OutputVersion = t.Version, OutputPort = output, StartedAt = DateTimeOffset.UtcNow,
                Status = "unknown", Deterministic = false, Environment = _context.Lineage.Environment(null)
            };
            if (job != null && result.RowLineage != null && result.RowLineage.TryGetValue(output, out var map) && job.InputKeys.Count == 1)
            {
                var keys = job.InputKeys.Values.Single();
                rec.RowMap = Enumerable.Range(0, Math.Min(written.Count, map.Count))
                    .ToDictionary(i => written[i].Key.ToString(), i => (IReadOnlyList<string>)map[i].Where(x => x < keys.Count).Select(x => keys[x]).ToList());
            }
            _context.Lineage.Record(rec);
            return t;
        }

        /// <summary>Output rows need not be unique on any field; materialized tables get generated keys.</summary>
        internal static Schema StripKeys(Schema s)
        {
            var b = Schema.Builder();
            foreach (var f in s.Fields) b.Add(new Field(f.Name, f.Type, true).WithDescription(f.Description).WithUnit(f.Unit).WithSemanticType(f.SemanticType));
            return b.Build();
        }

        private sealed class Progress : IProgress<OperatorProgress>
        {
            private readonly DataJob _job;
            public Progress(DataJob job) { _job = job; }
            public void Report(OperatorProgress value) => _job.Report(value);
        }
    }
}
