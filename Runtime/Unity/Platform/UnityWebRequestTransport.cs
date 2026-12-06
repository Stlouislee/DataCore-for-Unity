using System;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Events;
using AroAro.DataCore.Platform;
using UnityEngine.Networking;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// HTTP through <see cref="UnityWebRequest"/> (SPEC §17.1 Network) on every Unity platform. In WebGL
    /// requests go through the browser, so its rules apply (CORS, no raw sockets, cookies); reach other
    /// protocols through a gateway (SPEC §17.2). Requests start on the main thread; callers on other
    /// threads are marshalled there.
    /// </summary>
    public sealed class UnityWebRequestTransport : INetworkTransport
    {
        public Task<NetworkResponse> SendAsync(NetworkRequest request, CancellationToken ct = default)
        {
            var tcs = new TaskCompletionSource<NetworkResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Start()
            {
                if (ct.IsCancellationRequested) { tcs.TrySetCanceled(ct); return; }
                var www = new UnityWebRequest(request.Url, request.Method ?? "GET") { downloadHandler = new DownloadHandlerBuffer() };
                if (request.Body != null) www.uploadHandler = new UploadHandlerRaw(request.Body);
                foreach (var h in request.Headers) www.SetRequestHeader(h.Key, h.Value);
                if (request.Timeout.HasValue) www.timeout = Math.Max(1, (int)Math.Ceiling(request.Timeout.Value.TotalSeconds));
                var reg = ct.Register(() => DataCoreMainThread.Post(() => { if (!www.isDone) www.Abort(); }));
                www.SendWebRequest().completed += _ =>
                {
                    reg.Dispose();
                    try
                    {
                        if (ct.IsCancellationRequested) tcs.TrySetCanceled(ct);
                        else if (www.result == UnityWebRequest.Result.ConnectionError)
                            tcs.TrySetException(new System.IO.IOException($"{request.Method} {request.Url}: {www.error}"));
                        else
                        {
                            var r = new NetworkResponse { StatusCode = (int)www.responseCode, Body = www.downloadHandler?.data ?? Array.Empty<byte>() };
                            var headers = www.GetResponseHeaders();
                            if (headers != null) foreach (var h in headers) r.Headers[h.Key] = h.Value;
                            tcs.TrySetResult(r);
                        }
                    }
                    finally { www.Dispose(); }
                };
            }
            if (!DataCoreMainThread.IsCaptured || DataCoreMainThread.IsMainThread) Start();
            else DataCoreMainThread.Post(Start);
            return tcs.Task;
        }
    }
}
