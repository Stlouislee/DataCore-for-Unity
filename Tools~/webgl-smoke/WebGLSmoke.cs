// Scene script of the WebGL smoke run (Tools~/webgl-smoke.sh). Copied into a throwaway host project.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.UnityIntegration;
using DataCore.Tests.Compute;
using UnityEngine;
using Debug = UnityEngine.Debug;

public sealed class WebGLSmoke : MonoBehaviour
{
    private const string DuckDbModule = "@DUCKDB_MODULE@";
    private const bool SkipSliced = @SKIP_SLICED@;
    private readonly List<double> _pump = new List<double>();
    private readonly List<double> _delta = new List<double>();
    private bool _recording;
    private bool _ok = true;

    private static void Log(string line) => Debug.Log("SMOKE " + line);

    private void LateUpdate()
    {
        if (!_recording) return;
        _pump.Add(DataCoreFrameLoop.LastFrameTime.TotalMilliseconds);
        _delta.Add(Time.unscaledDeltaTime * 1000.0);
    }

    private void Record() { _pump.Clear(); _delta.Clear(); _recording = true; }

    private static string Stats(List<double> xs)
    {
        if (xs.Count == 0) return "n=0";
        var s = xs.OrderBy(x => x).ToList();
        return $"n={s.Count} p50={s[s.Count / 2]:F2} p95={s[Math.Min(s.Count - 1, (int)(s.Count * 0.95))]:F2} max={s[s.Count - 1]:F2}";
    }

    /// <summary>Waits for a task, logging progress every 10 s and giving up after <paramref name="seconds"/>.</summary>
    private IEnumerator Wait(System.Threading.Tasks.Task task, string what, Func<string> state, double seconds = 60)
    {
        var sw = Stopwatch.StartNew();
        double next = 10;
        while (!task.IsCompleted)
        {
            if (sw.Elapsed.TotalSeconds > next)
            {
                Log($"WAIT {what} {next:F0}s state={state()} task={task.Status} worker_requests={WebWorkerExecutor.Requests} replies={WebWorkerExecutor.Replies}");
                next += 10;
            }
            if (sw.Elapsed.TotalSeconds > seconds) { Log($"TIMEOUT {what}"); _ok = false; yield break; }
            yield return null;
        }
    }

    private IEnumerator Start()
    {
        Application.runInBackground = true;
        yield return null;
        var caps = DataPlatform.Current.Capabilities;
        Log($"START platform={caps} threads={DataCoreScheduler.UsesBackgroundThreads} budget_ms={DataCoreFrameLoop.Budget.TotalMilliseconds}");
        if (!SkipSliced) yield return Sliced();
        yield return Worker();
        Log($"DONE ok={_ok}");
    }

    // ── 9D-01: sliced operators on the frame loop ──────────────────
    private IEnumerator Sliced()
    {
        var ctx = DataContext.Create();
        var workloads = SlicedWorkloads.Build(ctx);
        foreach (var w in workloads)
        {
            // Reference: the same operator in one go on the main thread (what slicing avoids).
            var sw = Stopwatch.StartNew();
            var reference = ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed, Cooperative = false });
            string want = SlicedWorkloads.Fingerprint(reference.Wait());
            double blocking = sw.Elapsed.TotalMilliseconds;
            yield return null;

            var job = ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed });
            bool queued = !job.Task.IsCompleted;
            Record();
            sw.Restart();
            while (!job.Task.IsCompleted) yield return null;
            _recording = false;
            double wall = sw.Elapsed.TotalMilliseconds;
            if (job.Status != JobStatus.Succeeded) { _ok = false; Log($"SLICED {w.Operator} status={job.Status} error={job.Error}"); continue; }
            string got = SlicedWorkloads.Fingerprint(job.Task.Result);
            var work = _pump.Where(x => x > 0).ToList();
            Log($"SLICED {w.Operator} cooperative={queued} frames={_pump.Count} pump_ms[{Stats(work)}] frame_ms[{Stats(_delta)}] blocking_ms={blocking:F1} wall_ms={wall:F0} " +
                $"slices={job.Slices} longest_slice_ms={job.LongestSlice.TotalMilliseconds:F2} fingerprint={got} equal_inline={got == want}");
            if (got != want || !queued) _ok = false;
            yield return null;
        }
        ctx.Dispose();
    }

    // ── 9D-02 / 9D-03: Web Worker executor and DuckDB-Wasm ─────────
    private IEnumerator Worker()
    {
        var exec = new WebWorkerExecutor();
        exec.UseDuckDb(DuckDbModule);
        exec.Define(
            "DataCore.register('echo', function (inputs, params) { return { outputs: { output: inputs.input }, metrics: { factor: params.factor } }; });" +
            "DataCore.register('spin', function () { var t = Date.now(); while (Date.now() - t < 120000) {} return { outputs: {} }; });" +
            "DataCore.register('fail', function () { throw new Error('thrown in the worker'); });");
        var ctx = DataContext.Create(new DataContextOptions { Platform = ArrowWorkerExecutor.WithCompute(DataPlatform.Current, exec) });
        ProviderConformance.CreateData(ctx);
        PortDescriptor[] TableIn() => new[] { new PortDescriptor("input", PortKind.Table) };
        PortDescriptor[] TableOut() => new[] { new PortDescriptor("output", PortKind.Table, optional: true) };
        exec.Declare(ctx, new OperatorDescriptor { Name = "echo", Inputs = TableIn(), Outputs = TableOut(), Parameters = new[] { new OperatorParameter("factor", DataType.Float64) } });
        exec.Declare(ctx, new OperatorDescriptor { Name = "spin", Outputs = TableOut() });
        exec.Declare(ctx, new OperatorDescriptor { Name = "fail", Outputs = TableOut() });

        // Arrow round trip through a JS operator.
        var echo = ctx.Jobs.Run("echo", new Dictionary<string, OperatorInput> { ["input"] = ProviderConformance.Orders }, new Dictionary<string, object> { ["factor"] = 2.5 });
        yield return Wait(echo.Task, "echo", () => echo.Status.ToString());
        if (echo.Status == JobStatus.Succeeded)
        {
            var input = ctx.Queries.Execute(AroAro.DataCore.Plan.Query.From(ProviderConformance.Orders).Plan);
            var output = echo.Task.Result.Table("output");
            string diff = ProviderConformance.Compare(input.Schema, input.Rows, output.Schema, output.Rows);
            Log($"WORKER echo backend={echo.Backend} rows={output.Count} equal={diff == null} metric_factor={echo.Task.Result.Metrics["factor"]} {diff}");
            if (diff != null) _ok = false;
        }
        else { _ok = false; Log($"WORKER echo status={echo.Status} error={echo.Error}"); }

        // A busy worker does not block the main thread; cancelling terminates it.
        var spin = ctx.Jobs.Run("spin", new Dictionary<string, OperatorInput>());
        Record();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalMilliseconds < 1000) yield return null;
        spin.Cancel();
        yield return Wait(spin.Task, "spin", () => spin.Status.ToString());
        _recording = false;
        Log($"WORKER spin status={spin.Status} frames_while_busy={_delta.Count} frame_ms[{Stats(_delta)}]");
        if (spin.Status != JobStatus.Cancelled || _delta.Count < 10) _ok = false;

        var fail = ctx.Jobs.Run("fail", new Dictionary<string, OperatorInput>());
        yield return Wait(fail.Task, "fail", () => fail.Status.ToString());
        Log($"WORKER fail status={fail.Status} error_type={fail.Error?.GetType().Name} message={fail.Error?.Message}");
        if (fail.Status != JobStatus.Failed || !(fail.Error is OperatorException)) _ok = false;

        // The conformance corpus: managed engine vs DuckDB-Wasm in the worker.
        var provider = new DuckDbExecutionProvider(ctx, exec);
        int equal = 0, total = 0;
        foreach (var (name, plan, ps) in ProviderConformance.Corpus())
        {
            total++;
            var managed = ctx.Queries.Execute(plan, ps);
            Record();
            sw.Restart();
            System.Threading.Tasks.Task<RowSet> t;
            try { t = provider.QueryAsync(plan, ps); }
            catch (Exception ex) { _ok = false; Log($"CORPUS {name} refused: {ex.Message}"); continue; }
            yield return Wait(t, name, () => t.Status.ToString(), 180);
            _recording = false;
            if (!t.IsCompleted) { _ok = false; continue; }
            double ms = sw.Elapsed.TotalMilliseconds;
            if (t.IsFaulted) { _ok = false; Log($"CORPUS {name} error={t.Exception?.GetBaseException().Message}"); continue; }
            string diff = ProviderConformance.Compare(managed.Schema, managed.Rows, t.Result.Schema, t.Result.Rows);
            if (diff == null) equal++; else _ok = false;
            Log($"CORPUS {name} rows={managed.Count} equal={diff == null} ms={ms:F0} frame_ms[{Stats(_delta)}] {diff}");
        }
        Log($"CORPUS summary equal={equal}/{total}");
        ctx.Dispose();
    }
}
