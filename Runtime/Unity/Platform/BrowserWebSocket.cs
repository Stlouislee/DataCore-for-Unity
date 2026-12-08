using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// The browser's WebSocket, for WebGL players (no .NET sockets there; DataCoreWebSocket.jslib).
    /// Events arrive on the main thread, the only thread a WebGL player has.
    /// </summary>
    public sealed class BrowserWebSocket : IDisposable
    {
        private static readonly Dictionary<int, BrowserWebSocket> Sockets = new Dictionary<int, BrowserWebSocket>();
        private static bool _initialized;
        private readonly TaskCompletionSource<bool> _opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _id;
        private bool _closed;

        /// <summary>True in a WebGL player, where this class works; elsewhere use the runtime assembly's sockets.</summary>
        public static bool IsAvailable => UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WebGLPlayer;

        private BrowserWebSocket() { }

        /// <summary>A message: its bytes, and whether it was a text frame.</summary>
        public event Action<byte[], bool> MessageReceived;

        /// <summary>The socket closed: null when cleanly, otherwise the reason.</summary>
        public event Action<Exception> Closed;

        public static async Task<BrowserWebSocket> ConnectAsync(string url, string protocol, CancellationToken ct)
        {
            if (!IsAvailable) throw new CapabilityNotSupportedException("browser-websocket", "the browser WebSocket exists only in WebGL players.");
            if (!_initialized)
            {
                DataCore_WsInit(OpenCb, MessageCb, CloseCb);
                _initialized = true;
            }
            var ws = new BrowserWebSocket();
            int id = DataCore_WsOpen(url, protocol);
            if (id == 0) throw new IOException($"The browser refused to open a WebSocket to '{url}'.");
            ws._id = id;
            Sockets[id] = ws;
            using (ct.Register(() => { ws.Dispose(); ws._opened.TrySetCanceled(); }))
                await ws._opened.Task.ConfigureAwait(false);
            return ws;
        }

        public void Send(byte[] data, int offset, int count, bool text)
        {
            if (_closed) throw new IOException("The WebSocket is closed.");
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                if (DataCore_WsSend(_id, handle.AddrOfPinnedObject() + offset, count, text ? 1 : 0) == 0)
                    throw new IOException("The WebSocket is not open.");
            }
            finally { handle.Free(); }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            DataCore_WsClose(_id);
        }

        [AOT.MonoPInvokeCallback(typeof(OpenCallback))]
        private static void OnOpen(int id)
        {
            if (Sockets.TryGetValue(id, out var ws)) ws._opened.TrySetResult(true);
        }

        [AOT.MonoPInvokeCallback(typeof(MessageCallback))]
        private static void OnMessage(int id, IntPtr data, int length, int text)
        {
            if (!Sockets.TryGetValue(id, out var ws)) return;
            var bytes = new byte[length];
            if (length > 0) Marshal.Copy(data, bytes, 0, length);
            try { ws.MessageReceived?.Invoke(bytes, text != 0); }
            catch (Exception ex) { UnityEngine.Debug.LogException(ex); }
        }

        [AOT.MonoPInvokeCallback(typeof(CloseCallback))]
        private static void OnClose(int id, int code, int clean)
        {
            if (!Sockets.TryGetValue(id, out var ws)) return;
            Sockets.Remove(id);
            ws._closed = true;
            var error = clean != 0 && code == 1000 ? null : new IOException($"WebSocket closed (code {code}).");
            if (!ws._opened.Task.IsCompleted) { ws._opened.TrySetException(error ?? new IOException("WebSocket closed before it opened.")); return; }
            try { ws.Closed?.Invoke(error); }
            catch (Exception ex) { UnityEngine.Debug.LogException(ex); }
        }

        private delegate void OpenCallback(int id);
        private delegate void MessageCallback(int id, IntPtr data, int length, int text);
        private delegate void CloseCallback(int id, int code, int clean);

        // Kept in static fields so the delegates handed to JavaScript are never collected.
        private static readonly OpenCallback OpenCb = OnOpen;
        private static readonly MessageCallback MessageCb = OnMessage;
        private static readonly CloseCallback CloseCb = OnClose;

#if UNITY_WEBGL && !UNITY_EDITOR
        // The jslib functions exist only in WebGL players; only called there (IsAvailable).
        [DllImport("__Internal")] private static extern void DataCore_WsInit(OpenCallback onOpen, MessageCallback onMessage, CloseCallback onClose);
        [DllImport("__Internal")] private static extern int DataCore_WsOpen(string url, string protocol);
        [DllImport("__Internal")] private static extern int DataCore_WsSend(int id, IntPtr data, int length, int text);
        [DllImport("__Internal")] private static extern void DataCore_WsClose(int id);
#else
        // Elsewhere an __Internal import is an unresolved symbol when IL2CPP links (Android, iOS): never declare them there.
        private static Exception Unavailable() => new CapabilityNotSupportedException("browser-websocket", "the browser WebSocket exists only in WebGL players.");
        private static void DataCore_WsInit(OpenCallback onOpen, MessageCallback onMessage, CloseCallback onClose) => throw Unavailable();
        private static int DataCore_WsOpen(string url, string protocol) => throw Unavailable();
        private static int DataCore_WsSend(int id, IntPtr data, int length, int text) => throw Unavailable();
        private static void DataCore_WsClose(int id) { }
#endif
    }

    /// <summary>A browser WebSocket's binary messages as a byte stream (MQTT over WebSocket on WebGL).</summary>
    public sealed class BrowserWebSocketChannel : IByteChannel
    {
        private readonly BrowserWebSocket _ws;
        private readonly Queue<byte[]> _chunks = new Queue<byte[]>();
        private byte[] _current;
        private int _pos;
        private bool _ended;
        private Exception _error;
        private TaskCompletionSource<bool> _waiting;

        private BrowserWebSocketChannel(BrowserWebSocket ws)
        {
            _ws = ws;
            ws.MessageReceived += (bytes, text) =>
            {
                if (text)
                {
                    // MQTT over WebSocket is binary only (MQTT-6.0.0-1): close the connection.
                    lock (_chunks) { _ended = true; _error = new MqttProtocolException("a text WebSocket frame was received; MQTT over WebSocket uses binary frames only."); }
                    _ws.Dispose();
                }
                else lock (_chunks) _chunks.Enqueue(bytes);
                Wake();
            };
            ws.Closed += e => { lock (_chunks) _ended = true; Wake(); };
        }

        public static async Task<IByteChannel> OpenAsync(MqttEndpoint endpoint, CancellationToken ct)
            => new BrowserWebSocketChannel(await BrowserWebSocket.ConnectAsync(endpoint.WebSocketUrl, "mqtt", ct).ConfigureAwait(false));

        private void Wake()
        {
            TaskCompletionSource<bool> w;
            lock (_chunks) { w = _waiting; _waiting = null; }
            w?.TrySetResult(true);
        }

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            while (true)
            {
                TaskCompletionSource<bool> wait;
                lock (_chunks)
                {
                    if (_current == null || _pos >= _current.Length)
                    {
                        if (_chunks.Count > 0) { _current = _chunks.Dequeue(); _pos = 0; }
                        else if (_ended) { if (_error != null) throw _error; return 0; }
                    }
                    if (_current != null && _pos < _current.Length)
                    {
                        int n = Math.Min(count, _current.Length - _pos);
                        Buffer.BlockCopy(_current, _pos, buffer, offset, n);
                        _pos += n;
                        return n;
                    }
                    _waiting = wait = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                using (ct.Register(() => wait.TrySetCanceled())) await wait.Task.ConfigureAwait(false);
            }
        }

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            _ws.Send(buffer, offset, count, text: false);
            return Task.CompletedTask;
        }

        public void Dispose() => _ws.Dispose();
    }

    /// <summary>
    /// WebSocket message transport on WebGL (<c>ws://</c>, <c>wss://</c>): the browser counterpart of the
    /// runtime assembly's <c>WebSocketTransport</c>, with the same <c>subscribe_message</c> property.
    /// Browsers do not let pages set WebSocket request headers, so <c>header:</c> properties are refused.
    /// </summary>
    public sealed class BrowserWebSocketTransport : IDataTransport
    {
        public IReadOnlyList<string> Schemes { get; } = new[] { "ws", "wss" };

        public async Task<IMessageConnection> ConnectAsync(string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            if (headers != null)
                foreach (var h in headers)
                    if (h.Key.StartsWith("header:", StringComparison.Ordinal))
                        throw new CapabilityNotSupportedException("websocket-headers", "browsers do not allow WebSocket request headers; pass credentials in the URL query or a subscribe message.");
            var ws = await BrowserWebSocket.ConnectAsync(endpoint, null, ct).ConfigureAwait(false);
            return new Connection(ws, headers != null && headers.TryGetValue("subscribe_message", out var t) ? t : null);
        }

        private sealed class Connection : IMessageConnection
        {
            private readonly BrowserWebSocket _ws;
            private readonly string _subscribeTemplate;
            private string _topic = "";

            public Connection(BrowserWebSocket ws, string subscribeTemplate)
            {
                _ws = ws; _subscribeTemplate = subscribeTemplate;
                ws.MessageReceived += (bytes, text) => Message?.Invoke(_topic, bytes);
                ws.Closed += e => Closed?.Invoke(e);
            }

            public event Action<string, byte[]> Message;
            public event Action<Exception> Closed;

            public Task SubscribeAsync(string topic, CancellationToken ct)
            {
                _topic = topic;
                return _subscribeTemplate == null ? Task.CompletedTask : SendAsync(topic, Encoding.UTF8.GetBytes(_subscribeTemplate.Replace("{topic}", topic)), ct);
            }

            public Task SendAsync(string topic, byte[] payload, CancellationToken ct)
            {
                _ws.Send(payload, 0, payload.Length, text: true);
                return Task.CompletedTask;
            }

            public void Dispose() => _ws.Dispose();
        }
    }

    /// <summary>Registers the browser WebSocket transports on a context (done by <c>DataContextBehaviour</c> in WebGL players).</summary>
    public static class BrowserConnectivity
    {
        /// <summary>
        /// In a WebGL player: <c>ws://</c>/<c>wss://</c> message sources and MQTT over <c>mqtt+ws://</c>/<c>mqtt+wss://</c>
        /// through the browser. Elsewhere it does nothing (the runtime assembly's socket transports serve).
        /// </summary>
        public static DataContext UseBrowserWebSockets(this DataContext context)
        {
            if (!BrowserWebSocket.IsAvailable) return context;
            context.Transports.Register(new BrowserWebSocketTransport());
            context.Transports.Register(new MqttTransport(context.Platform, (ep, props, ct) =>
            {
                if (!ep.WebSocket) throw new CapabilityNotSupportedException("raw-sockets", "MQTT over TCP needs sockets; in WebGL use mqtt+wss://.");
                return BrowserWebSocketChannel.OpenAsync(ep, ct);
            }, new[] { "mqtt+ws", "mqtt+wss", "mqtt", "mqtts" }));
            return context;
        }
    }
}
