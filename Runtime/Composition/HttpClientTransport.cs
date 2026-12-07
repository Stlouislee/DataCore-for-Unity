using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// HTTP through <see cref="HttpClient"/> (SPEC §17.1 Network) for desktop, mobile, XR and servers.
    /// In Unity the host installs a UnityWebRequest transport instead (it also works in WebGL, under
    /// the browser's rules); use this one in plain .NET processes and tools.
    /// </summary>
    public sealed class HttpClientTransport : INetworkTransport, IDisposable
    {
        private readonly HttpClient _client;
        private readonly bool _owns;

        public HttpClientTransport(HttpClient client = null)
        {
            _owns = client == null;
            _client = client ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        }

        public async Task<NetworkResponse> SendAsync(NetworkRequest request, CancellationToken ct = default)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (request.Timeout.HasValue) cts.CancelAfter(request.Timeout.Value);
                using (var msg = new HttpRequestMessage(new HttpMethod(request.Method ?? "GET"), request.Url))
                {
                    if (request.Body != null)
                    {
                        msg.Content = new ByteArrayContent(request.Body);
                        if (request.Headers.TryGetValue("Content-Type", out var ctype)) msg.Content.Headers.TryAddWithoutValidation("Content-Type", ctype);
                    }
                    foreach (var h in request.Headers.Where(h => !string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)))
                        msg.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    try
                    {
                        using (var resp = await _client.SendAsync(msg, cts.Token).ConfigureAwait(false))
                        {
                            var r = new NetworkResponse { StatusCode = (int)resp.StatusCode, Body = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false) };
                            foreach (var h in resp.Headers.Concat(resp.Content.Headers)) r.Headers[h.Key] = string.Join(",", h.Value);
                            return r;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"{request.Method} {request.Url} timed out.");
                    }
                }
            }
        }

        public void Dispose() { if (_owns) _client.Dispose(); }
    }
}
