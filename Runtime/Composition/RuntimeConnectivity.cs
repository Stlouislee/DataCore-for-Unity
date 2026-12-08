using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using Microsoft.Data.Analysis;
using DcSchema = AroAro.DataCore.Model.Schema;

namespace AroAro.DataCore
{
    /// <summary>Installs what the runtime assembly adds to a context: Arrow IPC files, WebSocket, SSE and MQTT transports.</summary>
    public static class RuntimeConnectivity
    {
        public static DataContext UseRuntimeConnectivity(this DataContext context)
        {
            if (!context.Formats.All.Any(f => f.Name == "arrow")) context.Formats.Register(new ArrowIpcFormat());
            context.Transports.Register(new WebSocketTransport());
            context.Transports.Register(new SseTransport());
            context.Transports.Register(MqttChannels.CreateTransport(context.Platform));
            return context;
        }
    }

    /// <summary>Arrow IPC files (SPEC §6 本地文件: Arrow IPC) for reading and export: reads the stream and file formats, writes the stream format.</summary>
    public sealed class ArrowIpcFormat : IDataFormatProvider
    {
        public string Name => "arrow";
        public IReadOnlyList<string> Extensions { get; } = new[] { "arrow", "arrows", "feather" };
        /// <summary>What <see cref="Write"/> produces: the IPC stream format. <see cref="Read"/> takes the stream and the file (Feather v2) formats.</summary>
        public string MediaType => "application/vnd.apache.arrow.stream";
        public bool CanRead => true;
        public bool CanWrite => true;

        public FormatResult Read(Stream input, FormatOptions options)
        {
            var result = new FormatResult();
            foreach (var batch in ArrowExchange.ReadStream(input))
            {
                var (schema, rows) = ArrowExchange.FromRecordBatch(batch);
                result.Schema ??= schema;
                result.Rows.AddRange(rows);
            }
            result.Schema ??= DcSchema.Builder().Build();
            return result;
        }

        public void Write(Stream output, DcSchema schema, IEnumerable<object[]> rows, FormatOptions options)
            => ArrowExchange.WriteStream(output, new[] { ArrowExchange.ToRecordBatch(schema, rows.ToList()) });
    }

    /// <summary>
    /// C# collections as a source (SPEC §6 In-memory): public properties and fields of the element
    /// type become fields. Each read sees the collection as it is then.
    /// </summary>
    public sealed class CollectionConnector : DataConnectorBase
    {
        private readonly Dictionary<string, (DcSchema Schema, Func<IReadOnlyList<object[]>> Rows)> _sets = new Dictionary<string, (DcSchema, Func<IReadOnlyList<object[]>>)>(StringComparer.Ordinal);

        public CollectionConnector Add<T>(string name, Func<IEnumerable<T>> items)
        {
            var members = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .Select(p => (p.Name, Type: p.PropertyType, Get: (Func<object, object>)p.GetValue))
                .Concat(typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance).Select(f => (f.Name, Type: f.FieldType, Get: (Func<object, object>)f.GetValue)))
                .Where(m => TypeOf(m.Type) != null).ToList();
            var b = DcSchema.Builder();
            foreach (var m in members) b.Add(m.Name, TypeOf(m.Type));
            var schema = b.Build();
            _sets[name] = (schema, () => items().Select(x => members.Select((m, i) => DataValues.Normalize(Plain(m.Get(x)), schema.Fields[i].Type)).ToArray()).ToList());
            return this;
        }

        public CollectionConnector Add<T>(string name, IEnumerable<T> items) => Add(name, () => items);

        private static object Plain(object v) => v is DateTime d ? new DateTimeOffset(DateTime.SpecifyKind(d, d.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : d.Kind)) : v is Enum e ? e.ToString() : v;

        internal static DataType TypeOf(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t == typeof(string) || t.IsEnum || t == typeof(Guid)) return DataType.String;
            if (t == typeof(int) || t == typeof(short) || t == typeof(byte)) return DataType.Int32;
            if (t == typeof(long)) return DataType.Int64;
            if (t == typeof(float) || t == typeof(double)) return DataType.Float64;
            if (t == typeof(decimal)) return DataType.Decimal;
            if (t == typeof(bool)) return DataType.Bool;
            if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return DataType.Timestamp;
            return null;   // nested objects are skipped
        }

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor { Name = "collections", Description = "C# collections", Capabilities = ConnectorCapabilities.Read };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)_sets.Keys.Select(k => new DatasetDescriptor(new DatasetRef(k))).ToList());
        private (DcSchema Schema, Func<IReadOnlyList<object[]>> Rows) Get(DatasetRef d) => _sets.TryGetValue(d.Path, out var s) ? s : throw new ResourceNotFoundException("collection", d.Path);
        public override Task<DcSchema> GetSchemaAsync(DatasetRef d, CancellationToken ct) => Task.FromResult(Get(d).Schema);
        public override Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
        {
            var (schema, rows) = Get(r.Dataset);
            var data = rows();
            return Task.FromResult(new DataResult(schema, r.Limit.HasValue ? data.Take((int)r.Limit.Value).ToList() : data));
        }
    }

    /// <summary><c>Microsoft.Data.Analysis.DataFrame</c>s as a source (SPEC §6 In-memory: DataFrame).</summary>
    public sealed class DataFrameConnector : DataConnectorBase
    {
        private readonly Dictionary<string, Func<DataFrame>> _frames = new Dictionary<string, Func<DataFrame>>(StringComparer.Ordinal);

        public DataFrameConnector Add(string name, Func<DataFrame> frame) { _frames[name] = frame; return this; }
        public DataFrameConnector Add(string name, DataFrame frame) => Add(name, () => frame);

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor { Name = "dataframes", Description = "Microsoft.Data.Analysis DataFrames", Capabilities = ConnectorCapabilities.Read };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)_frames.Keys.Select(k => new DatasetDescriptor(new DatasetRef(k))).ToList());

        private DataFrame Get(DatasetRef d) => _frames.TryGetValue(d.Path, out var f) ? f() : throw new ResourceNotFoundException("dataframe", d.Path);

        private static DcSchema SchemaOf(DataFrame df)
        {
            var b = DcSchema.Builder();
            foreach (var c in df.Columns) b.Add(c.Name, CollectionConnector.TypeOf(c.DataType) ?? DataType.String);
            return b.Build();
        }

        public override Task<DcSchema> GetSchemaAsync(DatasetRef d, CancellationToken ct) => Task.FromResult(SchemaOf(Get(d)));

        public override Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
        {
            var df = Get(r.Dataset);
            var schema = SchemaOf(df);
            long n = Math.Min(df.Rows.Count, r.Limit ?? long.MaxValue);
            var rows = new List<object[]>();
            for (long i = 0; i < n; i++)
                rows.Add(df.Columns.Select((c, j) => schema.Fields[j].Type.Equals(DataType.String) && c[i] != null ? c[i].ToString() : DataValues.Normalize(c[i] is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : c[i], schema.Fields[j].Type)).ToArray());
            return Task.FromResult(new DataResult(schema, rows));
        }
    }

    /// <summary>WebSocket transport (<c>ws://</c>, <c>wss://</c>). A subscription may send a subscribe frame: property <c>subscribe_message</c> with <c>{topic}</c>.</summary>
    public sealed class WebSocketTransport : IDataTransport, AroAro.DataCore.Platform.IPlatformRequirements
    {
        /// <summary>System.Net.WebSockets opens its own socket: not available in WebGL (use a browser WebSocket bridge or a gateway).</summary>
        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.RawSockets };
        public IReadOnlyList<string> Schemes { get; } = new[] { "ws", "wss" };

        public async Task<IMessageConnection> ConnectAsync(string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            var ws = new ClientWebSocket();
            foreach (var h in headers ?? new Dictionary<string, string>())
                if (h.Key.StartsWith("header:", StringComparison.Ordinal)) ws.Options.SetRequestHeader(h.Key.Substring(7), h.Value);
            await ws.ConnectAsync(new Uri(endpoint), ct).ConfigureAwait(false);
            var c = new Connection(ws, headers != null && headers.TryGetValue("subscribe_message", out var t) ? t : null);
            c.Start();
            return c;
        }

        private sealed class Connection : IMessageConnection
        {
            private readonly ClientWebSocket _ws;
            private readonly string _subscribeTemplate;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private string _topic = "";

            public Connection(ClientWebSocket ws, string subscribeTemplate) { _ws = ws; _subscribeTemplate = subscribeTemplate; }
            public event Action<string, byte[]> Message;
            public event Action<Exception> Closed;

            public void Start() => _ = Receive();

            private async Task Receive()
            {
                var buffer = new byte[64 * 1024];
                var message = new MemoryStream();
                try
                {
                    while (!_stop.IsCancellationRequested && _ws.State == WebSocketState.Open)
                    {
                        var r = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _stop.Token).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        message.Write(buffer, 0, r.Count);
                        if (!r.EndOfMessage) continue;
                        Message?.Invoke(_topic, message.ToArray());
                        message.SetLength(0);
                    }
                    if (!_stop.IsCancellationRequested) Closed?.Invoke(null);
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested) { Closed?.Invoke(ex); }
                catch (OperationCanceledException) { }
            }

            public Task SubscribeAsync(string topic, CancellationToken ct)
            {
                _topic = topic;
                return _subscribeTemplate == null ? Task.CompletedTask : SendAsync(topic, Encoding.UTF8.GetBytes(_subscribeTemplate.Replace("{topic}", topic)), ct);
            }

            public Task SendAsync(string topic, byte[] payload, CancellationToken ct)
                => _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, ct);

            public void Dispose()
            {
                _stop.Cancel();
                try { _ws.Abort(); } catch (Exception) { }
                _ws.Dispose();
            }
        }
    }

    /// <summary>Server-Sent Events (<c>sse:https://…</c> or <c>sse://host/path</c>): each event's name is its topic (<c>message</c> by default); subscribe to a name or <c>*</c>.</summary>
    public sealed class SseTransport : IDataTransport, AroAro.DataCore.Platform.IPlatformRequirements
    {
        /// <summary>A long-lived HttpClient stream; WebGL's browser fetch cannot hold one through this API.</summary>
        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.RawSockets };
        private static readonly HttpClient Client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        public IReadOnlyList<string> Schemes { get; } = new[] { "sse" };

        public Task<IMessageConnection> ConnectAsync(string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            string url = endpoint.StartsWith("sse:http", StringComparison.OrdinalIgnoreCase) ? endpoint.Substring(4) : "https" + endpoint.Substring(3);
            var c = new Connection(url, headers);
            c.Start();
            return Task.FromResult<IMessageConnection>(c);
        }

        internal static IEnumerable<(string Event, string Data)> Parse(TextReader reader)
        {
            string name = null;
            var data = new StringBuilder();
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0)
                {
                    if (data.Length > 0) yield return (name ?? "message", data.ToString().TrimEnd('\n'));
                    name = null; data.Clear();
                    continue;
                }
                if (line.StartsWith(":", StringComparison.Ordinal)) continue;
                int colon = line.IndexOf(':');
                string field = colon < 0 ? line : line.Substring(0, colon);
                string value = colon < 0 ? "" : line.Substring(colon + 1).TrimStart(' ');
                if (field == "event") name = value;
                else if (field == "data") data.Append(value).Append('\n');
            }
        }

        private sealed class Connection : IMessageConnection
        {
            private readonly string _url;
            private readonly IReadOnlyDictionary<string, string> _headers;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly HashSet<string> _topics = new HashSet<string>(StringComparer.Ordinal);
            private Stream _stream;

            public Connection(string url, IReadOnlyDictionary<string, string> headers) { _url = url; _headers = headers; }
            public event Action<string, byte[]> Message;
            public event Action<Exception> Closed;

            public void Start() => _ = Read();

            private async Task Read()
            {
                try
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, _url);
                    req.Headers.Accept.ParseAdd("text/event-stream");
                    foreach (var h in _headers ?? new Dictionary<string, string>())
                        if (h.Key.StartsWith("header:", StringComparison.Ordinal)) req.Headers.TryAddWithoutValidation(h.Key.Substring(7), h.Value);
                    using (var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _stop.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        using (var s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var reader = new StreamReader(s, Encoding.UTF8))
                        {
                            _stream = s;   // disposing it ends a blocked read (Dispose)
                            foreach (var (ev, data) in Parse(reader))
                            {
                                bool wanted;
                                lock (_topics) wanted = _topics.Contains("*") || _topics.Contains(ev);
                                if (wanted) Message?.Invoke(ev, Encoding.UTF8.GetBytes(data));
                            }
                        }
                    }
                    if (!_stop.IsCancellationRequested) Closed?.Invoke(null);
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested) { Closed?.Invoke(ex); }
                catch (OperationCanceledException) { }
            }

            public Task SubscribeAsync(string topic, CancellationToken ct) { lock (_topics) _topics.Add(topic); return Task.CompletedTask; }
            public Task SendAsync(string topic, byte[] payload, CancellationToken ct) => throw new NotSupportedException("SSE is one-way.");
            public void Dispose()
            {
                _stop.Cancel();
                try { _stream?.Dispose(); } catch (Exception) { }
            }
        }
    }
}

namespace AroAro.DataCore
{
    /// <summary>Convenience overloads taking anonymous objects (reflection lives in the runtime assembly, not Core).</summary>
    public static class WorkspaceComputeExtensions
    {
        /// <summary><c>await scenario.ComputeAsync("TrafficSimulation", new { ClosedRoad = "road-001" })</c> (SPEC §22). Property names become snake_case parameters.</summary>
        public static Task<Compute.OperatorResult> ComputeAsync(this Workspaces.Workspace workspace, string operatorName, object parameters)
            => workspace.ComputeAsync(operatorName, Parameters(parameters));

        internal static IReadOnlyDictionary<string, object> Parameters(object o)
        {
            if (o == null) return null;
            if (o is IReadOnlyDictionary<string, object> d) return d;
            return o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .ToDictionary(p => Snake(p.Name), p => p.GetValue(o), StringComparer.Ordinal);
        }

        private static string Snake(string name)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                if (char.IsUpper(name[i]) && i > 0 && !char.IsUpper(name[i - 1])) sb.Append('_');
                sb.Append(char.ToLowerInvariant(name[i]));
            }
            return sb.ToString();
        }
    }
}
