using AroAro.DataCore.Events;
using AroAro.DataCore.Platform;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Connects the engine-independent Core to Unity: console logging, the persistent data path,
    /// focus/quit notifications, exception policy and the main-thread dispatcher.
    /// </summary>
    /// <remarks>
    /// Host services are installed both when the editor loads scripts (edit mode, editor windows,
    /// EditMode tests) and when the player starts; the main thread is captured only at runtime,
    /// where a player loop exists to pump posted callbacks.
    /// Code that creates stores in its own <c>SubsystemRegistration</c> callback may run before
    /// this one; call <see cref="InstallHost"/> first in that case.
    /// </remarks>
    public static class UnityHostBootstrap
    {
        private static bool _hostInstalled;
        private static ICredentialStore _credentials;

        /// <summary>
        /// The credential store installed platforms get (default: one in memory, kept across <see cref="InstallHost"/>
        /// calls). The editor sets <c>EditorCredentialStore</c>; apps may set a keychain-backed one, then call <see cref="InstallHost"/>.
        /// A store set here is the app's own: the editor's Play mode hook uses it as it is and never replaces it.
        /// </summary>
        public static ICredentialStore Credentials
        {
            get => _credentials ??= new AroAro.DataCore.Model.InMemoryCredentialStore();
            set
            {
                _credentials = value;
                AppCredentials = value != null;
                AppCredentialsSetWhilePlaying = value != null && Application.isPlaying;
            }
        }

        /// <summary>True when the current store was set through <see cref="Credentials"/> (not the default, not the editor's).</summary>
        internal static bool AppCredentials { get; private set; }

        /// <summary>True when the app's store was set while playing (in the editor: it belongs to that Play mode session).</summary>
        internal static bool AppCredentialsSetWhilePlaying { get; set; }

        /// <summary>The editor installs its own stores here, so they are not taken for the app's.</summary>
        internal static void SetEditorCredentials(ICredentialStore store)
        {
            _credentials = store;
            AppCredentials = AppCredentialsSetWhilePlaying = false;
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void InstallInEditor() => InstallHost();
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void InstallAtRuntime()
        {
            ResetSession();
#if UNITY_WEBGL && !UNITY_EDITOR
            DataCoreScheduler.UseInline();
#endif
            InsertFramePump();
            DataCoreMainThread.Capture();
        }

        /// <summary>
        /// Starts a session with no named mounts: a new platform over a new mount table, and no
        /// <see cref="ShippedContent.Current"/>. Runs when the player (or Play mode) starts and, in the editor, when
        /// Play mode ends, so mounts never leak from one session into the next (with or without a domain reload).
        /// Platforms and contexts made earlier keep their own mount table.
        /// </summary>
        internal static void ResetSession()
        {
            ShippedContent.ResetSession();
            InstallHost(keepMounts: false);
        }

        /// <summary>
        /// Routes Core logging, paths and lifecycle events to Unity. Idempotent. Installs a new platform with the
        /// current <see cref="Credentials"/>; its file system shares the named mounts of the platform it replaces
        /// (<c>shipped:</c> from <see cref="ShippedContent.MountAsync"/>, app mounts), so contexts created before
        /// and after read the same mounts.
        /// </summary>
        /// <remarks>
        /// The mounts adopted are those of whatever <c>MountedFileSystem</c> <see cref="DataPlatform.Current"/> has,
        /// including one a test or another host installed. For a platform with no named mounts, set
        /// <c>DataPlatform.Current = UnityHostBootstrap.CreatePlatform()</c> instead. Each player start and, in the
        /// editor, each Play mode start and end begins with no mounts.
        /// </remarks>
        public static void InstallHost() => InstallHost(keepMounts: true);

        private static void InstallHost(bool keepMounts)
        {
            DataCoreLog.SetSink(Write, Debug.LogException);
            DataCoreHost.PersistentDataPath = Application.persistentDataPath;
            DataCoreMainThread.RethrowUnhandled = false;
            DataPlatform.Current = CreatePlatform(keepMounts ? DataPlatform.Current.FileSystem as MountedFileSystem : null);
            if (_hostInstalled) return;
            _hostInstalled = true;
            Application.focusChanged += OnFocusChanged;
            Application.quitting += DataCoreHost.NotifyQuitting;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.quitting += DataCoreHost.NotifyQuitting;
#endif
        }

        private struct DataCoreFramePump { }

        /// <summary>
        /// Once per frame: pumped timers (platforms without threads) and main-thread DataCore work
        /// within the frame budget (<see cref="AroAro.DataCore.Reactive.DataCoreFrameLoop.Budget"/>).
        /// </summary>
        private static void InsertFramePump()
        {
            var loop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != typeof(UnityEngine.PlayerLoop.Update)) continue;
                var update = loop.subSystemList[i];
                var systems = new System.Collections.Generic.List<UnityEngine.LowLevel.PlayerLoopSystem>(update.subSystemList ?? new UnityEngine.LowLevel.PlayerLoopSystem[0]);
                if (systems.Exists(s => s.type == typeof(DataCoreFramePump))) return;
                systems.Add(new UnityEngine.LowLevel.PlayerLoopSystem
                {
                    type = typeof(DataCoreFramePump),
                    updateDelegate = () =>
                    {
                        if (!DataCoreScheduler.UsesBackgroundThreads) DataCoreScheduler.PumpTimers();
                        AroAro.DataCore.Reactive.DataCoreFrameLoop.Pump();
                    }
                });
                update.subSystemList = systems.ToArray();
                loop.subSystemList[i] = update;
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(loop);
                return;
            }
        }

        /// <summary>The Unity platform's capabilities and services (SPEC §17.1), with no named mounts yet.</summary>
        public static IDataPlatform CreatePlatform() => CreatePlatform(null);

        /// <param name="keepMountsOf">A file system whose named mounts the new one shares, or <c>null</c> for none.</param>
        internal static IDataPlatform CreatePlatform(MountedFileSystem keepMountsOf)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            const string name = "webgl"; const bool threads = false, files = false, sockets = false;
#elif UNITY_ANDROID && !UNITY_EDITOR
            const string name = "android"; const bool threads = true, files = true, sockets = true;
#elif (UNITY_IOS || UNITY_TVOS || UNITY_VISIONOS) && !UNITY_EDITOR
            const string name = "ios"; const bool threads = true, files = true, sockets = true;
#else
            const string name = "desktop"; const bool threads = true, files = true, sockets = true;
#endif
            var caps = new PlatformCapabilities(name, threads, files, sockets, http: true, gpuCompute: SystemInfo.supportsComputeShaders);
            // HTTP everywhere through UnityWebRequest (the browser's rules in WebGL); secrets in Credentials (memory unless replaced).
            // Files through mounts (DX K1): plain paths and persistent:/ go to persistentDataPath; ShippedContent.MountAsync
            // adds shipped:/. WebGL has no persistent mount, so file features there still report capability_not_supported.
            var persistent = files ? new ManagedFileSystem(Application.persistentDataPath) : null;
            var mounts = keepMountsOf != null ? keepMountsOf.WithDefault(persistent) : new MountedFileSystem(persistent);
            return new DataPlatform(caps, fileSystem: mounts,
                network: new UnityWebRequestTransport(), credentials: Credentials);
        }

        private static void OnFocusChanged(bool hasFocus)
        {
            if (!hasFocus) DataCoreHost.NotifySuspending();
        }

        private static void Write(LogLevel level, string message)
        {
            switch (level)
            {
                case LogLevel.Error: Debug.LogError(message); break;
                case LogLevel.Warning: Debug.LogWarning(message); break;
                default: Debug.Log(message); break;
            }
        }
    }
}
