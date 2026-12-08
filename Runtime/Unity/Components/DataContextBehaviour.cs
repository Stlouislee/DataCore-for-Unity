using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>Lifetime of a <see cref="DataContextBehaviour"/>'s context (SPEC §14.1).</summary>
    public enum DataContextScope
    {
        /// <summary>Lives and dies with this component; found by components below it in the hierarchy.</summary>
        Component,
        /// <summary>One per scene; disposed when the scene unloads.</summary>
        Scene,
        /// <summary>One for the application; survives scene loads (DontDestroyOnLoad).</summary>
        Application
    }

    /// <summary>
    /// Owns a <see cref="DataContext"/> for a component, a scene or the application (SPEC §14.3
    /// <c>DataContextBehaviour</c>, §14.1). DataCore components find their context through
    /// <see cref="Resolve"/>: the nearest one up the hierarchy, then the scene's, then the
    /// application's. The context is disposed with the component (SPEC §18 resource release).
    /// Code can also create and manage a <see cref="DataContext"/> itself and hand it to a
    /// component with <see cref="Use"/>.
    /// </summary>
    [DefaultExecutionOrder(-1000)]
    [DisallowMultipleComponent]
    [AddComponentMenu("DataCore/Data Context")]
    public sealed class DataContextBehaviour : MonoBehaviour
    {
        [Serializable] public sealed class ContentFailedEvent : UnityEvent<string> { }

        private static DataContextBehaviour _application;
        private static readonly Dictionary<Scene, DataContextBehaviour> Scenes = new Dictionary<Scene, DataContextBehaviour>();

        [SerializeField] private DataContextScope scope = DataContextScope.Scene;
        [SerializeField, Tooltip("Context name (diagnostics, catalogs). Defaults to the GameObject name.")] private string contextName;
        [SerializeField, Tooltip("Where data is kept. Auto: with a storage file, LiteDB (browser storage in WebGL); without one, memory.")] private DataStorageMode storage = DataStorageMode.Auto;
        [SerializeField, Tooltip("LiteDB file under Application.persistentDataPath (in WebGL: the browser storage folder); empty keeps data in memory unless Storage says otherwise.")] private string storageFile;
        [SerializeField, Tooltip("What the context loads when it starts, in order (definitions run first). This list is a DataContentPlan.")] private List<DataContentEntry> content = new List<DataContentEntry>();
        [SerializeField, Tooltip("How content is seeded into data the context already has. IfMissing (default) never touches existing datasets.")] private SeedPolicy seedPolicy = SeedPolicy.IfMissing;
        [SerializeField, Tooltip("Your label for this content (a date, a build number); recorded with each seed and written to the shipped manifest.")] private string contentVersion;
        [SerializeField, Tooltip("Connect the connections the content brings (they may use the network and credentials). Off: they are registered detached.")] private bool connectSources;

        /// <summary>Raised once the content is loaded (also with no content, at Start). Not raised when loading failed (see <see cref="onContentFailed"/>).</summary>
        public UnityEvent onReady = new UnityEvent();

        /// <summary>Raised with a summary when a step of the content plan failed; the other steps were applied.</summary>
        public ContentFailedEvent onContentFailed = new ContentFailedEvent();

        private DataContext _context;
        private bool _ownsContext = true;
        private bool _registered;
        private DataContentStatus _status;
        private TaskCompletionSource<bool> _readyTcs;
        private Task _ready;
        private CancellationTokenSource _cts;
        private ContentPlanReport _report;
        private readonly List<string> _problems = new List<string>();
        private readonly List<(Component Owner, Action Resume)> _waiting = new List<(Component, Action)>();
        private bool _started, _pendingReady;
        private string _storageNote;
        private static Task<IFileSystem> _mounting;
        internal static Task<IFileSystem> Mounting { get => _mounting; set => _mounting = value; }
        private Task<ContentPlanReport> _run;
        private ContentReload? _queued;
        private TaskCompletionSource<ContentPlanReport> _queuedTcs;

        /// <summary>Statics outlive Play mode when domain reload is off (Enter Play Mode options): start each session clean.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStatics() => _mounting = null;

        public DataContextScope Scope { get => scope; set { if (_registered) throw new InvalidOperationException("Set the scope before the component is enabled."); scope = value; } }
        public string StorageFile { get => storageFile; set => storageFile = value; }

        /// <summary>Where data is kept (takes effect when the context is created).</summary>
        public DataStorageMode Storage { get => storage; set => storage = value; }

        /// <summary>The storage <see cref="Storage"/> resolves to on this platform (<see cref="ResolveStorage"/>).</summary>
        public DataStorageMode EffectiveStorage => ResolveStorage(storage, storageFile, DataPlatform.Current.Capabilities);

        /// <summary>Why the storage differs from the setting (e.g. LiteDB asked for in WebGL), or <c>null</c>.</summary>
        public string StorageNote => _storageNote;

        /// <summary>The content entries (the Content list). Change them before the component wakes up, or call <see cref="ReloadContentAsync"/>.</summary>
        public List<DataContentEntry> Content => content;

        public SeedPolicy SeedPolicy { get => seedPolicy; set => seedPolicy = value; }
        public string ContentVersion { get => contentVersion; set => contentVersion = value; }
        public bool ConnectSources { get => connectSources; set => connectSources = value; }

        /// <summary>
        /// The Content list as a <see cref="DataContentPlan"/> (a new object each time): export it as JSON, run it from code,
        /// validate it. Setting it replaces the list (assets are matched by name; other steps become location entries).
        /// </summary>
        public DataContentPlan Plan
        {
            get => BuildPlan(out _);
            set
            {
                var assets = content.Where(e => e != null && e.asset).Select(e => e.asset).ToList();
                content = value == null ? new List<DataContentEntry>() : value.Steps.Where(s => s != null).Select(s => DataContentEntry.FromStep(s, assets)).ToList();
                seedPolicy = value?.Policy ?? SeedPolicy.IfMissing;
                contentVersion = value?.ContentVersion;
                connectSources = value?.ConnectSources ?? false;
            }
        }

        /// <summary>True when the Content list has entries.</summary>
        public bool HasContent => content != null && content.Any(e => e != null && !e.IsEmpty);

        /// <summary>The content's state: <see cref="DataContentStatus.Loading"/> until the plan has run.</summary>
        public DataContentStatus ContentStatus => _status;

        /// <summary>
        /// Completes when the content has been loaded (or failed: check <see cref="ContentStatus"/> and <see cref="ContentProblems"/>).
        /// Never faults. Completed at once when there is no content. Before the component wakes up, completes when it has.
        /// </summary>
        public Task Ready => _ready ??= (_readyTcs = new TaskCompletionSource<bool>()).Task;

        /// <summary>The last run of the plan (<c>null</c> before it ran or with no content).</summary>
        public ContentPlanReport ContentReport => _report;

        /// <summary>What went wrong in the last run of the plan: failed steps, mounting, the run itself.</summary>
        public IReadOnlyList<string> ContentProblems => _problems;

        /// <summary>The application-wide context, if one exists.</summary>
        public static DataContextBehaviour ApplicationContext => _application;

        /// <summary>The context component of a scene, if it has one.</summary>
        public static DataContextBehaviour ForScene(Scene scene) => Scenes.TryGetValue(scene, out var b) && b ? b : null;

        /// <summary>
        /// The storage a setting gives on a platform: Auto is LiteDB with a storage file, browser storage with one in WebGL,
        /// memory without one; LiteDB in WebGL (where it cannot run) is browser storage.
        /// </summary>
        public static DataStorageMode ResolveStorage(DataStorageMode mode, string storageFile, PlatformCapabilities platform)
        {
            bool web = string.Equals(platform?.Platform, "webgl", StringComparison.OrdinalIgnoreCase);
            switch (mode)
            {
                case DataStorageMode.Auto: return string.IsNullOrWhiteSpace(storageFile) ? DataStorageMode.Memory : web ? DataStorageMode.Browser : DataStorageMode.LiteDb;
                case DataStorageMode.LiteDb: return web ? DataStorageMode.Browser : DataStorageMode.LiteDb;
                default: return mode;
            }
        }

        /// <summary>The context, created on first use.</summary>
        public DataContext Context
        {
            get
            {
                if (_context == null || _context.IsDisposed)
                {
                    var name = string.IsNullOrEmpty(contextName) ? gameObject.name : contextName;
                    var options = new DataContextOptions { Name = name };
                    var effective = EffectiveStorage;
                    _storageNote = storage == DataStorageMode.LiteDb && effective == DataStorageMode.Browser ? "LiteDB does not run in WebGL; browser storage is used." : null;
                    if (_storageNote != null) Debug.LogWarning($"[DataCore] '{name}': {_storageNote}", this);
                    if (effective == DataStorageMode.LiteDb)
                        options.Storage = new LiteDbStorageProvider(Path.Combine(UnityEngine.Application.persistentDataPath, string.IsNullOrWhiteSpace(storageFile) ? Safe(name) + ".db" : storageFile));
                    else if (effective == DataStorageMode.Browser)
                        options.Storage = new BrowserStorageProvider(string.IsNullOrWhiteSpace(storageFile) ? "datacore-" + Safe(name) : Safe(Path.GetFileNameWithoutExtension(storageFile)));
                    _context = DataContext.Create(options);
                    _context.UseRuntimeConnectivity();   // Arrow files, WebSocket, SSE and MQTT transports
                    _context.UseBrowserWebSockets();     // WebGL players: WebSocket and MQTT over the browser's WebSocket
                    _ownsContext = true;
                    UnityBindingAdapters.Register(_context);
                }
                return _context;
            }
        }

        private static string Safe(string name)
        {
            var s = new string((name ?? "").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_').ToArray()).Trim('.');
            return s.Length == 0 ? "datacore" : s;
        }

        /// <summary>Uses a context created elsewhere (manual lifetime: this component will not dispose it).</summary>
        public void Use(DataContext context)
        {
            if (_ownsContext && _context != null && _context != context) _context.Dispose();
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _ownsContext = false;
            UnityBindingAdapters.Register(_context);
        }

        private void Awake()
        {
            Register();
            if (!UnityEngine.Application.isPlaying) return;
            if (_registered) BeginContent();
            else
            {
                // An ignored duplicate (another context owns this scope): it loads nothing and opens no storage.
                if (_ready == null) _ready = Task.CompletedTask;
                _readyTcs?.TrySetResult(false);
            }
        }

        private void OnEnable() => Register();

        private void Start()
        {
            _started = true;
            if (_pendingReady) { _pendingReady = false; RaiseReady(); }
        }

        private void Register()
        {
            if (_registered) return;
            switch (scope)
            {
                case DataContextScope.Application:
                    if (_application && _application != this)
                    {
                        Debug.LogWarning($"[DataCore] An application DataContext already exists on '{_application.name}'; '{name}' is ignored.", this);
                        return;
                    }
                    _application = this;
                    if (UnityEngine.Application.isPlaying) DontDestroyOnLoad(gameObject);
                    break;
                case DataContextScope.Scene:
                    if (ForScene(gameObject.scene) is DataContextBehaviour other && other != this)
                    {
                        Debug.LogWarning($"[DataCore] Scene '{gameObject.scene.name}' already has a DataContext on '{other.name}'; '{name}' is ignored.", this);
                        return;
                    }
                    Scenes[gameObject.scene] = this;
                    break;
            }
            _registered = true;
        }

        private void OnDestroy()
        {
            if (_application == this) _application = null;
            if (scope == DataContextScope.Scene && ForScene(gameObject.scene) == this) Scenes.Remove(gameObject.scene);
            _registered = false;
            if (_cts != null) { try { _cts.Cancel(); } catch (ObjectDisposedException) { } }
            if (_status == DataContentStatus.Loading)
            {
                _problems.Add("cancelled: the component was destroyed while loading content.");
                _status = DataContentStatus.Failed;
                _waiting.Clear();
                _readyTcs?.TrySetResult(false);
                _queuedTcs?.TrySetResult(_report);
                _queuedTcs = null;
                _queued = null;
            }
            var ctx = _ownsContext ? _context : null;
            _context = null;
            if (ctx == null) return;
            if (_run != null && !_run.IsCompleted)
            {
                // A plan may still be writing (seeding works off the main thread): dispose once it has stopped (cancelled
                // above), or after a few seconds at the latest.
                Task.WhenAny(_run, Task.Delay(5000)).ContinueWith(_ => { try { ctx.Dispose(); } catch (Exception ex) { Debug.LogException(ex); } }, TaskScheduler.Default);
            }
            else ctx.Dispose();
        }

        // ── content ──────────────────────────────────────────────

        /// <summary>The plan, and which entry each step came from (for assets the component carries).</summary>
        private DataContentPlan BuildPlan(out Dictionary<ContentStep, DataContentEntry> entries)
        {
            entries = new Dictionary<ContentStep, DataContentEntry>();
            var plan = new DataContentPlan { Policy = seedPolicy, ContentVersion = string.IsNullOrWhiteSpace(contentVersion) ? null : contentVersion, ConnectSources = connectSources };
            foreach (var e in content ?? new List<DataContentEntry>())
            {
                var step = e?.ToStep();
                if (step == null) continue;
                plan.Steps.Add(step);
                entries[step] = e;
            }
            return plan;
        }

        /// <summary>
        /// The plan's content for validation and the build (<see cref="DataContentPlan.ToContentSet"/>): what ships at a location.
        /// Assets the component references ship with the scene and are not listed (StreamingAssets data assets are, with their source).
        /// </summary>
        public ContentSet ToContentSet() => Plan.ToContentSet();

        private void BeginContent()
        {
            if (_status != DataContentStatus.NotLoaded) return;
            if (!HasContent)
            {
                _status = DataContentStatus.Ready;   // no content: as before, the context is created on first use
                Settle();
                return;
            }
            _ = RequestRun(null);
        }

        /// <summary>
        /// Runs the Content list again (Play mode iteration, content updates). By default (<see cref="ContentReload.KeepUserData"/>)
        /// the plan runs with its own policies: content that did not change writes nothing, and the user's data wins
        /// (with <see cref="SeedPolicy.IfMissing"/> nothing that exists is touched; with <see cref="SeedPolicy.UpgradeMerge"/>
        /// new content is merged and the user's edits are kept). <see cref="ContentReload.Replace"/> is destructive: the content
        /// replaces the data it delivers and re-creates datasets the user removed (edits made on the device are lost).
        /// <para>
        /// One run at a time: a reload asked for while the plan runs is queued, and several queued reloads become one
        /// (Replace if any of them asked for it). <see cref="Ready"/>, <see cref="onReady"/> and the returned task complete once
        /// the last run has settled. Views stay attached and update once at the end; components that attach meanwhile wait.
        /// Never throws: problems are in the report and <see cref="ContentProblems"/>.
        /// </para>
        /// </summary>
        public Task<ContentPlanReport> ReloadContentAsync(ContentReload mode = ContentReload.KeepUserData) => RequestRun(mode);

        private Task<ContentPlanReport> RequestRun(ContentReload? mode)
        {
            if (!this || (UnityEngine.Application.isPlaying && !_registered)) return Task.FromResult(_report);
            if (_run != null && !_run.IsCompleted)
            {
                _queued = _queued == ContentReload.Replace || mode == ContentReload.Replace ? ContentReload.Replace : ContentReload.KeepUserData;
                return (_queuedTcs ??= new TaskCompletionSource<ContentPlanReport>()).Task;
            }
            return _run = RunLoopAsync(mode);
        }

        private static ContentPlanRunOptions OptionsFor(ContentReload? mode)
            => mode == ContentReload.Replace ? new ContentPlanRunOptions { Policy = SeedPolicy.Replace, Force = true } : new ContentPlanRunOptions();

        /// <summary>The one run in flight, then the queued rerun (if any), then settle once.</summary>
        private async Task<ContentPlanReport> RunLoopAsync(ContentReload? mode)
        {
            _status = DataContentStatus.Loading;
            if (_ready == null || _ready.IsCompleted) _ready = (_readyTcs = new TaskCompletionSource<bool>()).Task;
            _cts ??= new CancellationTokenSource();
            var ct = _cts.Token;
            var finished = new List<TaskCompletionSource<ContentPlanReport>>();
            ContentPlanReport report;
            while (true)
            {
                report = await RunOnceAsync(OptionsFor(mode), ct);
                if (ct.IsCancellationRequested || !this)
                {
                    foreach (var f in finished) f.TrySetResult(report);
                    return report;
                }
                if (_queued == null) break;
                mode = _queued;
                _queued = null;
                if (_queuedTcs != null) { finished.Add(_queuedTcs); _queuedTcs = null; }
            }
            _status = _problems.Count == 0 && (report == null || report.Succeeded) ? DataContentStatus.Ready : DataContentStatus.Failed;
            if (_status == DataContentStatus.Failed)
                Debug.LogWarning($"[DataCore] '{name}': content loaded with problems:\n- " + string.Join("\n- ", _problems), this);
            Settle();
            foreach (var f in finished) f.TrySetResult(report);
            return report;
        }

        private async Task<ContentPlanReport> RunOnceAsync(ContentPlanRunOptions options, CancellationToken ct)
        {
            _problems.Clear();
            ContentPlanReport report = null;
            try
            {
                report = await RunPlanAsync(Context, options, ct, _problems);
                _report = report;
                _problems.AddRange(report.Problems);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return _report; }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _problems.Add(ex.GetType().Name + ": " + ex.Message);
            }
            return report;
        }

        /// <summary>
        /// Runs this component's plan on any context (the Studio's "Open in Studio", tests, tools), with the assets the component
        /// references. In the editor, content with a project source is read there (before a build placed it); outside Play mode,
        /// <c>shipped:/</c> is read from <c>Assets/StreamingAssets/DataCore</c> without mounting anything. In Play mode and players
        /// shipped content is mounted first when a step needs it (<see cref="ShippedContent.MountAsync"/>). Never throws for bad
        /// content (see the report); only cancellation throws.
        /// </summary>
        public Task<ContentPlanReport> RunPlanAsync(DataContext target, ContentPlanRunOptions options = null, CancellationToken ct = default)
            => RunPlanAsync(target, options, ct, null);

        private async Task<ContentPlanReport> RunPlanAsync(DataContext target, ContentPlanRunOptions options, CancellationToken ct, List<string> problems)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            var plan = BuildPlan(out var entries);
            options ??= new ContentPlanRunOptions();
            bool authoring = UnityEngine.Application.isEditor;
            if (authoring)
            {
                var project = Path.GetDirectoryName(UnityEngine.Application.dataPath);
                options.SourceFileSystem ??= new ManagedFileSystem(project);
                if (!UnityEngine.Application.isPlaying && options.FileSystem == null)
                {
                    var files = new MountedFileSystem(new ManagedFileSystem(project));
                    var shipped = Path.Combine(UnityEngine.Application.streamingAssetsPath, "DataCore");
                    if (Directory.Exists(shipped)) files.Mount(DataLocation.Shipped, new ManagedFileSystem(shipped, confined: true), readOnly: true);
                    options.FileSystem = files;
                }
            }
            var custom = options.Resolve;
            options.Resolve = step => custom?.Invoke(step) ?? (entries.TryGetValue(step, out var e) && e.asset ? ResolveAsset(step, e, target) : null);
            if (options.FileSystem == null && NeedsShipped(plan, entries, authoring))
            {
                var problem = await MountShipped();
                if (problem != null) problems?.Add(problem);
            }
            ct.ThrowIfCancellationRequested();
            return await plan.RunAsync(target, options, ct);
        }

        /// <summary>The source of an entry's asset: a DataAsset, or a TextAsset holding definitions, a pack or a data file.</summary>
        private static ContentSource ResolveAsset(ContentStep step, DataContentEntry e, DataContext ctx)
        {
            switch (e.asset)
            {
                case DataAsset da:
                    return da.ToContentSource(step.Dataset, step.Key, ctx.Platform?.FileSystem);
                case TextAsset ta:
                    var sourceName = ta.name.Replace('/', '_').Replace('\\', '_');
                    switch (step.Kind)
                    {
                        case ContentKinds.Definitions: return ContentSource.Definitions(ta.text, sourceName);
                        case ContentKinds.Pack: return ContentSource.Archive(ta.bytes, sourceName);
                        case ContentKinds.Data:
                            var memory = new InMemoryFileSystem();
                            var file = sourceName + "." + (step.Item.Format ?? DataContentEntry.SniffFormat(ta));
                            using (var o = memory.OpenWrite(file)) { var b = ta.bytes; o.Write(b, 0, b.Length); }
                            return ContentSource.File(memory, file, step.Dataset ?? ta.name, null, step.Key.Count > 0 ? step.Key : null).Named(sourceName);
                        default:
                            throw new NotSupportedException($"TextAsset '{ta.name}' as '{step.Kind}': a TextAsset can hold definitions, a .dcpack (bytes) or a data file.");
                    }
                default:
                    throw new NotSupportedException($"'{e.asset.name}' is a {e.asset.GetType().Name}; content entries take a DataAsset or a TextAsset.");
            }
        }

        /// <summary>Whether a step will be read on shipped: (and shipped content is not mounted yet).</summary>
        private static bool NeedsShipped(DataContentPlan plan, Dictionary<ContentStep, DataContentEntry> entries, bool authoring)
        {
            if (ShippedContent.IsMounted) return false;
            foreach (var s in plan.Steps)
            {
                if (entries.TryGetValue(s, out var e) && e.asset)
                {
                    if (e.asset is DataAsset da && da.Ship == ShipMode.StreamingAssets && !UnityEngine.Application.isEditor) return true;
                    continue;
                }
                if (authoring && !string.IsNullOrEmpty(s.Item?.Source)) continue;
                if (DataLocation.MountOf(s.Location) == DataLocation.Shipped) return true;
            }
            return false;
        }

        /// <summary>The shared mount: started once; started again when an earlier mount is gone (unmounted, or left from another session).</summary>
        internal static Task<IFileSystem> MountTask()
        {
            if (_mounting != null && _mounting.IsCompleted && !ShippedContent.IsMounted) _mounting = null;
            return _mounting ??= ShippedContent.MountAsync();
        }

        /// <summary>Mounts shipped content once for every component; returns the problem, or <c>null</c>.</summary>
        private static async Task<string> MountShipped()
        {
            try { await MountTask(); return null; }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _mounting = null;   // try again next time
                return "shipped content could not be mounted: " + ex.Message;
            }
        }

        /// <summary>Loading ended: resume the components that waited, raise the events, complete <see cref="Ready"/>.</summary>
        private void Settle()
        {
            var waiting = _waiting.ToList();
            _waiting.Clear();
            foreach (var (owner, resume) in waiting)
            {
                if (!owner) continue;
                try { resume(); }
                catch (Exception ex) { Debug.LogException(ex, owner); }
            }
            if (_started) RaiseReady();
            else _pendingReady = true;
            if (_ready == null) _ready = Task.CompletedTask;
            _readyTcs?.TrySetResult(_status == DataContentStatus.Ready);
        }

        private void RaiseReady()
        {
            try
            {
                if (_status == DataContentStatus.Ready) onReady?.Invoke();
                else if (_status == DataContentStatus.Failed) onContentFailed?.Invoke(string.Join("\n", _problems));
            }
            catch (Exception ex) { Debug.LogException(ex, this); }
        }

        /// <summary>True while the content plan runs (components that show data wait, see <see cref="DataCoreBehaviour"/>).</summary>
        public bool IsLoadingContent => _status == DataContentStatus.Loading;

        /// <summary>Runs <paramref name="resume"/> on the main thread once loading ends, if <paramref name="owner"/> still exists.</summary>
        internal void WhenContentSettled(Component owner, Action resume)
        {
            if (_status != DataContentStatus.Loading) { resume(); return; }
            _waiting.Add((owner, resume));
        }

        /// <summary>The context a component should use: nearest up the hierarchy, else its scene's, else the application's; null if none.</summary>
        public static DataContextBehaviour Resolve(Component component)
        {
            if (!component) return _application;
            var nearest = component.GetComponentInParent<DataContextBehaviour>(true);
            if (nearest) return nearest;
            return ForScene(component.gameObject.scene) ?? _application;
        }

        /// <summary>Creates an application-scope context object (convenience for code-first setups).</summary>
        public static DataContextBehaviour CreateApplicationContext(string name = "DataCore")
        {
            if (_application) return _application;
            var go = new GameObject(name);
            go.SetActive(false);
            var b = go.AddComponent<DataContextBehaviour>();
            b.scope = DataContextScope.Application;
            go.SetActive(true);
            return b;
        }
    }

    /// <summary>Base for components that work against a <see cref="DataContext"/>.</summary>
    public abstract class DataCoreBehaviour : MonoBehaviour
    {
        [SerializeField, Tooltip("Context to use; empty: nearest DataContextBehaviour, then the scene's, then the application's.")]
        private DataContextBehaviour contextSource;

        private DataContext _explicit;

        /// <summary>
        /// The context in use, or null if none can be found: an explicit one, else the workspace of the
        /// nearest <see cref="DataWorkspaceComponent"/> above, else the resolved <see cref="DataContextBehaviour"/>'s.
        /// </summary>
        public virtual DataContext Context
        {
            get
            {
                if (_explicit != null && !_explicit.IsDisposed) return _explicit;
                var ws = WorkspaceAbove(this);
                if (ws != null) return ws.WorkspaceContext;
                return BaseContext;
            }
        }

        /// <summary>The context ignoring workspaces (explicit, configured or resolved).</summary>
        protected DataContext BaseContext
        {
            get
            {
                if (_explicit != null && !_explicit.IsDisposed) return _explicit;
                var source = contextSource ? contextSource : DataContextBehaviour.Resolve(this);
                return source ? source.Context : null;
            }
        }

        /// <summary>The nearest workspace component on this object or above, other than <paramref name="self"/>.</summary>
        internal static DataWorkspaceComponent WorkspaceAbove(Component self)
        {
            for (var t = self.transform; t != null; t = t.parent)
                foreach (var w in t.GetComponents<DataWorkspaceComponent>())
                    if (w != self) return w;   // enabled or not: isolation must never fall back to the main data silently
            return null;
        }

        /// <summary>Uses this context instead of looking one up (manual lifetime, tests).</summary>
        public void UseContext(DataContext context)
        {
            _explicit = context;
            if (context != null) UnityBindingAdapters.Register(context);
            OnContextChanged();
        }

        protected virtual void OnContextChanged() { }

        private bool _waitingForContent;

        /// <summary>
        /// The <see cref="DataContextBehaviour"/> this component uses (configured or resolved), or <c>null</c> when it uses an
        /// explicit context (<see cref="UseContext"/>) or none.
        /// </summary>
        protected DataContextBehaviour ContextComponent
            => _explicit != null && !_explicit.IsDisposed ? null : contextSource ? contextSource : DataContextBehaviour.Resolve(this);

        /// <summary>
        /// Components that show data call this before attaching: while the context's content plan is loading it returns true
        /// and runs <paramref name="resume"/> once loading has ended (if this component is still enabled), so they never
        /// show half-loaded content. Returns false (attach now) when there is no plan, it has run, or the context is explicit.
        /// </summary>
        protected bool WaitForContent(Action resume)
        {
            var source = ContextComponent;
            if (!source || !source.IsLoadingContent) return false;
            if (_waitingForContent) return true;
            _waitingForContent = true;
            source.WhenContentSettled(this, () =>
            {
                _waitingForContent = false;
                if (this && isActiveAndEnabled) resume();
            });
            return true;
        }

        protected DataContext RequireContext()
            => Context ?? throw new InvalidOperationException($"{GetType().Name} on '{name}' found no DataContext. Add a DataContextBehaviour or call UseContext.");
    }
}
