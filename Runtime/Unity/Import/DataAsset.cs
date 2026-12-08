using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Workspaces;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>How a <see cref="DataAsset"/>'s bytes travel in a build (DX K6, D1).</summary>
    public enum ShipMode
    {
        /// <summary>The bytes are stored in the asset; a build includes them when something references the asset. Readable everywhere, synchronously.</summary>
        Embedded,

        /// <summary>
        /// The file is placed under StreamingAssets (by the build step, <c>DataContentBuild.Prepare</c>) and read through the
        /// <c>shipped:</c> mount (<see cref="ShippedContent.MountAsync"/>). For large files.
        /// </summary>
        StreamingAssets,

        /// <summary>Editor only: nothing ships. Loading in a player fails with a clear message.</summary>
        None
    }

    /// <summary>
    /// A data file in the project (CSV, Parquet, Arrow, GeoJSON …) imported by the DataCore importer (DX K6): its format,
    /// import settings, schema, row count, a preview, issues, and how it ships. A component or script can reference it
    /// and load it at runtime without the editor:
    /// <code>
    /// [SerializeField] DataAsset cities;
    /// async void Start()
    /// {
    ///     if (cities.Ship == ShipMode.StreamingAssets) await ShippedContent.MountAsync();   // once, before reading shipped: files
    ///     var table = (DataTable)cities.LoadInto(context);                                 // a table named after the asset
    /// }
    /// </code>
    /// The values are typed to <see cref="Schema"/> (the importer's schema with its type overrides) and keyed by
    /// <see cref="Key"/>, the same in the editor and every player.
    /// </summary>
    public sealed class DataAsset : ScriptableObject
    {
        /// <summary>Files up to this size ship <see cref="ShipMode.Embedded"/> when the importer's setting is Auto (D1).</summary>
        public const long EmbedLimitBytes = 1L << 20;

        [SerializeField] private string _format;
        [SerializeField] private string _fileName;
        [SerializeField] private string _sourcePath;
        [SerializeField] private string _schemaJson;
        [SerializeField] private string _edgeSchemaJson;
        [SerializeField] private string[] _key = Array.Empty<string>();
        [SerializeField] private ShipMode _ship;
        [SerializeField] private string _shippedPath;
        [SerializeField] private byte[] _bytes = Array.Empty<byte>();
        [SerializeField] private long _rows = -1, _edges = -1, _fileBytes;
        [SerializeField] private string _sha256;
        [SerializeField] private string _encoding = "utf-8";
        [SerializeField] private string _delimiter = "";
        [SerializeField] private bool _hasHeader = true;
        [SerializeField] private string _sheet = "";
        [SerializeField] private string[] _issues = Array.Empty<string>();
        [SerializeField] private string _sampleJson;
        [SerializeField] private bool _shipAutomatic;
        [SerializeField] private long _failedValues;

        [NonSerialized] private Schema _schema, _edgeSchema;
        [NonSerialized] private IReadOnlyList<object[]> _sample;

        /// <summary>The format name (<c>csv</c>, <c>parquet</c> …); <c>null</c> when no format could read the file.</summary>
        public string Format => string.IsNullOrEmpty(_format) ? null : _format;

        /// <summary>The source file's name with its extension (<c>cities.csv</c>).</summary>
        public string FileName => _fileName;

        /// <summary>The source file in the project (<c>Assets/Data/cities.csv</c>), as it was when imported.</summary>
        public string SourcePath => _sourcePath;

        /// <summary>The schema rows are typed to (graphs: the nodes'); <c>null</c> when the file could not be read.</summary>
        public Schema Schema => _schema ??= string.IsNullOrEmpty(_schemaJson) ? null : Schema.Parse(_schemaJson);

        /// <summary>Graphs (GraphML): the edges' schema (<c>source</c>, <c>target</c>, properties).</summary>
        public Schema EdgeSchema => _edgeSchema ??= string.IsNullOrEmpty(_edgeSchemaJson) ? null : Schema.Parse(_edgeSchemaJson);

        public bool IsGraph => !string.IsNullOrEmpty(_edgeSchemaJson);

        /// <summary>The fields that identify a row (the loaded table's primary key); empty for none.</summary>
        public IReadOnlyList<string> Key => _key ?? Array.Empty<string>();

        public ShipMode Ship => _ship;

        /// <summary>True when <see cref="Ship"/> was chosen by the importer's Auto setting (by size), not set explicitly.</summary>
        public bool ShipIsAutomatic => _shipAutomatic;

        /// <summary>
        /// Values that did not convert to their field's type when imported (a type override that does not fit). They load
        /// as null, in the editor and in players alike; <see cref="Issues"/> says which fields.
        /// </summary>
        public long FailedValues => _failedValues;

        /// <summary>Path under the shipped content root (StreamingAssets/DataCore by default), e.g. <c>Data/cities.parquet</c>; empty when the setting is not a valid relative path.</summary>
        public string ShippedPath => _shippedPath;

        /// <summary>Where a player reads the file when <see cref="Ship"/> is StreamingAssets: <c>shipped:/Data/cities.parquet</c>; otherwise <c>null</c>.</summary>
        public string ShippedLocation => _ship == ShipMode.StreamingAssets && !string.IsNullOrEmpty(_shippedPath) ? DataLocation.Format(DataLocation.Shipped, _shippedPath) : null;

        /// <summary>Rows (graphs: nodes) when imported; -1 when unknown.</summary>
        public long Rows => _rows;

        /// <summary>Graphs: edges when imported; -1 otherwise.</summary>
        public long Edges => _edges;

        /// <summary>Size of the source file in bytes.</summary>
        public long FileBytes => _fileBytes;

        /// <summary>Lower-case hex SHA-256 of the source file when imported.</summary>
        public string Sha256 => _sha256;

        /// <summary>True when the bytes are stored in the asset (<see cref="ShipMode.Embedded"/>).</summary>
        public bool HasEmbeddedBytes => _bytes != null && _bytes.Length > 0;

        /// <summary>What the probe reported when importing (unconvertible values, key problems …).</summary>
        public IReadOnlyList<string> Issues => _issues ?? Array.Empty<string>();

        /// <summary>The first rows (up to 50), typed to <see cref="Schema"/>.</summary>
        public IReadOnlyList<object[]> Sample => _sample ??= ParseSample();

        /// <summary>The options to read the file with: encoding, delimiter, header, sheet, and <see cref="Schema"/> (tables) for the types.</summary>
        public FormatOptions Options => new FormatOptions
        {
            Encoding = string.IsNullOrEmpty(_encoding) ? "utf-8" : _encoding,
            Delimiter = DelimiterChar(_delimiter),
            HasHeader = _hasHeader,
            Sheet = string.IsNullOrEmpty(_sheet) ? null : _sheet,
            Schema = IsGraph ? null : Schema
        };

        /// <summary>
        /// Opens the file's bytes. In the editor: the source file in the project (so Play mode always sees the current
        /// data). In a player: the bytes in the asset (Embedded), or the shipped copy at <see cref="ShippedLocation"/>
        /// (StreamingAssets; mount it first with <see cref="ShippedContent.MountAsync"/>).
        /// </summary>
        /// <param name="fileSystem">Where <c>shipped:</c> resolves; default the platform's (<see cref="DataPlatform.Current"/>).</param>
        public Stream OpenRead(IFileSystem fileSystem = null)
        {
            if (Application.isEditor && !string.IsNullOrEmpty(_sourcePath))
            {
                var full = Path.GetFullPath(Path.Combine(Application.dataPath, "..", _sourcePath));
                if (File.Exists(full)) return File.OpenRead(full);
            }
            if (_ship == ShipMode.Embedded && HasEmbeddedBytes) return new MemoryStream(_bytes, writable: false);
            if (_ship == ShipMode.StreamingAssets) return OpenShipped(fileSystem);
            throw new FileNotFoundException(_ship == ShipMode.None
                ? $"DataAsset '{name}' ships as None (editor only); set 'Ship as' to Embedded or StreamingAssets in its import settings."
                : $"DataAsset '{name}' has no readable bytes (source '{_sourcePath}').", _fileName);
        }

        /// <summary>Opens the shipped copy at <see cref="ShippedLocation"/> only (for checking what a build placed).</summary>
        public Stream OpenShipped(IFileSystem fileSystem = null)
        {
            if (ShippedLocation == null) throw new InvalidOperationException($"DataAsset '{name}' does not ship to StreamingAssets (or its shipped path is not valid; see its issues).");
            var fs = fileSystem ?? DataPlatform.Current.FileSystem;
            bool readable = false;
            try { readable = fs != null && fs.Exists(ShippedLocation); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            if (readable) return fs.OpenRead(ShippedLocation);
            throw new FileNotFoundException($"DataAsset '{name}': '{ShippedLocation}' is not readable. Mount shipped content first (await ShippedContent.MountAsync()), "
                + "and make sure the build placed the file (DataContentBuild.Prepare).", ShippedLocation);
        }

        /// <summary>
        /// Reads the file into a new table (a graph for GraphML) of <paramref name="context"/>: typed to <see cref="Schema"/>,
        /// with <see cref="Key"/> as the primary key. Uses the context's formats (Arrow needs <c>UseRuntimeConnectivity</c>).
        /// </summary>
        /// <param name="dataset">The dataset name; default the asset's name.</param>
        public Dataset LoadInto(DataContext context, string dataset = null, ImportConflict ifExists = ImportConflict.Fail, IFileSystem fileSystem = null)
        {
            var ds = LoadInto(context, out var problems, dataset, ifExists, fileSystem);
            if (problems.Count > 0) Debug.LogWarning($"DataAsset '{name}' loaded into '{ds.Name}' with problems: {string.Join("; ", problems)}");
            return ds;
        }

        /// <summary>
        /// As <see cref="LoadInto(DataContext, string, ImportConflict, IFileSystem)"/>, returning the problems instead of
        /// logging them: values that do not convert load as null, rows without a key value or with a repeated key are left
        /// out (the same rules, and so the same counts, as the import's <see cref="Issues"/>).
        /// </summary>
        public Dataset LoadInto(DataContext context, out IReadOnlyList<string> problems, string dataset = null, ImportConflict ifExists = ImportConflict.Fail, IFileSystem fileSystem = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (Format == null) throw new InvalidOperationException($"DataAsset '{name}' could not be read when imported: {string.Join("; ", Issues)}");
            using (var s = OpenRead(fileSystem ?? context.Platform?.FileSystem))
                return DataFiles.Load(context, dataset ?? name, s, _fileName, out problems, Options, Key.Count > 0 ? Key : null, ifExists, Format);
        }

        /// <summary>
        /// The asset as seed content (<see cref="DataSeed.ApplyAsync"/>, a <see cref="DataContentPlan"/> step): one data file read
        /// into <paramref name="dataset"/> (default the asset's name), typed to <see cref="Schema"/>, keyed by <paramref name="key"/>
        /// (default <see cref="Key"/>), recorded under the asset's name. In a player a StreamingAssets asset is read at
        /// <see cref="ShippedLocation"/> (mount shipped content first); otherwise the bytes are read now (<see cref="OpenRead"/>:
        /// the project file in the editor, the embedded bytes in a player).
        /// </summary>
        public ContentSource ToContentSource(string dataset = null, IReadOnlyList<string> key = null, IFileSystem fileSystem = null)
        {
            if (Format == null) throw new InvalidOperationException($"DataAsset '{name}' could not be read when imported: {string.Join("; ", Issues)}");
            var ds = string.IsNullOrEmpty(dataset) ? name : dataset;
            var k = key != null && key.Count > 0 ? key : Key.Count > 0 ? Key : null;
            var file = string.Equals(Path.GetExtension(_fileName ?? "").TrimStart('.'), Format, StringComparison.OrdinalIgnoreCase)
                ? _fileName : Path.GetFileNameWithoutExtension(_fileName ?? name) + "." + Format;
            var sourceName = name.Replace('/', '_').Replace('\\', '_');
            bool editorFile = Application.isEditor && !string.IsNullOrEmpty(_sourcePath) && File.Exists(Path.GetFullPath(Path.Combine(Application.dataPath, "..", _sourcePath)));
            if (!editorFile && _ship == ShipMode.StreamingAssets && ShippedLocation != null && file == _fileName)
                return ContentSource.File(fileSystem, ShippedLocation, ds, Options, k).Named(sourceName);
            var memory = new InMemoryFileSystem();
            using (var input = OpenRead(fileSystem))
            using (var output = memory.OpenWrite(file))
                input.CopyTo(output);
            return ContentSource.File(memory, file, ds, Options, k).Named(sourceName);
        }

        internal static char? DelimiterChar(string d) => string.IsNullOrEmpty(d) ? (char?)null : d == "\\t" ? '\t' : d[0];

        private IReadOnlyList<object[]> ParseSample()
        {
            var schema = Schema;
            if (schema == null || string.IsNullOrEmpty(_sampleJson)) return Array.Empty<object[]>();
            try
            {
                return JsonNode.Parse(_sampleJson).Items.Select(row => schema.Fields.Select((f, i) =>
                    i < row.Items.Count && !row.Items[i].IsNull ? DataValues.FromJson(row.Items[i], f.Type) : null).ToArray()).ToList();
            }
            catch (Exception ex) when (ex is FormatException || ex is DataTypeMismatchException) { return Array.Empty<object[]>(); }
        }

        /// <summary>What the importer sets (editor only).</summary>
        internal sealed class Imported
        {
            public string Format, FileName, SourcePath, Sha256, Encoding, Delimiter, Sheet, ShippedPath;
            public Schema Schema, EdgeSchema;
            public IReadOnlyList<string> Key, Issues;
            public ShipMode Ship;
            public byte[] Bytes;
            public long Rows = -1, Edges = -1, FileBytes;
            public bool HasHeader = true, ShipAutomatic;
            public long FailedValues;
            public IReadOnlyList<object[]> Sample;
        }

        internal void Set(Imported i)
        {
            _format = i.Format; _fileName = i.FileName; _sourcePath = i.SourcePath; _sha256 = i.Sha256;
            _encoding = i.Encoding ?? "utf-8"; _delimiter = i.Delimiter ?? ""; _hasHeader = i.HasHeader; _sheet = i.Sheet ?? "";
            _schemaJson = i.Schema?.ToJson().ToJson(); _edgeSchemaJson = i.EdgeSchema?.ToJson().ToJson();
            _key = i.Key?.ToArray() ?? Array.Empty<string>(); _issues = i.Issues?.ToArray() ?? Array.Empty<string>();
            _ship = i.Ship; _shippedPath = i.ShippedPath; _bytes = i.Ship == ShipMode.Embedded ? i.Bytes ?? Array.Empty<byte>() : Array.Empty<byte>();
            _rows = i.Rows; _edges = i.Edges; _fileBytes = i.FileBytes; _shipAutomatic = i.ShipAutomatic; _failedValues = i.FailedValues;
            _sampleJson = i.Schema == null || i.Sample == null ? null
                : JsonNode.Array(i.Sample.Select(r => JsonNode.Array(i.Schema.Fields.Select((f, c) => c < r.Length ? DataValues.ToJson(r[c], f.Type) : JsonNode.Null)))).ToJson();
            _schema = null; _edgeSchema = null; _sample = null;
        }
    }
}
