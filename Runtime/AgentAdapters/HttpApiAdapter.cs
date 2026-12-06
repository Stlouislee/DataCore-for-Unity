using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Agent
{
    /// <summary>
    /// HTTP API adapter (SPEC §15.3): <c>GET /tools</c> lists tool schemas, <c>POST /tools/{name}</c>
    /// with a JSON arguments body runs one, <c>GET /health</c>. <see cref="Handle"/> is transport
    /// free; <see cref="HttpApiHost"/> serves it with <see cref="HttpListener"/> where available.
    /// </summary>
    public sealed class HttpApiAdapter
    {
        private readonly AgentToolbox _toolbox;

        public HttpApiAdapter(AgentToolbox toolbox, string bearerToken = null)
        {
            _toolbox = toolbox ?? throw new ArgumentNullException(nameof(toolbox));
            BearerToken = bearerToken;
        }

        /// <summary>When set, every request must send <c>Authorization: Bearer &lt;token&gt;</c>.</summary>
        public string BearerToken { get; }

        public (int Status, string Body) Handle(string method, string path, string body, string authorization = null)
        {
            if (BearerToken != null && authorization != "Bearer " + BearerToken)
                return (401, Error("unauthorized", "Missing or wrong bearer token."));
            path = (path ?? "/").Split('?')[0].TrimEnd('/');
            if (path == "") path = "/";
            if (method == "GET" && path == "/health") return (200, "{\"ok\":true}");
            if (method == "GET" && path == "/tools") return (200, _toolbox.ToolSchemas().ToJson());
            if (path.StartsWith("/tools/", StringComparison.Ordinal))
            {
                if (method != "POST") return (405, Error("method_not_allowed", "Use POST to run a tool."));
                string name = Uri.UnescapeDataString(path.Substring("/tools/".Length));
                string reply = _toolbox.InvokeJson(name, body);
                var parsed = JsonNode.Parse(reply);
                if (parsed["ok"].AsBoolean()) return (200, reply);
                string code = parsed["error"]["code"].AsString();
                int status = code == "unknown_tool" || code == "not_found" ? 404 : code == "not_permitted" ? 403 : 400;
                return (status, reply);
            }
            return (404, Error("not_found", $"No route {method} {path}."));
        }

        private static string Error(string code, string message)
            => JsonNode.Object().Set("ok", false).Set("error", JsonNode.Object().Set("code", code).Set("message", message)).ToJson();
    }

    /// <summary>Serves an <see cref="HttpApiAdapter"/> on a local <see cref="HttpListener"/> (desktop and editor; not WebGL).</summary>
    public sealed class HttpApiHost : IDisposable
    {
        private readonly HttpApiAdapter _adapter;
        private readonly HttpListener _listener = new HttpListener();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        /// <param name="prefix">Listener prefix; loopback only by default.</param>
        public HttpApiHost(HttpApiAdapter adapter, string prefix = "http://127.0.0.1:8765/")
        {
            _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
            _listener.Prefixes.Add(prefix);
            Prefix = prefix;
        }

        public string Prefix { get; }

        public void Start()
        {
            _listener.Start();
            Task.Run(Loop);
        }

        private async Task Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext c;
                try { c = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening) { return; }
                try
                {
                    string body;
                    using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync().ConfigureAwait(false);
                    var (status, reply) = _adapter.Handle(c.Request.HttpMethod, c.Request.Url.AbsolutePath, body, c.Request.Headers["Authorization"]);
                    var bytes = Encoding.UTF8.GetBytes(reply);
                    c.Response.StatusCode = status;
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.ContentLength64 = bytes.Length;
                    await c.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                }
                catch (Exception ex) { DataCoreLog.Exception(ex); try { c.Response.StatusCode = 500; } catch { } }
                finally { try { c.Response.Close(); } catch { } }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch (ObjectDisposedException) { }
        }
    }
}
