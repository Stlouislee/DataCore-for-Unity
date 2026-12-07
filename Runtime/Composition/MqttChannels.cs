using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// Byte channels for MQTT in the runtime assembly: TCP, TLS over TCP, and WebSocket
    /// (<c>ClientWebSocket</c>, subprotocol <c>mqtt</c>). Not for WebGL, which has no sockets:
    /// there the Unity integration supplies a browser WebSocket channel.
    /// Properties: <c>tls_server_name</c> (certificate name when it differs from the host),
    /// <c>tls_allow_untrusted</c> (<c>true</c> accepts any certificate — tests only).
    /// </summary>
    public static class MqttChannels
    {
        /// <summary>The MQTT transport for <c>mqtt</c>, <c>mqtts</c>, <c>mqtt+ws</c>, <c>mqtt+wss</c> over sockets.</summary>
        public static MqttTransport CreateTransport(IDataPlatform platform)
            => new MqttTransport(platform, (ep, props, ct) => OpenAsync(platform, ep, props, ct), requires: new[] { PlatformRequirement.RawSockets });

        public static Task<IByteChannel> OpenAsync(IDataPlatform platform, MqttEndpoint endpoint, IReadOnlyDictionary<string, string> properties, CancellationToken ct)
        {
            if (platform != null && !platform.Capabilities.RawSockets && platform.Capabilities.Platform == "webgl")
                throw new CapabilityNotSupportedException("raw-sockets", "MQTT over TCP needs sockets; in WebGL use mqtt+wss:// (the browser WebSocket transport).");
            return endpoint.WebSocket ? OpenWebSocketAsync(endpoint, properties, ct) : OpenTcpAsync(endpoint, properties, ct);
        }

        private static string Get(IReadOnlyDictionary<string, string> p, string k) => p != null && p.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : null;

        public static async Task<IByteChannel> OpenTcpAsync(MqttEndpoint endpoint, IReadOnlyDictionary<string, string> properties, CancellationToken ct)
        {
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                using (ct.Register(() => tcp.Dispose()))
                    await tcp.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Stream stream = tcp.GetStream();
                if (endpoint.Tls)
                {
                    bool any = Get(properties, "tls_allow_untrusted") == "true";
                    if (any) DataCoreLog.Warning($"MQTT: tls_allow_untrusted=true for {endpoint.Host}:{endpoint.Port}: the server certificate is not checked. Use this for tests only.");
                    var ssl = new SslStream(stream, false, (s, cert, chain, errors) => any || errors == SslPolicyErrors.None);
                    using (ct.Register(() => ssl.Dispose()))
                        await ssl.AuthenticateAsClientAsync(Get(properties, "tls_server_name") ?? endpoint.Host, null, System.Security.Authentication.SslProtocols.None, false).ConfigureAwait(false);
                    stream = ssl;
                }
                return new StreamChannel(tcp, stream);
            }
            catch
            {
                tcp.Dispose();
                ct.ThrowIfCancellationRequested();
                throw;
            }
        }

        public static async Task<IByteChannel> OpenWebSocketAsync(MqttEndpoint endpoint, IReadOnlyDictionary<string, string> properties, CancellationToken ct)
        {
            var ws = new ClientWebSocket();
            ws.Options.AddSubProtocol("mqtt");
            if (properties != null)
                foreach (var h in properties)
                    if (h.Key.StartsWith("header:", StringComparison.Ordinal)) ws.Options.SetRequestHeader(h.Key.Substring(7), h.Value);
            try { await ws.ConnectAsync(new Uri(endpoint.WebSocketUrl), ct).ConfigureAwait(false); }
            catch { ws.Dispose(); throw; }
            return new WebSocketChannel(ws);
        }

        private sealed class StreamChannel : IByteChannel
        {
            private readonly TcpClient _tcp;
            private readonly Stream _stream;
            public StreamChannel(TcpClient tcp, Stream stream) { _tcp = tcp; _stream = stream; }

            public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                // Socket reads do not observe the token on every runtime: closing the socket ends them.
                using (ct.Register(Dispose)) return await _stream.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
            }

            public async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                await _stream.WriteAsync(buffer, offset, count, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }

            public void Dispose()
            {
                try { _stream.Dispose(); } catch (Exception) { }
                _tcp.Dispose();
            }
        }

        /// <summary>MQTT over WebSocket: each binary message carries part of the byte stream (MQTT-6.0.0-x).</summary>
        private sealed class WebSocketChannel : IByteChannel
        {
            private readonly ClientWebSocket _ws;
            public WebSocketChannel(ClientWebSocket ws) { _ws = ws; }

            public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                while (true)
                {
                    if (_ws.State != WebSocketState.Open && _ws.State != WebSocketState.CloseSent) return 0;
                    var r = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer, offset, count), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return 0;
                    if (r.MessageType == WebSocketMessageType.Text)
                    {
                        // MQTT over WebSocket is binary only: a text frame means the peer is not speaking MQTT (MQTT-6.0.0-1).
                        try { await _ws.CloseOutputAsync(WebSocketCloseStatus.ProtocolError, "MQTT needs binary frames", CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                        throw new MqttProtocolException("a text WebSocket frame was received; MQTT over WebSocket uses binary frames only (MQTT-6.0.0-1).");
                    }
                    if (r.Count > 0) return r.Count;
                }
            }

            public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
                => _ws.SendAsync(new ArraySegment<byte>(buffer, offset, count), WebSocketMessageType.Binary, true, ct);

            public void Dispose()
            {
                try { _ws.Abort(); } catch (Exception) { }
                _ws.Dispose();
            }
        }
    }
}
