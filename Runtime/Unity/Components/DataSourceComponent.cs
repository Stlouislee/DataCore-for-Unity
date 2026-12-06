using System;
using System.Collections.Generic;
using AroAro.DataCore.Connectivity;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Registers an external source from the scene (SPEC §14.3 <c>DataSourceComponent</c>, §6): a
    /// connector type (<c>file</c>, <c>http</c>, <c>gateway</c>, <c>messages</c> …), its properties,
    /// and the access mode. Secrets go in the platform credential store, referenced by key.
    /// </summary>
    [AddComponentMenu("DataCore/Data Source")]
    public sealed class DataSourceComponent : DataCoreBehaviour
    {
        [Serializable] public sealed class Property { public string key; public string value; }
        [Serializable] public sealed class StatusEvent : UnityEvent<string> { }

        [SerializeField] private string sourceName;
        [SerializeField, Tooltip("Connector type registered in the context: file, http, gateway, messages …")] private string connector = "file";
        [SerializeField] private SourceMode mode = SourceMode.Reference;
        [SerializeField, Tooltip("Dataset at the source (file name, endpoint path, table, topic).")] private string dataset;
        [SerializeField, Tooltip("Key fields of the local dataset (refresh and live modes).")] private string[] key = Array.Empty<string>();
        [SerializeField] private ImportConflict ifExists = ImportConflict.Replace;
        [SerializeField, Min(0.05f)] private float refreshSeconds = 60;
        [SerializeField, Tooltip("Credential key in the platform credential store (never the secret itself).")] private string credentialKey;
        [SerializeField] private List<Property> properties = new List<Property>();

        public UnityEvent onUpdated = new UnityEvent();
        public StatusEvent onStatus = new StatusEvent();

        public DataSource Source { get; private set; }
        public string SourceName => string.IsNullOrEmpty(sourceName) ? name : sourceName;

        public void Configure(string connectorType, SourceMode accessMode, string remoteDataset, IDictionary<string, string> props = null)
        {
            connector = connectorType; mode = accessMode; dataset = remoteDataset;
            properties = new List<Property>();
            foreach (var kv in props ?? new Dictionary<string, string>()) properties.Add(new Property { key = kv.Key, value = kv.Value });
        }

        private async void OnEnable()
        {
            var ctx = Context;
            if (ctx == null || Source != null) return;
            var conn = new ConnectionOptions { CredentialKey = string.IsNullOrEmpty(credentialKey) ? null : credentialKey };
            foreach (var p in properties) conn[p.key] = p.value;
            var options = new SourceOptions
            {
                Mode = mode, Dataset = string.IsNullOrEmpty(dataset) ? null : dataset, Key = key.Length > 0 ? key : null, IfExists = ifExists,
                RefreshInterval = TimeSpan.FromSeconds(refreshSeconds), Connection = conn
            };
            try
            {
                Source = await ctx.Sources.RegisterAsync(SourceName, ctx.Connectors.Create(connector), options);
                if (!this || !isActiveAndEnabled) { ctx.Sources.Remove(SourceName); Source = null; return; }   // disabled while connecting
                Source.Updated += _ => Reactive.DataCoreFrameLoop.Post(() => { if (this) onUpdated.Invoke(); });
                Source.StatusChanged += s => Reactive.DataCoreFrameLoop.Post(() => { if (this) onStatus.Invoke(s.State.ToString()); });
                onStatus.Invoke(Source.Status.State.ToString());
                onUpdated.Invoke();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[DataCore] Source '{SourceName}' could not be registered: {ex.Message}", this);
                onStatus.Invoke("Failed: " + ex.Message);
            }
        }

        private void OnDisable()
        {
            if (Source == null) return;
            Context?.Sources.Remove(SourceName);
            Source = null;
        }

        /// <summary>Reads the source again (refresh and import modes).</summary>
        public async void Refresh()
        {
            if (Source != null) await Source.RefreshAsync(ifExists);
        }
    }
}
