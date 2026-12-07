using System;
using System.Collections.Generic;
using System.IO;
using AroAro.DataCore.Model;
using AroAro.DataCore.LiteDb;
using UnityEngine;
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
        private static DataContextBehaviour _application;
        private static readonly Dictionary<Scene, DataContextBehaviour> Scenes = new Dictionary<Scene, DataContextBehaviour>();

        [SerializeField] private DataContextScope scope = DataContextScope.Scene;
        [SerializeField, Tooltip("Context name (diagnostics, catalogs). Defaults to the GameObject name.")] private string contextName;
        [SerializeField, Tooltip("LiteDB file under Application.persistentDataPath; empty keeps data in memory.")] private string storageFile;

        private DataContext _context;
        private bool _ownsContext = true;
        private bool _registered;

        public DataContextScope Scope { get => scope; set { if (_registered) throw new InvalidOperationException("Set the scope before the component is enabled."); scope = value; } }
        public string StorageFile { get => storageFile; set => storageFile = value; }

        /// <summary>The application-wide context, if one exists.</summary>
        public static DataContextBehaviour ApplicationContext => _application;

        /// <summary>The context component of a scene, if it has one.</summary>
        public static DataContextBehaviour ForScene(Scene scene) => Scenes.TryGetValue(scene, out var b) && b ? b : null;

        /// <summary>The context, created on first use.</summary>
        public DataContext Context
        {
            get
            {
                if (_context == null || _context.IsDisposed)
                {
                    var options = new DataContextOptions { Name = string.IsNullOrEmpty(contextName) ? gameObject.name : contextName };
                    if (!string.IsNullOrEmpty(storageFile))
                        options.Storage = new LiteDbStorageProvider(Path.Combine(UnityEngine.Application.persistentDataPath, storageFile));
                    _context = DataContext.Create(options);
                    _context.UseRuntimeConnectivity();   // Arrow files, WebSocket, SSE and MQTT transports
                    _context.UseBrowserWebSockets();     // WebGL players: WebSocket and MQTT over the browser's WebSocket
                    _ownsContext = true;
                    UnityBindingAdapters.Register(_context);
                }
                return _context;
            }
        }

        /// <summary>Uses a context created elsewhere (manual lifetime: this component will not dispose it).</summary>
        public void Use(DataContext context)
        {
            if (_ownsContext && _context != null && _context != context) _context.Dispose();
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _ownsContext = false;
            UnityBindingAdapters.Register(_context);
        }

        private void Awake() => Register();
        private void OnEnable() => Register();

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
            if (_ownsContext) _context?.Dispose();
            _context = null;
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

        protected DataContext RequireContext()
            => Context ?? throw new InvalidOperationException($"{GetType().Name} on '{name}' found no DataContext. Add a DataContextBehaviour or call UseContext.");
    }
}
