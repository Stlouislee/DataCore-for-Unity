using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore
{
    /// <summary>
    /// One message between DataCore and an out-of-process operator host (a Web Worker in WebGL):
    /// a JSON header and the binary payloads it describes, tables as Arrow IPC streams (SPEC §18).
    /// </summary>
    /// <remarks>
    /// Layout: the bytes <c>DCW1</c>, the header length (uint32, little endian), the UTF-8 JSON
    /// header, then the payloads back to back. A request header is
    /// <c>{"op", "params", "inputs": [{"port", "kind": "table", "bytes"} | {"port", "kind": "graph", "key", "nodes", "edges"} | {"port", "kind": "scalar", "value"}]}</c>;
    /// a reply is <c>{"outputs": [same shapes], "metrics": {…}}</c> or <c>{"error": {"code", "message"}}</c>.
    /// The worker side of the same format is in <c>DataCoreWorker.jslib</c>.
    /// </remarks>
    public sealed class WorkerFrame
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("DCW1");

        public WorkerFrame(JsonNode header, IReadOnlyList<byte[]> payloads = null)
        {
            Header = header ?? throw new ArgumentNullException(nameof(header));
            Payloads = payloads ?? Array.Empty<byte[]>();
        }

        public JsonNode Header { get; }
        public IReadOnlyList<byte[]> Payloads { get; }

        public byte[] ToBytes()
        {
            var header = Encoding.UTF8.GetBytes(Header.ToJson());
            var ms = new MemoryStream(8 + header.Length + Payloads.Sum(p => p.Length));
            ms.Write(Magic, 0, 4);
            uint n = (uint)header.Length;
            ms.WriteByte((byte)n); ms.WriteByte((byte)(n >> 8)); ms.WriteByte((byte)(n >> 16)); ms.WriteByte((byte)(n >> 24));
            ms.Write(header, 0, header.Length);
            foreach (var p in Payloads) ms.Write(p, 0, p.Length);
            return ms.ToArray();
        }

        /// <summary>Splits a frame; payload lengths come from the header (<c>bytes</c>, <c>nodes</c>, <c>edges</c> of each entry).</summary>
        public static WorkerFrame Parse(byte[] frame)
        {
            if (frame == null || frame.Length < 8 || frame[0] != Magic[0] || frame[1] != Magic[1] || frame[2] != Magic[2] || frame[3] != Magic[3])
                throw new FormatException("Not a DataCore worker frame.");
            // Lengths are checked in 64-bit arithmetic: a hostile length cannot wrap around.
            long len = (uint)(frame[4] | frame[5] << 8 | frame[6] << 16 | frame[7] << 24);
            if (8 + len > frame.Length) throw new FormatException("Truncated worker frame header.");
            JsonNode header;
            try { header = JsonNode.Parse(Encoding.UTF8.GetString(frame, 8, (int)len)); }
            catch (Exception ex) when (!(ex is FormatException)) { throw new FormatException("Unreadable worker frame header: " + ex.Message, ex); }
            if (header.Kind != JsonKind.Object) throw new FormatException("A worker frame header must be a JSON object.");
            var payloads = new List<byte[]>();
            long at = 8 + len;
            foreach (var entry in Entries(header))
                foreach (var size in Sizes(entry))
                {
                    if (size < 0 || at + size > frame.Length) throw new FormatException("Truncated worker frame payload.");
                    var p = new byte[size];
                    Buffer.BlockCopy(frame, (int)at, p, 0, (int)size);
                    payloads.Add(p);
                    at += size;
                }
            return new WorkerFrame(header, payloads);
        }

        /// <summary>The <c>inputs</c> or <c>outputs</c> entries; <see cref="FormatException"/> if they are not an array of objects.</summary>
        internal static IEnumerable<JsonNode> Entries(JsonNode header)
        {
            var list = header["inputs"] ?? header["outputs"];
            if (list == null || list.IsNull) return Array.Empty<JsonNode>();
            if (list.Kind != JsonKind.Array || list.Items.Any(e => e == null || e.Kind != JsonKind.Object))
                throw new FormatException("A worker frame's inputs/outputs must be an array of objects.");
            return list.Items;
        }

        internal static IEnumerable<long> Sizes(JsonNode entry)
        {
            long Size(string name)
            {
                var n = entry.Required(name);
                if (n.Kind != JsonKind.Number || !long.TryParse(n.NumberText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) || v < 0 || v > int.MaxValue)
                    throw new FormatException($"Worker frame entry has an invalid '{name}' size.");
                return v;
            }
            switch (entry["kind"] is JsonNode k && k.Kind == JsonKind.String ? k.AsString() : null)
            {
                case "table": yield return Size("bytes"); break;
                case "graph": yield return Size("nodes"); yield return Size("edges"); break;
            }
        }

        // ── Values ─────────────────────────────────────────────────

        /// <summary>A table as one Arrow IPC stream (types kept in the field metadata).</summary>
        public static byte[] Arrow(RowSet table)
        {
            var ms = new MemoryStream();
            ArrowExchange.WriteStream(ms, new[] { ArrowExchange.ToRecordBatch(table.Schema, table.Rows) });
            return ms.ToArray();
        }

        /// <summary>A table from Arrow IPC bytes, stream or file format (DuckDB-Wasm returns the file format); all batches.</summary>
        public static RowSet Table(byte[] ipc)
        {
            Schema schema = null;
            var rows = new List<object[]>();
            bool file = ipc.Length >= 6 && ipc[0] == (byte)'A' && ipc[1] == (byte)'R' && ipc[2] == (byte)'R' && ipc[3] == (byte)'O' && ipc[4] == (byte)'W' && ipc[5] == (byte)'1';
            using (var ms = new MemoryStream(ipc))
            using (var reader = file ? new Apache.Arrow.Ipc.ArrowFileReader(ms) : new Apache.Arrow.Ipc.ArrowStreamReader(ms))
            {
                Apache.Arrow.RecordBatch batch;
                while ((batch = reader.ReadNextRecordBatch()) != null)
                {
                    var (s, r) = ArrowExchange.FromRecordBatch(batch);
                    schema ??= s;
                    rows.AddRange(r);
                }
                // No batch: an empty result, described by the schema message alone.
                schema ??= reader.Schema != null ? ArrowExchange.SchemaOf(reader.Schema) : throw new FormatException("The Arrow data has neither a schema nor a record batch.");
            }
            return new RowSet(schema, rows);
        }

        public static JsonNode Json(object value) => Provenance.LineageStore.ValueJson(value);

        /// <summary>Plain value of a JSON scalar or array (numbers: <c>long</c> when integral, else <c>double</c>).</summary>
        public static object Value(JsonNode n)
        {
            if (n == null || n.IsNull) return null;
            switch (n.Kind)
            {
                case JsonKind.Boolean: return n.AsBoolean();
                case JsonKind.String: return n.AsString();
                case JsonKind.Number: return long.TryParse(n.NumberText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l) ? (object)l : n.AsDouble();
                case JsonKind.Array: return n.Items.Select(Value).ToList();
                default: return n.ToJson();
            }
        }

        /// <summary>A request to run <paramref name="op"/>.</summary>
        public static WorkerFrame Request(string op, IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters)
        {
            var ps = JsonNode.Object();
            foreach (var kv in (parameters ?? new Dictionary<string, object>()).OrderBy(k => k.Key, StringComparer.Ordinal)) ps.Set(kv.Key, Json(kv.Value));
            var (entries, payloads) = Values(inputs);
            return new WorkerFrame(JsonNode.Object().Set("op", op).Set("params", ps).Set("inputs", entries), payloads);
        }

        /// <summary>A reply with outputs and metrics.</summary>
        public static WorkerFrame Reply(IReadOnlyDictionary<string, OperatorValue> outputs, IReadOnlyDictionary<string, object> metrics = null)
        {
            var (entries, payloads) = Values(outputs);
            var m = JsonNode.Object();
            foreach (var kv in metrics ?? new Dictionary<string, object>()) m.Set(kv.Key, Json(kv.Value));
            return new WorkerFrame(JsonNode.Object().Set("outputs", entries).Set("metrics", m), payloads);
        }

        public static WorkerFrame Error(string code, string message)
            => new WorkerFrame(JsonNode.Object().Set("error", JsonNode.Object().Set("code", code ?? "error").Set("message", message ?? "")));

        private static (JsonNode, List<byte[]>) Values(IReadOnlyDictionary<string, OperatorValue> values)
        {
            var entries = JsonNode.Array();
            var payloads = new List<byte[]>();
            foreach (var kv in (values ?? new Dictionary<string, OperatorValue>()).OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var v = kv.Value;
                switch (v.Kind)
                {
                    case PortKind.Table:
                        var t = Arrow(v.Table);
                        payloads.Add(t);
                        entries.Add(JsonNode.Object().Set("port", kv.Key).Set("kind", "table").Set("bytes", t.Length));
                        break;
                    case PortKind.Graph:
                        var n = Arrow(v.Graph.Nodes);
                        var e = Arrow(v.Graph.Edges);
                        payloads.Add(n); payloads.Add(e);
                        entries.Add(JsonNode.Object().Set("port", kv.Key).Set("kind", "graph").Set("key", v.Graph.NodeKey).Set("nodes", n.Length).Set("edges", e.Length));
                        break;
                    default:
                        entries.Add(JsonNode.Object().Set("port", kv.Key).Set("kind", "scalar").Set("value", Json(v.Scalar)));
                        break;
                }
            }
            return (entries, payloads);
        }

        /// <summary>The ports of a request or reply, with their values.</summary>
        public IReadOnlyDictionary<string, OperatorValue> Values()
        {
            var values = new Dictionary<string, OperatorValue>(StringComparer.Ordinal);
            int p = 0;
            foreach (var entry in Entries(Header))
            {
                var portNode = entry.Required("port");
                if (portNode.Kind != JsonKind.String) throw new FormatException("A worker frame entry's port must be a string.");
                string port = portNode.AsString();
                switch (entry.GetString("kind"))
                {
                    case "table": values[port] = OperatorValue.Of(Table(Payloads[p++])); break;
                    case "graph":
                        var nodes = Table(Payloads[p++]);
                        var edges = Table(Payloads[p++]);
                        values[port] = OperatorValue.Of(new GraphInput(nodes, edges, entry.GetString("key")));
                        break;
                    case "scalar": values[port] = OperatorValue.OfScalar(Value(entry["value"])); break;
                    default: throw new FormatException($"Port '{port}' has unknown kind '{entry.GetString("kind")}'.");
                }
            }
            return values;
        }
    }

    /// <summary>Carries worker frames to an operator host and back (a Web Worker, a test double).</summary>
    public interface IWorkerChannel
    {
        /// <summary>Sends a request frame; completes with the reply frame. Cancelling should stop the work (terminate the worker).</summary>
        Task<byte[]> SendAsync(byte[] request, CancellationToken ct);
    }

    /// <summary>The operator host could not run the request at all (it failed to start, crashed or was terminated).</summary>
    public sealed class WorkerChannelException : Exception
    {
        public WorkerChannelException(string message) : base(message) { }
    }

    /// <summary>
    /// Runs operators in another runtime that only sees copies of their inputs (SPEC §17.2, §19):
    /// inputs and outputs travel as Arrow IPC through an <see cref="IWorkerChannel"/>; failures
    /// become <see cref="OperatorException"/>. The Unity integration's <c>WebWorkerExecutor</c>
    /// is this with a Web Worker channel.
    /// </summary>
    public class ArrowWorkerExecutor : IOperatorExecutor
    {
        private readonly IWorkerChannel _channel;

        public ArrowWorkerExecutor(string name, IWorkerChannel channel)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("An executor needs a name.", nameof(name)) : name;
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        }

        public string Name { get; }

        /// <summary>Workers run on this device.</summary>
        public bool IsRemote => false;

        /// <summary>The worker cannot reach this runtime's memory: it gets copies of its inputs and nothing else.</summary>
        public bool IsIsolated => true;

        public async Task<OperatorResult> ExecuteAsync(string operatorName, IReadOnlyDictionary<string, OperatorValue> inputs,
            IReadOnlyDictionary<string, object> parameters, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] reply;
            try { reply = await _channel.SendAsync(WorkerFrame.Request(operatorName, inputs ?? new Dictionary<string, OperatorValue>(), parameters).ToBytes(), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (WorkerChannelException ex) { throw new OperatorException($"Operator '{operatorName}' on '{Name}': {ex.Message}", ex); }
            ct.ThrowIfCancellationRequested();
            if (reply == null) throw new OperatorException($"Operator '{operatorName}' on '{Name}' sent no reply.");
            // Whatever the worker sent, a malformed reply is the operator's failure, never a raw runtime exception.
            try
            {
                var frame = WorkerFrame.Parse(reply);
                if (frame.Header["error"] is JsonNode err && !err.IsNull)
                {
                    string code = err.Kind == JsonKind.Object && err["code"] is JsonNode c && c.Kind == JsonKind.String ? c.AsString() : "error";
                    string message = err.Kind == JsonKind.Object && err["message"] is JsonNode msg && msg.Kind == JsonKind.String ? msg.AsString() : err.ToJson();
                    throw new OperatorException($"Operator '{operatorName}' on '{Name}' failed ({code}): {message}");
                }
                var outputs = frame.Values();
                var metrics = new Dictionary<string, object>(StringComparer.Ordinal);
                if (frame.Header["metrics"] is JsonNode m && m.Kind == JsonKind.Object)
                    foreach (var kv in m.Members) metrics[kv.Key] = WorkerFrame.Value(kv.Value);
                return new OperatorResult(outputs, metrics);
            }
            catch (OperatorException) { throw; }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw new OperatorException($"Operator '{operatorName}' on '{Name}' sent an unreadable reply: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Makes an operator that only the worker implements known to a context, so jobs can run it
        /// by name (<c>context.Jobs.Run</c>); its backend is this executor. The context's platform
        /// must list the executor among its compute providers (see <see cref="WithCompute"/>).
        /// </summary>
        public IDataOperator Declare(DataContext context, OperatorDescriptor descriptor)
        {
            if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
            descriptor.Backends = new[] { Name };
            var op = new WorkerOperator(descriptor);
            context.Operators.Register(op);
            return op;
        }

        /// <summary>A copy of <paramref name="platform"/> that also offers <paramref name="providers"/> as compute.</summary>
        public static IDataPlatform WithCompute(IDataPlatform platform, params IComputeProvider[] providers)
            => new DataPlatform(platform.Capabilities, platform.Scheduler, platform.FileSystem, platform.Network,
                platform.Compute.Concat(providers ?? Array.Empty<IComputeProvider>()).ToList(), platform.Credentials);

        private sealed class WorkerOperator : OperatorBase
        {
            public WorkerOperator(OperatorDescriptor d) { Descriptor = d; }
            public override OperatorDescriptor Descriptor { get; }
            protected override OperatorResult Execute(OperatorContext context, CancellationToken ct)
                => throw new CapabilityNotSupportedException("operator-backend:" + Descriptor.Name, $"'{Descriptor.Name}' runs only on '{string.Join(", ", Descriptor.Backends)}'.");
        }
    }
}
