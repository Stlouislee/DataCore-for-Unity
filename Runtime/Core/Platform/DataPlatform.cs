using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Platform
{
    /// <summary>What the current platform offers (SPEC §17.1).</summary>
    public sealed class PlatformCapabilities
    {
        public PlatformCapabilities(string platform, bool threads, bool fileSystem, bool rawSockets, bool http, bool gpuCompute)
        {
            Platform = platform;
            Threads = threads;
            FileSystem = fileSystem;
            RawSockets = rawSockets;
            Http = http;
            GpuCompute = gpuCompute;
        }

        /// <summary><c>desktop</c>, <c>android</c>, <c>ios</c>, <c>webgl</c>, <c>server</c>, …</summary>
        public string Platform { get; }
        public bool Threads { get; }
        public bool FileSystem { get; }
        public bool RawSockets { get; }
        public bool Http { get; }
        public bool GpuCompute { get; }

        public override string ToString() => $"{Platform} (threads:{Threads}, fs:{FileSystem}, sockets:{RawSockets}, http:{Http}, gpu:{GpuCompute})";
    }

    /// <summary>Runs work off the caller's thread where the platform allows (SPEC §17.1 Scheduler).</summary>
    public interface IDataScheduler
    {
        bool UsesBackgroundThreads { get; }
        Task<T> Run<T>(Func<T> work, CancellationToken ct = default);
        IDataTimer CreateTimer(Action callback);
    }

    /// <summary>File access, so Core never touches <c>System.IO.File</c> directly (SPEC §17.1).</summary>
    public interface IFileSystem
    {
        bool Exists(string path);
        Stream OpenRead(string path);

        /// <summary>Opens for writing, creating directories and replacing existing content.</summary>
        Stream OpenWrite(string path);

        bool Delete(string path);
        IEnumerable<string> List(string directory, string pattern = "*");

        /// <summary>Resolves a relative path against the app's persistent data directory.</summary>
        string Resolve(string path);
    }

    /// <summary>HTTP and streaming transport (SPEC §17.1 Network). Implemented by hosts and connector packages.</summary>
    public interface INetworkTransport
    {
        Task<NetworkResponse> SendAsync(NetworkRequest request, CancellationToken ct = default);
    }

    public sealed class NetworkRequest
    {
        public string Method { get; set; } = "GET";
        public string Url { get; set; }
        public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; set; }
        public TimeSpan? Timeout { get; set; }
    }

    public sealed class NetworkResponse
    {
        public int StatusCode { get; set; }
        public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; set; }
        public bool IsSuccess => StatusCode >= 200 && StatusCode < 300;
    }

    /// <summary>Executes computation on a backend (local, GPU, remote) (SPEC §17.1 Compute).</summary>
    public interface IComputeProvider
    {
        string Name { get; }

        /// <summary>Whether this provider may receive local data (remote providers must say so; see SPEC §17.2).</summary>
        bool IsRemote { get; }
    }

    /// <summary>
    /// A compute provider that runs operators itself (another process, a remote service). Jobs whose
    /// backend is such a provider are sent to it; isolated ones are where untrusted operators must run (SPEC §19).
    /// </summary>
    public interface IOperatorExecutor : IComputeProvider
    {
        /// <summary>True when the operator cannot reach this process's memory (out of process or remote).</summary>
        bool IsIsolated { get; }
        System.Threading.Tasks.Task<AroAro.DataCore.Compute.OperatorResult> ExecuteAsync(string operatorName, IReadOnlyDictionary<string, AroAro.DataCore.Compute.OperatorValue> inputs,
            IReadOnlyDictionary<string, object> parameters, CancellationToken ct);
    }

    /// <summary>Names of platform capabilities a component can require (see <see cref="IPlatformRequirements"/>).</summary>
    public static class PlatformRequirement
    {
        public const string Threads = "threads";
        public const string FileSystem = "file-system";
        public const string RawSockets = "raw-sockets";
        public const string Http = "http";
        public const string Gpu = "gpu";

        public static bool Met(PlatformCapabilities c, string requirement)
        {
            switch (requirement)
            {
                case Threads: return c.Threads;
                case FileSystem: return c.FileSystem;
                case RawSockets: return c.RawSockets;
                case Http: return c.Http;
                case Gpu: return c.GpuCompute;
                default: return true;
            }
        }
    }

    /// <summary>
    /// What a connector, transport, storage or compute provider needs from the platform (SPEC §17:
    /// 不支持的能力有明确诊断). Third-party components implement it to be checked like built-ins.
    /// </summary>
    public interface IPlatformRequirements
    {
        /// <summary><see cref="PlatformRequirement"/> names.</summary>
        IReadOnlyList<string> Requires { get; }
    }

    /// <summary>Stores connection secrets (SPEC §17.1 Credentials, §19).</summary>
    public interface ICredentialStore
    {
        bool TryGet(string key, out string secret);
        void Set(string key, string secret);
        bool Remove(string key);
    }

    /// <summary>
    /// Platform services Core relies on (SPEC §17.1): capabilities, scheduling, file system,
    /// network, compute and credentials. Missing services are reported, never faked.
    /// </summary>
    public interface IDataPlatform
    {
        PlatformCapabilities Capabilities { get; }
        IDataScheduler Scheduler { get; }

        /// <summary>File system, or <c>null</c> where there is none (then file features report CapabilityNotSupported).</summary>
        IFileSystem FileSystem { get; }

        /// <summary>Network transport, or <c>null</c> if none is installed.</summary>
        INetworkTransport Network { get; }

        IReadOnlyList<IComputeProvider> Compute { get; }

        /// <summary>Secret storage, or <c>null</c> if none is installed.</summary>
        ICredentialStore Credentials { get; }
    }

    /// <summary>The scheduler backed by <see cref="DataCoreScheduler"/>.</summary>
    public sealed class DefaultScheduler : IDataScheduler
    {
        public static readonly DefaultScheduler Instance = new DefaultScheduler();
        public bool UsesBackgroundThreads => DataCoreScheduler.UsesBackgroundThreads;
        public Task<T> Run<T>(Func<T> work, CancellationToken ct = default) => DataCoreScheduler.Run(work, ct);
        public IDataTimer CreateTimer(Action callback) => DataCoreScheduler.CreateTimer(callback);
    }

    /// <summary>
    /// A platform assembled from parts. Hosts (the Unity integration, a server) build one and set
    /// <see cref="DataPlatform.Current"/>; the default has a scheduler and nothing else.
    /// </summary>
    public sealed class DataPlatform : IDataPlatform
    {
        private static volatile IDataPlatform _current = new DataPlatform();

        /// <summary>Platform used by contexts that do not name one.</summary>
        public static IDataPlatform Current
        {
            get => _current;
            set => _current = value ?? throw new ArgumentNullException(nameof(value));
        }

        public DataPlatform(PlatformCapabilities capabilities = null, IDataScheduler scheduler = null, IFileSystem fileSystem = null,
            INetworkTransport network = null, IReadOnlyList<IComputeProvider> compute = null, ICredentialStore credentials = null)
        {
            Scheduler = scheduler ?? DefaultScheduler.Instance;
            FileSystem = fileSystem;
            Network = network;
            Compute = compute ?? Array.Empty<IComputeProvider>();
            Credentials = credentials;
            Capabilities = capabilities ?? new PlatformCapabilities("managed", Scheduler.UsesBackgroundThreads, fileSystem != null, false, network != null, false);
        }

        public PlatformCapabilities Capabilities { get; }
        public IDataScheduler Scheduler { get; }
        public IFileSystem FileSystem { get; }
        public INetworkTransport Network { get; }
        public IReadOnlyList<IComputeProvider> Compute { get; }
        public ICredentialStore Credentials { get; }

        /// <summary>The file system, or a <see cref="CapabilityNotSupportedException"/> explaining its absence.</summary>
        public static IFileSystem RequireFileSystem(IDataPlatform platform)
            => platform.FileSystem ?? throw new CapabilityNotSupportedException("file-system", $"platform '{platform.Capabilities.Platform}' has no file system installed.");

        public static INetworkTransport RequireNetwork(IDataPlatform platform)
            => platform.Network ?? throw new CapabilityNotSupportedException("network", $"platform '{platform.Capabilities.Platform}' has no network transport installed.");
    }
}
