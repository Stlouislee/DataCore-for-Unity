using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Provenance
{
    public enum ArtifactKind
    {
        /// <summary>A reference to a dataset version (a materialized result).</summary>
        Dataset,
        /// <summary>An exported result (CSV, JSON, …).</summary>
        Export,
        /// <summary>Any file (images, documents).</summary>
        File,
        /// <summary>A trained model or other computed object.</summary>
        Model,
        /// <summary>A report.</summary>
        Report
    }

    /// <summary>A computed outcome kept for later (SPEC §4 DataArtifact): content or a dataset reference, with lineage.</summary>
    public sealed class DataArtifact
    {
        internal DataArtifact(string name, ArtifactKind kind, string mediaType, byte[] content, string dataset, long? datasetVersion,
            string description, string lineageId, IReadOnlyDictionary<string, string> metadata, DateTimeOffset created)
        {
            Name = name; Kind = kind; MediaType = mediaType; Content = content; Dataset = dataset; DatasetVersion = datasetVersion;
            Description = description; LineageId = lineageId; Metadata = metadata ?? new Dictionary<string, string>(); Created = created;
        }

        public string Name { get; }
        public ArtifactKind Kind { get; }
        public string MediaType { get; }

        /// <summary>The bytes (null for dataset artifacts).</summary>
        public byte[] Content { get; }
        public string Text => Content == null ? null : Encoding.UTF8.GetString(Content);
        public string Dataset { get; }
        public long? DatasetVersion { get; }
        public string Description { get; }

        /// <summary>The lineage record of how it was produced, if known.</summary>
        public string LineageId { get; }
        public IReadOnlyDictionary<string, string> Metadata { get; }
        public DateTimeOffset Created { get; }
    }

    /// <summary>
    /// The artifact store of a context (SPEC §12 Artifact Store): logically separate from datasets
    /// (Dataset Store) and the catalog (Metadata Store); saved with the DataProject.
    /// </summary>
    public sealed class ArtifactStore
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, DataArtifact> _items = new Dictionary<string, DataArtifact>(StringComparer.Ordinal);

        internal ArtifactStore(DataContext context) { _context = context; }

        public IReadOnlyList<DataArtifact> All { get { lock (_items) return _items.Values.OrderBy(a => a.Name, StringComparer.Ordinal).ToList(); } }
        public bool TryGet(string name, out DataArtifact a) { lock (_items) return _items.TryGetValue(name ?? "", out a); }
        public DataArtifact this[string name] => TryGet(name, out var a) ? a : throw new ResourceNotFoundException("artifact", name);

        public DataArtifact SaveText(string name, string text, string mediaType = "text/plain", ArtifactKind kind = ArtifactKind.Export,
            string description = null, string lineageId = null, IReadOnlyDictionary<string, string> metadata = null)
            => Save(new DataArtifact(name, kind, mediaType, Encoding.UTF8.GetBytes(text ?? ""), null, null, description, lineageId, metadata, DateTimeOffset.UtcNow));

        public DataArtifact SaveBytes(string name, byte[] content, string mediaType = "application/octet-stream", ArtifactKind kind = ArtifactKind.File,
            string description = null, string lineageId = null, IReadOnlyDictionary<string, string> metadata = null)
            => Save(new DataArtifact(name, kind, mediaType, (byte[])(content ?? throw new ArgumentNullException(nameof(content))).Clone(), null, null, description, lineageId, metadata, DateTimeOffset.UtcNow));

        /// <summary>Records a dataset (at its current version) as an artifact, linked to the lineage that produced it.</summary>
        public DataArtifact SaveDataset(string name, string dataset, string description = null)
        {
            var d = _context.Datasets[dataset];
            return Save(new DataArtifact(name, ArtifactKind.Dataset, "application/x-datacore-dataset", null, d.Name, d.Version, description,
                _context.Lineage.Latest(d.Name)?.Id, null, DateTimeOffset.UtcNow));
        }

        internal DataArtifact Save(DataArtifact a)
        {
            if (string.IsNullOrEmpty(a.Name)) throw new ArgumentException("An artifact needs a name.");
            lock (_items) _items[a.Name] = a;
            _context.Catalog.Register(new CatalogEntry(ResourceKinds.Artifact, "artifact:" + a.Name, a.Name, a, a.Description,
                new[] { a.Kind.ToString().ToLowerInvariant() }, new Dictionary<string, string> { ["media_type"] = a.MediaType }));
            return a;
        }

        public bool Delete(string name)
        {
            lock (_items) if (!_items.Remove(name ?? "")) return false;
            _context.Catalog.Unregister(ResourceKinds.Artifact, "artifact:" + name);
            return true;
        }
    }
}
