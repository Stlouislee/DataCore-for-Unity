using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Models
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>
    /// A data model (SPEC §5.1, §20 <c>IDataModelProvider</c>): how a dataset's schema is read as
    /// time series, spatial data, documents, tensors or assets. Models interpret tables and graphs —
    /// one storage, query engine and type system serve them all.
    /// </summary>
    public interface IDataModelProvider
    {
        string Name { get; }
        string Description { get; }

        /// <summary>Whether a schema can be read as this model, and what the model sees in it (or why not).</summary>
        ModelMatch Match(Schema schema);
    }

    public sealed class ModelMatch
    {
        public static ModelMatch No(string why) => new ModelMatch(false, why, new Dictionary<string, string>());
        public static ModelMatch Yes(IDictionary<string, string> roles) => new ModelMatch(true, null, new Dictionary<string, string>(roles));
        private ModelMatch(bool matches, string reason, IReadOnlyDictionary<string, string> roles) { Matches = matches; Reason = reason; Roles = roles; }
        public bool Matches { get; }
        public string Reason { get; }

        /// <summary>What each field means for the model, e.g. <c>time → ts</c>, <c>value → temperature</c>.</summary>
        public IReadOnlyDictionary<string, string> Roles { get; }
    }

    /// <summary>The data models of a context; built-ins plus registered ones.</summary>
    public sealed class DataModelRegistry
    {
        private readonly DataContext _context;
        private readonly List<IDataModelProvider> _models = new List<IDataModelProvider>();

        internal DataModelRegistry(DataContext context)
        {
            _context = context;
            foreach (var m in new IDataModelProvider[] { new TimeSeriesModel(), new SpatialModel(), new DocumentModel(), new TensorModel(), new AssetModel() }) Register(m);
        }

        public void Register(IDataModelProvider model)
        {
            lock (_models) { _models.RemoveAll(m => m.Name == model.Name); _models.Add(model); }
            _context.Extensions.Unregister(ExtensionPoints.DataModel, model.Name);          // replacing a model replaces its registration
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.DataModel, model.Name, "1.0.0", model.Description), model);
        }

        public IReadOnlyList<IDataModelProvider> All { get { lock (_models) return _models.ToList(); } }

        /// <summary>Every model a dataset can be read as (tables are always tabular; graphs are graphs).</summary>
        public IReadOnlyDictionary<string, ModelMatch> Classify(string dataset)
        {
            var d = _context.Datasets[dataset];
            var result = new Dictionary<string, ModelMatch>(StringComparer.Ordinal);
            Schema schema;
            if (d is DataGraph g) { result["graph"] = ModelMatch.Yes(new Dictionary<string, string> { ["node_key"] = g.NodeKeyField }); schema = g.NodeSchema; }
            else { result["tabular"] = ModelMatch.Yes(new Dictionary<string, string>()); schema = ((DataTable)d).Schema; }
            foreach (var m in All) { var r = m.Match(schema); if (r.Matches) result[m.Name] = r; }
            return result;
        }
    }

    internal sealed class TimeSeriesModel : IDataModelProvider
    {
        public string Name => "time-series";
        public string Description => "Timestamp, series key and values: time ranges, windows, resampling";
        public ModelMatch Match(Schema s)
        {
            var time = s.Fields.FirstOrDefault(f => f.HasRole(FieldRoles.EventTime)) ?? s.Fields.FirstOrDefault(f => f.Type.Kind == DataTypeKind.Timestamp);
            if (time == null) return ModelMatch.No("no timestamp field");
            var values = s.Fields.Where(f => f.Type.IsNumeric).ToList();
            if (values.Count == 0) return ModelMatch.No("no numeric value field");
            var roles = new Dictionary<string, string> { ["time"] = time.Name, ["values"] = string.Join(",", values.Select(v => v.Name)) };
            var series = s.Fields.FirstOrDefault(f => f.HasRole(FieldRoles.EntityId)) ?? s.Fields.FirstOrDefault(f => f.Type.IsText && f.Name != time.Name);
            if (series != null) roles["series"] = series.Name;
            return ModelMatch.Yes(roles);
        }
    }

    internal sealed class SpatialModel : IDataModelProvider
    {
        public string Name => "spatial";
        public string Description => "Points and geometries in a CRS: spatial filters, joins, distance";
        public ModelMatch Match(Schema s)
        {
            var g = s.Fields.FirstOrDefault(f => f.Type.Kind == DataTypeKind.Geometry || f.Type.Kind == DataTypeKind.Coordinate);
            return g == null ? ModelMatch.No("no geometry or coordinate field")
                : ModelMatch.Yes(new Dictionary<string, string> { ["geometry"] = g.Name, ["crs"] = g.Crs ?? "(unspecified)" });
        }
    }

    internal sealed class DocumentModel : IDataModelProvider
    {
        public string Name => "document";
        public string Description => "JSON objects and nested fields: paths, explode, text search";
        public ModelMatch Match(Schema s)
        {
            var nested = s.Fields.Where(f => f.Type.Kind == DataTypeKind.Struct || f.Type.Kind == DataTypeKind.List || f.Type.Kind == DataTypeKind.Map
                || f.SemanticType == "json" || f.Type.Kind == DataTypeKind.String && f.Name.EndsWith("json", StringComparison.OrdinalIgnoreCase)).ToList();
            return nested.Count == 0 ? ModelMatch.No("no nested or JSON field") : ModelMatch.Yes(new Dictionary<string, string> { ["documents"] = string.Join(",", nested.Select(f => f.Name)) });
        }
    }

    internal sealed class TensorModel : IDataModelProvider
    {
        public string Name => "tensor";
        public string Description => "N-dimensional arrays with shape, dtype and axes: slicing, indexing, numeric operations";
        public ModelMatch Match(Schema s)
        {
            var t = s.Fields.Where(f => f.Type.Kind == DataTypeKind.Extension && f.Type.ExtensionName == "tensor").ToList();
            return t.Count == 0 ? ModelMatch.No("no tensor field") : ModelMatch.Yes(new Dictionary<string, string> { ["tensors"] = string.Join(",", t.Select(f => f.Name)) });
        }
    }

    internal sealed class AssetModel : IDataModelProvider
    {
        public string Name => "asset";
        public string Description => "Binary assets by reference: URI, content type, metadata; read and stream (no decoding)";
        public ModelMatch Match(Schema s)
        {
            var b = s.Fields.Where(f => f.Type.Kind == DataTypeKind.BlobRef).ToList();
            return b.Count == 0 ? ModelMatch.No("no asset reference field") : ModelMatch.Yes(new Dictionary<string, string> { ["assets"] = string.Join(",", b.Select(f => f.Name)) });
        }
    }

    /// <summary>
    /// Binary assets by reference (SPEC §5.1 Binary/Asset): images, video, meshes are kept as
    /// <see cref="BlobRef"/>s and read or streamed through the platform — DataCore never decodes them.
    /// Relative paths and <c>file:</c> URIs use the file system; <c>http(s):</c> the network transport.
    /// </summary>
    public sealed class AssetStore
    {
        private readonly DataContext _context;
        internal AssetStore(DataContext context) { _context = context; }

        private static readonly Dictionary<string, string> Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
            [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav",
            [".glb"] = "model/gltf-binary", [".gltf"] = "model/gltf+json", [".obj"] = "model/obj", [".fbx"] = "application/octet-stream",
            [".pdf"] = "application/pdf", [".json"] = "application/json", [".txt"] = "text/plain", [".csv"] = "text/csv"
        };

        private static bool Remote(string uri) => uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        private static string Local(string uri) => uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(uri).LocalPath : uri;

        /// <summary>A reference with content type (from the extension) and length (local files).</summary>
        public BlobRef Describe(string uri)
        {
            var type = Types.TryGetValue(Path.GetExtension(uri.Split('?')[0]), out var t) ? t : "application/octet-stream";
            long? length = null;
            if (!Remote(uri))
            {
                var fs = DataPlatform.RequireFileSystem(_context.Platform);
                if (!fs.Exists(Local(uri))) throw new ResourceNotFoundException("asset", uri);
                using (var s = fs.OpenRead(Local(uri))) length = s.CanSeek ? s.Length : (long?)null;
            }
            return new BlobRef(uri, type, length);
        }

        /// <summary>Opens the asset for streaming (local files are not read into memory).</summary>
        public async Task<Stream> OpenAsync(BlobRef asset, CancellationToken ct = default)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (!Remote(asset.Uri)) return DataPlatform.RequireFileSystem(_context.Platform).OpenRead(Local(asset.Uri));
            var resp = await DataPlatform.RequireNetwork(_context.Platform).SendAsync(new NetworkRequest { Url = asset.Uri }, ct).ConfigureAwait(false);
            if (!resp.IsSuccess) throw new Connectivity.ConnectorException(asset.Uri, resp.StatusCode, "could not read the asset");
            return new MemoryStream(resp.Body ?? Array.Empty<byte>(), writable: false);
        }

        public async Task<byte[]> ReadAllAsync(BlobRef asset, CancellationToken ct = default)
        {
            using (var s = await OpenAsync(asset, ct).ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                await s.CopyToAsync(ms, 81920, ct).ConfigureAwait(false);
                return ms.ToArray();
            }
        }

        internal static void RegisterFunctions(FunctionRegistry r)
        {
            bool B(DataType t) => t.Kind == DataTypeKind.BlobRef || t.Kind == DataTypeKind.Null;
            r.Register(new ModelFunction("blob_uri", t => (DataType.String, t.Count == 1 && B(t[0]) ? null : "blob_uri(blobref)"), a => ((BlobRef)a[0]).Uri));
            r.Register(new ModelFunction("blob_type", t => (DataType.String, t.Count == 1 && B(t[0]) ? null : "blob_type(blobref)"), a => ((BlobRef)a[0]).ContentType));
            r.Register(new ModelFunction("blob_length", t => (DataType.Int64, t.Count == 1 && B(t[0]) ? null : "blob_length(blobref)"), a => ((BlobRef)a[0]).Length));
        }
    }

    /// <summary>
    /// A time series view of a dataset (SPEC §5.1 Time Series: Timestamp, Series, Value; time ranges,
    /// windows, resampling), built on queries and operators.
    /// </summary>
    public sealed class TimeSeries
    {
        private TimeSeries(string dataset, string time, string series, IReadOnlyList<string> values) { Dataset = dataset; Time = time; Series = series; Values = values; }

        public string Dataset { get; }
        public string Time { get; }
        public string Series { get; }
        public IReadOnlyList<string> Values { get; }

        /// <summary>Reads a dataset as a time series; fields default to what the time-series model recognises.</summary>
        public static TimeSeries Of(DataContext context, string dataset, string time = null, string series = null, params string[] values)
        {
            var schema = context.Queries.Validate(Query.From(dataset).Plan);
            var match = new TimeSeriesModel().Match(schema);
            if (time == null && !match.Matches) throw new InvalidOperationException($"'{dataset}' is not a time series: {match.Reason}.");
            return new TimeSeries(dataset, time ?? match.Roles["time"], series ?? (match.Roles.TryGetValue("series", out var s) ? s : null),
                values.Length > 0 ? values : match.Roles["values"].Split(','));
        }

        public Query Between(DateTimeOffset from, DateTimeOffset to)
            => Query.From(Dataset).Where(Query.Col(Time) >= Query.Lit(from)).Where(Query.Col(Time) < Query.Lit(to));

        /// <summary>Tumbling windows of <paramref name="size"/> with the mean (or another aggregate) of each value, per series.</summary>
        public Query Window(TimeSpan size, string aggregate = "mean")
        {
            var q = Query.From(Dataset).Extend(new NamedExpr("window", new CallExpr("time_bucket", new ScalarExpr[] { new ColumnExpr(Time), new LiteralExpr(size.TotalSeconds) })));
            var keys = Series != null ? new[] { Series, "window" } : new[] { "window" };
            return q.GroupBy(keys).Aggregate(Values.Select(v => new AggregateCall(aggregate, new ColumnExpr(v), v)).ToArray()).OrderBy("window");
        }

        /// <summary>The latest row of each series (row_number over time, newest first).</summary>
        public Query Latest()
            => Query.From(Dataset)
                .Window(Win.RowNumber("_rn", Series != null ? new[] { Series } : null, new[] { new SortKey(new ColumnExpr(Time), descending: true) }))
                .Where("_rn", CompareOp.Equal, 1L);
    }
}
