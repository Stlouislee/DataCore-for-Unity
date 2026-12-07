using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Runs operators in browser Web Workers (WebGL; SPEC §17.2): JavaScript or WASM operator
    /// implementations registered by name in the worker, with inputs and outputs as Arrow IPC.
    /// The Unity main thread is never blocked: the reply comes back through a callback and completes
    /// the job's task. Cancelling a job terminates its worker. Built in: <c>duckdb.query</c>
    /// (DuckDB-Wasm, see <see cref="UseDuckDb"/> and <see cref="DuckDbExecutionProvider"/>).
    /// </summary>
    /// <remarks>
    /// Register it as a compute provider (<see cref="ArrowWorkerExecutor.WithCompute"/>) and
    /// declare its operators with <see cref="ArrowWorkerExecutor.Declare"/>. The worker sees only
    /// copies of its inputs, so the executor is isolated. Outside a WebGL player it reports
    /// <see cref="CapabilityNotSupportedException"/>.
    /// </remarks>
    public sealed class WebWorkerExecutor : ArrowWorkerExecutor
    {
        private static readonly JsonNode Config = JsonNode.Object();

        public WebWorkerExecutor(string name = "webworker") : base(name, WebWorkerChannel.Instance) { }

        /// <summary>Requests sent to workers and replies received so far (diagnostics).</summary>
        public static int Requests => WebWorkerChannel.Sent;
        public static int Replies => WebWorkerChannel.Received;

        /// <summary>True in a WebGL player, where Web Workers exist.</summary>
        public static bool IsAvailable => WebWorkerChannel.Available;

        /// <summary>
        /// Loads a script in every worker (now and later ones). The script registers operators:
        /// <c>DataCore.register('name', function (inputs, params, ctx) { … return { outputs: { port: arrowIpcBytes } }; })</c>.
        /// Table inputs arrive as <c>Uint8Array</c> Arrow IPC streams; graphs as <c>{ nodes, edges, key }</c>.
        /// </summary>
        public void ImportScript(string url)
        {
            if (string.IsNullOrEmpty(url)) throw new ArgumentException("A script URL is required.", nameof(url));
            WebWorkerChannel.ImportScript(url);
        }

        /// <summary>Runs <paramref name="source"/> in every worker as the body of <c>function (DataCore) { … }</c> (to register operators inline).</summary>
        public void Define(string source)
        {
            if (string.IsNullOrEmpty(source)) throw new ArgumentException("Source is required.", nameof(source));
            WebWorkerChannel.Define(source);
        }

        /// <summary>
        /// Where workers load DuckDB-Wasm from (it is never bundled with the package):
        /// <paramref name="moduleUrl"/> is an ES module of <c>@duckdb/duckdb-wasm</c> (for example
        /// <c>https://cdn.jsdelivr.net/npm/@duckdb/duckdb-wasm@1.32.0/+esm</c>);
        /// <paramref name="bundleBaseUrl"/>, if given, is the folder with its <c>duckdb-*.wasm</c> and
        /// <c>duckdb-browser-*.worker.js</c> files (default: the module's jsDelivr bundles).
        /// </summary>
        public void UseDuckDb(string moduleUrl, string bundleBaseUrl = null)
        {
            if (string.IsNullOrEmpty(moduleUrl)) throw new ArgumentException("A module URL is required.", nameof(moduleUrl));
            var d = JsonNode.Object().Set("module", moduleUrl);
            if (!string.IsNullOrEmpty(bundleBaseUrl))
            {
                string b = bundleBaseUrl.EndsWith("/", StringComparison.Ordinal) ? bundleBaseUrl : bundleBaseUrl + "/";
                d.Set("bundles", JsonNode.Object()
                    .Set("mvp", JsonNode.Object().Set("mainModule", b + "duckdb-mvp.wasm").Set("mainWorker", b + "duckdb-browser-mvp.worker.js"))
                    .Set("eh", JsonNode.Object().Set("mainModule", b + "duckdb-eh.wasm").Set("mainWorker", b + "duckdb-browser-eh.worker.js")));
            }
            lock (Config) Config.Set("duckdb", d);
            WebWorkerChannel.Configure(Config.ToJson());
        }
    }

    /// <summary>The jslib side of <see cref="WebWorkerExecutor"/>: request ids, callbacks and cancellation.</summary>
    internal sealed class WebWorkerChannel : IWorkerChannel
    {
        public static readonly WebWorkerChannel Instance = new WebWorkerChannel();
        private static readonly Dictionary<int, TaskCompletionSource<byte[]>> Pending = new Dictionary<int, TaskCompletionSource<byte[]>>();
        private static bool _initialized;
        internal static int Sent, Received;

        private delegate void DoneCallback(int id, int status, IntPtr data, int length);

#if UNITY_WEBGL && !UNITY_EDITOR
        public static bool Available => true;
        [DllImport("__Internal")] private static extern void DataCoreWorker_Init(DoneCallback callback);
        [DllImport("__Internal")] private static extern void DataCoreWorker_Configure(string json);
        [DllImport("__Internal")] private static extern void DataCoreWorker_ImportScript(string url);
        [DllImport("__Internal")] private static extern void DataCoreWorker_Define(string source);
        [DllImport("__Internal")] private static extern int DataCoreWorker_Send(byte[] data, int length);
        [DllImport("__Internal")] private static extern void DataCoreWorker_Cancel(int id);
        [DllImport("__Internal")] private static extern void DataCoreWorker_Free(IntPtr data);
#else
        public static bool Available => false;
        private static Exception Unavailable() => new CapabilityNotSupportedException("web-worker", "Web Workers exist only in a WebGL player.");
        private static void DataCoreWorker_Init(DoneCallback callback) { }
        private static void DataCoreWorker_Configure(string json) { }
        private static void DataCoreWorker_ImportScript(string url) { }
        private static void DataCoreWorker_Define(string source) { }
        private static int DataCoreWorker_Send(byte[] data, int length) => throw Unavailable();
        private static void DataCoreWorker_Cancel(int id) { }
        private static void DataCoreWorker_Free(IntPtr data) { }
#endif

        private static void Init()
        {
            if (_initialized) return;
            _initialized = true;
            DataCoreWorker_Init(OnDone);
        }

        public static void Configure(string json) { Init(); DataCoreWorker_Configure(json); }
        public static void ImportScript(string url) { Init(); DataCoreWorker_ImportScript(url); }
        public static void Define(string source) { Init(); DataCoreWorker_Define(source); }

        public Task<byte[]> SendAsync(byte[] request, CancellationToken ct)
        {
            Init();
            ct.ThrowIfCancellationRequested();
            var done = new TaskCompletionSource<byte[]>();
            int id = DataCoreWorker_Send(request, request.Length);
            Sent++;
            lock (Pending) Pending[id] = done;
            if (ct.CanBeCanceled)
            {
                var reg = ct.Register(() => DataCoreWorker_Cancel(id));
                done.Task.ContinueWith(_ => reg.Dispose(), TaskContinuationOptions.ExecuteSynchronously);
            }
            return done.Task;
        }

        [AOT.MonoPInvokeCallback(typeof(DoneCallback))]
        private static void OnDone(int id, int status, IntPtr data, int length)
        {
            Received++;
            byte[] bytes = new byte[length];
            if (length > 0) Marshal.Copy(data, bytes, 0, length);
            DataCoreWorker_Free(data);
            TaskCompletionSource<byte[]> done;
            lock (Pending) { if (!Pending.TryGetValue(id, out done)) return; Pending.Remove(id); }
            // Complete on the frame loop with no synchronization context: continuations that do not capture a
            // context (ConfigureAwait(false)) then run inline. Completed under Unity's context they would be
            // queued to the thread pool, which a WebGL player does not have, and never run.
            AroAro.DataCore.Reactive.DataCoreFrameLoop.Post(() =>
            {
                var context = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try
                {
                    if (status == 0) done.TrySetResult(bytes);
                    else if (status == 2) done.TrySetCanceled();
                    else done.TrySetException(new WorkerChannelException(System.Text.Encoding.UTF8.GetString(bytes)));
                }
                finally { SynchronizationContext.SetSynchronizationContext(context); }
            });
        }
    }
}
