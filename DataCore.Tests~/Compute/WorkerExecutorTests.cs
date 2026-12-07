using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Compute;

/// <summary>
/// CHECKLIST 9D-02: operators in another runtime (a Web Worker in WebGL) over Arrow IPC frames.
/// The worker here is a C# double of the jslib's worker: it reads the same frames.
/// </summary>
public class WorkerExecutorTests
{
    /// <summary>Plays the worker: decodes request frames, runs named operators on copies, encodes replies.</summary>
    internal sealed class FakeWorker : IWorkerChannel
    {
        public readonly Dictionary<string, Func<IReadOnlyDictionary<string, OperatorValue>, JsonNode, CancellationToken, Task<WorkerFrame>>> Ops = new();
        public int Requests, Terminated;
        public byte[] LastRequest;

        public async Task<byte[]> SendAsync(byte[] request, CancellationToken ct)
        {
            Requests++;
            LastRequest = request;
            var frame = WorkerFrame.Parse(request);
            string op = frame.Header.Required("op").AsString();
            if (!Ops.TryGetValue(op, out var fn)) return WorkerFrame.Error("unknown_operator", $"no operator '{op}' is registered in the worker").ToBytes();
            try
            {
                using (ct.Register(() => Terminated++))
                    return (await fn(frame.Values(), frame.Header.Required("params"), ct)).ToBytes();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return WorkerFrame.Error("operator_failed", ex.Message).ToBytes(); }
        }
    }

    private static DataContext ContextWith(IComputeProvider executor)
        => DataContext.Create(new DataContextOptions { Platform = ArrowWorkerExecutor.WithCompute(new DataPlatform(), executor) });

    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void Frames_Round_Trip_Tables_Graphs_And_Scalars_As_Arrow()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Add("x", DataType.Float64).Add("at", DataType.Timestamp).Build());
        t.InsertMany(new[] { R(("id", 1), ("name", "a"), ("x", 1.5), ("at", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero))), R(("id", 2), ("name", null), ("x", null), ("at", null)) }.Cast<IDictionary<string, object>>());
        var g = ctx.Datasets.CreateGraph("g");
        g.AddNode("a"); g.AddNode("b"); g.AddEdge("a", "b");
        var inputs = new Dictionary<string, OperatorValue>
        {
            ["input"] = OperatorValue.Of(RowSet.From(t.Snapshot())),
            ["graph"] = OperatorValue.Of(GraphInput.From(g)),
            ["k"] = OperatorValue.OfScalar(3L)
        };
        var bytes = WorkerFrame.Request("op", inputs, new Dictionary<string, object> { ["fields"] = new object[] { "x", "y" }, ["rate"] = 0.5 }).ToBytes();
        Assert.Equal("DCW1", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        var back = WorkerFrame.Parse(bytes);
        Assert.Equal(3, back.Payloads.Count);   // the table, and the graph's nodes and edges
        var values = back.Values();
        Assert.Equal(RowSet.From(t.Snapshot()).Rows.SelectMany(r => r), values["input"].Table.Rows.SelectMany(r => r));
        Assert.Equal(t.Schema.Fields.Select(f => f.Type), values["input"].Table.Schema.Fields.Select(f => f.Type));   // types survive as Arrow metadata
        Assert.Equal(2, values["graph"].Graph.Nodes.Count);
        Assert.Single(values["graph"].Graph.EdgeList);
        Assert.Equal(3L, values["k"].Scalar);
        Assert.Equal(0.5, back.Header["params"]["rate"].AsDouble());
        Assert.Throws<FormatException>(() => WorkerFrame.Parse(new byte[] { 1, 2, 3 }));
        Assert.Throws<FormatException>(() => WorkerFrame.Parse(bytes.Take(bytes.Length - 3).ToArray()));
    }

    /// <summary>Raw <c>runQuery</c> results of DuckDB-Wasm 1.32.0 (Arrow IPC file format, no DataCore metadata).</summary>
    private const string DuckDbRows = "QVJST1cxAAD/////MAEAABAAAAAAAAoADAAGAAUACAAKAAAAAAEEAAwAAAAIAAgAAAAEAAgAAAAEAAAABQAAAMgAAACMAAAAXAAAACwAAAAEAAAAXP///wAAAQYQAAAAFAAAAAQAAAAAAAAAAQAAAGUAAACE////gP///wAAAQIQAAAAFAAAAAQAAAAAAAAAAQAAAGQAAABw////AAAAAUAAAACs////AAABAxAAAAAYAAAABAAAAAAAAAABAAAAYwAGAAgABgAGAAAAAAACANj///8AAAEFEAAAABgAAAAEAAAAAAAAAAEAAABiAAAABAAEAAQAAAAQABQACAAGAAcADAAAABAAEAAAAAAAAQIQAAAAHAAAAAQAAAAAAAAAAQAAAGEAAAAIAAwACAAHAAgAAAAAAAABIAAAAAAAAAD/////WAEAABQAAAAAAAAADAAWAAYABQAIAAwADAAAAAADBAAYAAAAcAAAAAAAAAAAAAoAGAAMAAQACAAKAAAAzAAAABAAAAACAAAAAAAAAAAAAAALAAAAAAAAAAAAAAABAAAAAAAAAAgAAAAAAAAACAAAAAAAAAAQAAAAAAAAAAEAAAAAAAAAGAAAAAAAAAAMAAAAAAAAACgAAAAAAAAAAQAAAAAAAAAwAAAAAAAAAAEAAAAAAAAAOAAAAAAAAAAQAAAAAAAAAEgAAAAAAAAAAQAAAAAAAABQAAAAAAAAABAAAAAAAAAAYAAAAAAAAAABAAAAAAAAAGgAAAAAAAAAAQAAAAAAAAAAAAAABQAAAAIAAAAAAAAAAQAAAAAAAAACAAAAAAAAAAEAAAAAAAAAAgAAAAAAAAABAAAAAAAAAAIAAAAAAAAAAQAAAAAAAAACAAAAAAAAAAEAAAAAAAAA/QAAAAAAAAAqAAAAAAAAAP0AAAAAAAAAAAAAAAEAAAABAAAAAAAAAHgAAAAAAAAA/QAAAAAAAAAAAAAAAAD4PwAAAAAAAAAA/QAAAAAAAAAHAAAAAAAAAAAAAAAAAAAA/QAAAAAAAAD/AAAAAAAAAP////8AAAAAEAAAAAwAFAAGAAgADAAQAAwAAAAAAAQAOAAAACgAAAAEAAAAAQAAAEABAAAAAAAAYAEAAAAAAABwAAAAAAAAAAAAAAAAAAAACAAIAAAABAAIAAAABAAAAAUAAADIAAAAjAAAAFwAAAAsAAAABAAAAFz///8AAAEGEAAAABQAAAAEAAAAAAAAAAEAAABlAAAAhP///4D///8AAAECEAAAABQAAAAEAAAAAAAAAAEAAABkAAAAcP///wAAAAFAAAAArP///wAAAQMQAAAAGAAAAAQAAAAAAAAAAQAAAGMABgAIAAYABgAAAAAAAgDY////AAABBRAAAAAYAAAABAAAAAAAAAABAAAAYgAAAAQABAAEAAAAEAAUAAgABgAHAAwAAAAQABAAAAAAAAECEAAAABwAAAAEAAAAAAAAAAEAAABhAAAACAAMAAgABwAIAAAAAAAAASAAAABYAQAAQVJST1cx";
    private const string DuckDbEmpty = "QVJST1cxAAD/////qAAAABAAAAAAAAoADAAGAAUACAAKAAAAAAEEAAwAAAAIAAgAAAAEAAgAAAAEAAAAAgAAAEAAAAAEAAAA2P///wAAAQUQAAAAGAAAAAQAAAAAAAAAAQAAAGIAAAAEAAQABAAAABAAFAAIAAYABwAMAAAAEAAQAAAAAAABAhAAAAAcAAAABAAAAAAAAAABAAAAYQAAAAgADAAIAAcACAAAAAAAAAEgAAAAAAAAAP////8AAAAAEAAAAAwAFAAGAAgADAAQAAwAAAAAAAQAHAAAAAwAAAAEAAAAAAAAAAAAAAAIAAgAAAAEAAgAAAAEAAAAAgAAAEAAAAAEAAAA2P///wAAAQUQAAAAGAAAAAQAAAAAAAAAAQAAAGIAAAAEAAQABAAAABAAFAAIAAYABwAMAAAAEAAQAAAAAAABAhAAAAAcAAAABAAAAAAAAAABAAAAYQAAAAgADAAIAAcACAAAAAAAAAEgAAAAtAAAAEFSUk9XMQ==";

    [Fact]
    public void Tables_Read_DuckDB_Wasm_Output_In_The_Arrow_File_Format()
    {
        // SELECT * FROM (VALUES (42::INTEGER, 'x', 1.5::DOUBLE, 7::BIGINT, TRUE), (NULL, …)) AS v(a, b, c, d, e)
        var t = WorkerFrame.Table(Convert.FromBase64String(DuckDbRows));
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, t.Schema.Fields.Select(f => f.Name));
        Assert.Equal(new[] { DataTypeKind.Int32, DataTypeKind.String, DataTypeKind.Float64, DataTypeKind.Int64, DataTypeKind.Bool }, t.Schema.Fields.Select(f => f.Type.Kind));
        Assert.Equal(new object[] { 42, "x", 1.5, 7L, true }, t.Rows[0]);
        Assert.All(t.Rows[1], Assert.Null);
        var empty = WorkerFrame.Table(Convert.FromBase64String(DuckDbEmpty));
        Assert.Equal(new[] { "a", "b" }, empty.Schema.Fields.Select(f => f.Name));
        Assert.Equal(0, empty.Count);
    }

    [Fact]
    public async Task The_Executor_Runs_Worker_Operators_On_Copies_And_Maps_Errors()
    {
        var worker = new FakeWorker();
        worker.Ops["scale"] = (inputs, ps, ct) =>
        {
            var t = inputs["input"].Table;
            double f = ps["factor"].AsDouble();
            int xi = t.Index("x");
            var rows = t.Rows.Select(r => r.Select((v, i) => i == xi && v != null ? (object)((double)v * f) : v).ToArray()).ToList();
            return Task.FromResult(WorkerFrame.Reply(new Dictionary<string, OperatorValue> { ["output"] = OperatorValue.Of(new RowSet(t.Schema, rows)) }, new Dictionary<string, object> { ["rows"] = (long)rows.Count }));
        };
        worker.Ops["boom"] = (_, _, _) => throw new InvalidOperationException("the JS operator threw");
        var exec = new ArrowWorkerExecutor("webworker", worker);
        Assert.True(exec.IsIsolated);
        Assert.False(exec.IsRemote);

        using var ctx = ContextWith(exec);
        var t = ctx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(0, 5).Select(i => (IDictionary<string, object>)R(("id", i), ("x", i == 2 ? null : (object)(i * 1.5)))));
        exec.Declare(ctx, new OperatorDescriptor
        {
            Name = "scale", Description = "x × factor, in the worker",
            Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
            Parameters = new[] { new OperatorParameter("factor", DataType.Float64, required: true) }
        });
        var job = ctx.Jobs.Run("scale", new Dictionary<string, OperatorInput> { ["input"] = "m" }, new Dictionary<string, object> { ["factor"] = 2.0 });
        Assert.Equal("webworker", job.Backend);
        var result = await job.Task;
        Assert.Equal(new object[] { 0.0, 3.0, null, 9.0, 12.0 }, result.Table("output").Column("x").ToArray());
        Assert.Equal(5L, result.Metrics["rows"]);
        Assert.Equal(1.5, RowSet.From(t.Snapshot())[1, "x"]);   // the worker changed a copy

        var ex = await Assert.ThrowsAsync<OperatorException>(() => exec.ExecuteAsync("boom", new Dictionary<string, OperatorValue>(), null, CancellationToken.None));
        Assert.Contains("the JS operator threw", ex.Message);
        Assert.Contains("operator_failed", ex.Message);
        var missing = await Assert.ThrowsAsync<OperatorException>(() => exec.ExecuteAsync("nope", new Dictionary<string, OperatorValue>(), null, CancellationToken.None));
        Assert.Contains("unknown_operator", missing.Message);

        // A worker that cannot start at all, and one that sends garbage.
        var broken = new ArrowWorkerExecutor("broken", new Channel((_, _) => throw new WorkerChannelException("Worker failed to load")));
        Assert.Contains("failed to load", (await Assert.ThrowsAsync<OperatorException>(() => broken.ExecuteAsync("x", null, null, CancellationToken.None))).Message);
        var garbage = new ArrowWorkerExecutor("garbage", new Channel((_, _) => Task.FromResult(new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 })));
        Assert.Contains("unreadable", (await Assert.ThrowsAsync<OperatorException>(() => garbage.ExecuteAsync("x", null, null, CancellationToken.None))).Message);
    }

    private sealed class Channel : IWorkerChannel
    {
        private readonly Func<byte[], CancellationToken, Task<byte[]>> _send;
        public Channel(Func<byte[], CancellationToken, Task<byte[]>> send) { _send = send; }
        public Task<byte[]> SendAsync(byte[] request, CancellationToken ct) => _send(request, ct);
    }

    [Fact]
    public async Task Cancelling_A_Job_Terminates_The_Worker_Request()
    {
        var worker = new FakeWorker();
        var started = new TaskCompletionSource<bool>();
        worker.Ops["slow"] = async (_, _, ct) => { started.TrySetResult(true); await Task.Delay(Timeout.Infinite, ct); return null; };
        var exec = new ArrowWorkerExecutor("webworker", worker);
        using var ctx = ContextWith(exec);
        exec.Declare(ctx, new OperatorDescriptor { Name = "slow", Outputs = new[] { new PortDescriptor("output", PortKind.Table) } });
        var job = ctx.Jobs.Run("slow", new Dictionary<string, OperatorInput>());
        await started.Task;
        job.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.Task);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(1, worker.Terminated);
    }

    [Fact]
    public async Task Untrusted_Operators_Go_To_The_Isolated_Worker()
    {
        var worker = new FakeWorker();
        worker.Ops["shout"] = (inputs, _, _) =>
        {
            var t = inputs["input"].Table;
            int i = t.Index("s");
            return Task.FromResult(WorkerFrame.Reply(new Dictionary<string, OperatorValue> { ["output"] = OperatorValue.Of(new RowSet(t.Schema, t.Rows.Select(r => r.Select((v, k) => k == i ? (object)((string)v).ToUpperInvariant() : v).ToArray()).ToList())) }));
        };
        var exec = new ArrowWorkerExecutor("webworker", worker);
        using var ctx = ContextWith(exec);
        ctx.Security.RequireIsolationForUntrusted = true;
        var t = ctx.Datasets.CreateTable("s", Schema.Builder().Add("s", DataType.String).Build());
        t.Insert(R(("s", "hi")));
        // A third-party operator with a managed implementation: not trusted, so it must not run in this process.
        ctx.Operators.Register(new Shout());
        var job = ctx.Jobs.Run("shout", new Dictionary<string, OperatorInput> { ["input"] = "s" });
        Assert.Equal("webworker", job.Backend);
        Assert.Equal("HI", (await job.Task).Table("output")[0, "s"]);
        Assert.Equal(1, worker.Requests);
    }

    private sealed class Shout : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "shout", Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
        };
        protected override OperatorResult Execute(OperatorContext context, CancellationToken ct) => throw new InvalidOperationException("ran in process");
    }
}
