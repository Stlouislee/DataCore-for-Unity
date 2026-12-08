using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>What <see cref="SourceSnapshot.CaptureAsync"/> wrote (also read back from the snapshot's sidecar).</summary>
    public sealed class SnapshotInfo
    {
        public string Source { get; set; }
        public string Path { get; set; }
        public string Format { get; set; }
        public Schema Schema { get; set; }
        public long Rows { get; set; }
        public long Bytes { get; set; }

        /// <summary>Lower-case hex SHA-256 of the data file.</summary>
        public string Sha256 { get; set; }

        /// <summary>When the data was read from the source (the data time a fallback reports).</summary>
        public DateTimeOffset CapturedAt { get; set; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("format_version", 1).SetIf("source", Source).Set("format", Format)
                .Set("captured_at", CapturedAt.ToString("o", CultureInfo.InvariantCulture)).Set("rows", Rows).Set("bytes", Bytes).Set("sha256", Sha256);
            if (Schema != null) o.Set("schema", Schema.ToJson());
            return o;
        }

        public static SnapshotInfo FromJson(JsonNode n) => new SnapshotInfo
        {
            Source = n.GetString("source"),
            Format = n.GetString("format"),
            CapturedAt = DateTimeOffset.Parse(n.Required("captured_at").AsString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            Rows = n.GetInt64("rows"),
            Bytes = n.GetInt64("bytes"),
            Sha256 = n.GetString("sha256"),
            Schema = n.Has("schema") ? Schema.FromJson(n["schema"]) : null
        };
    }

    /// <summary>
    /// Saves a registered source's current data as a file (DX K10): Parquet by default, or any format the
    /// context can write, with a sidecar <c>&lt;path&gt;.snapshot.json</c> holding the schema, row count,
    /// SHA-256 and capture time. The file reads back with <see cref="FileConnector"/> and can be shipped as a
    /// source's <see cref="SourceOptions.Fallback"/>. Usable from code, editor tools and CI.
    /// </summary>
    public static class SourceSnapshot
    {
        public const string SidecarSuffix = ".snapshot.json";

        /// <summary>
        /// Captures <paramref name="source"/>: Reference and CachedReference sources are read from the source
        /// (all pages); the other modes write their local dataset. Exporting is an audited action (SPEC §19), and
        /// sensitive fields need the right to read them.
        /// </summary>
        public static async Task<SnapshotInfo> CaptureAsync(DataContext context, string source, IFileSystem fs, string path, string format = "parquet", CancellationToken ct = default)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A snapshot needs a path.", nameof(path));
            fs ??= DataPlatform.RequireFileSystem(context.Platform);
            var src = context.Sources[source];
            var provider = format != null ? context.Formats[format] : context.Formats.ForPath(path);
            if (!provider.CanWrite) throw new CapabilityNotSupportedException("format-write:" + provider.Name, "this format cannot be written.");

            Schema schema;
            IReadOnlyList<object[]> rows;
            bool remote = src.Mode == SourceMode.Reference || src.Mode == SourceMode.CachedReference || !context.Datasets.TryGet(src.Target, out _);
            var capturedAt = DateTimeOffset.UtcNow;
            if (remote) (schema, rows) = await src.ReadAllAsync(ct).ConfigureAwait(false);
            else
            {
                var table = context.Datasets[src.Target] as DataTable ?? throw new CapabilityNotSupportedException("snapshot-graph", $"'{src.Target}' is not a table; snapshots hold tables.");
                schema = table.Schema;
                rows = table.Records.Select(r => schema.Fields.Select(f => r[f.Name]).ToArray()).ToList();
                // The time of the data, not of the copy: data filled from a fallback keeps the fallback's time.
                capturedAt = src.DataTime ?? src.LastRefresh ?? capturedAt;
            }
            context.Security.Demand(Security.DataAction.Export, "source", src.Name, audit: true);
            foreach (var f in schema.Fields.Where(f => f.HasRole(FieldRoles.Sensitive)))
                context.Security.Demand(Security.DataAction.ReadSensitive, "source", src.Name, f.Name);
            return SnapshotFiles.Write(fs, path, provider, schema, rows, src.Name, capturedAt);
        }

        /// <summary>The sidecar of a snapshot, or <c>null</c> when it has none (a plain data file).</summary>
        public static SnapshotInfo ReadInfo(IFileSystem fs, string path)
        {
            var side = path + SidecarSuffix;
            if (fs == null || !fs.Exists(side)) return null;
            using (var s = fs.OpenRead(side)) using (var r = new StreamReader(s))
            {
                var info = SnapshotInfo.FromJson(JsonNode.Parse(r.ReadToEnd()));
                info.Path = path;
                return info;
            }
        }
    }

    internal static class SnapshotFiles
    {
        public static SnapshotInfo Write(IFileSystem fs, string path, IDataFormatProvider format, Schema schema, IReadOnlyList<object[]> rows, string source, DateTimeOffset capturedAt)
        {
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                format.Write(ms, schema, rows, new FormatOptions());
                bytes = ms.ToArray();
            }
            using (var s = fs.OpenWrite(path)) s.Write(bytes, 0, bytes.Length);
            var info = new SnapshotInfo
            {
                Source = source, Path = path, Format = format.Name, Schema = schema, Rows = rows.Count,
                Bytes = bytes.Length, Sha256 = Sha256Hex(bytes), CapturedAt = capturedAt
            };
            var json = System.Text.Encoding.UTF8.GetBytes(info.ToJson().ToJson(indented: true));
            using (var s = fs.OpenWrite(path + SourceSnapshot.SidecarSuffix)) s.Write(json, 0, json.Length);
            return info;
        }

        /// <summary>Reads a snapshot file; the data time comes from its sidecar (unknown without one).</summary>
        public static FormatResult Read(DataContext context, IFileSystem fs, string path, out DateTimeOffset? capturedAt)
        {
            capturedAt = null;
            FormatResult r;
            using (var s = fs.OpenRead(path)) r = context.Formats.ForPath(path).Read(s, new FormatOptions());
            try { capturedAt = SourceSnapshot.ReadInfo(fs, path)?.CapturedAt; }
            catch (Exception ex) when (ex is FormatException || ex is IOException) { }
            return r;
        }

        public static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes));
        }

        public static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }

    public sealed partial class DataSource
    {
        private FormatResult _offline;
        private DateTimeOffset? _offlineTime;

        private bool HasFallback => Options.Fallback != null || Options.PersistentCache != null;

        /// <summary>Reads every page from the source.</summary>
        internal async Task<(Schema Schema, IReadOnlyList<object[]> Rows)> ReadAllAsync(CancellationToken ct)
        {
            var rows = new List<object[]>();
            Schema schema = null;
            string token = null;
            bool paging = Descriptor.Can(ConnectorCapabilities.Paging);
            do
            {
                var r = await Connector.ReadAsync(new ReadRequest(Ref) { PageToken = token }, ct).ConfigureAwait(false);
                schema ??= r.Schema;
                rows.AddRange(r.Rows);
                token = paging ? r.NextPageToken : null;
            } while (token != null);
            return (schema, rows);
        }

        private void SetStatus(ConnectionStatus status)
        {
            var before = Status;
            Status = status;
            if (before.State != status.State) StatusChanged?.Invoke(status);
        }

        /// <summary>The source answered (Reference reads): connected, data as of now.</summary>
        internal void Reached()
        {
            if (Status.State != ConnectionState.Connected || HasFallback) SetStatus(new ConnectionStatus(ConnectionState.Connected, null, DateTimeOffset.UtcNow));
        }

        /// <summary>The whole dataset was read from the source: connected, and kept in the persistent cache if there is one.</summary>
        internal void Fetched(Schema schema, IReadOnlyList<object[]> rows, DateTimeOffset at)
        {
            _offline = null;
            SetStatus(new ConnectionStatus(ConnectionState.Connected, null, at));
            if (Options.PersistentCache == null || schema == null) return;
            try
            {
                var fs = DataLocation.IsReachable(Context.Platform, Options.PersistentCache) ? Context.Platform.FileSystem : null;
                if (fs == null) { Context.Diagnostics.Record("source", "no file system: persistent cache not written", Name); return; }
                // A cache is data at rest: it follows the same rules as an export.
                if (!Context.Security.Allows(Security.DataAction.Export, "source", Name)
                    || schema.Fields.Any(f => f.HasRole(FieldRoles.Sensitive) && !Context.Security.Allows(Security.DataAction.ReadSensitive, "source", Name, f.Name)))
                {
                    Context.Diagnostics.Record("source", "persistent cache not written: exporting this source is not allowed", Name);
                    return;
                }
                SnapshotFiles.Write(fs, Options.PersistentCache, Context.Formats.ForPath(Options.PersistentCache), schema, rows, Name, at);
            }
            catch (Exception ex)
            {
                Context.Diagnostics.Record("source", "persistent cache not written: " + ex.Message, Name);
            }
        }

        /// <summary>Unreachable, but data from <paramref name="dataTime"/> is being served.</summary>
        internal void ServingOffline(Exception ex, DateTimeOffset? dataTime)
            => SetStatus(new ConnectionStatus(ConnectionState.ServingFallback, ex?.Message, dataTime));

        /// <summary>
        /// The source failed: loads the persistent cache, else the fallback snapshot. False (the error stands)
        /// when neither is set or readable, or on cancellation.
        /// </summary>
        internal bool TryFallback(Exception ex, out FormatResult data)
        {
            data = null;
            // A refusal is an answer, not an outage: data the server denies is not served from a cache.
            if (!HasFallback || ex is OperationCanceledException || ex is Security.AccessDeniedException) return false;
            LastError = ex;
            if (_offline == null)
            {
                var fs = Context.Platform.FileSystem;
                foreach (var path in new[] { Options.PersistentCache, Options.Fallback })
                {
                    if (path == null || !DataLocation.IsReachable(Context.Platform, path)) continue;   // e.g. a plain path on WebGL; shipped:/… still works
                    try
                    {
                        if (!fs.Exists(path)) continue;
                        _offline = SnapshotFiles.Read(Context, fs, path, out _offlineTime);
                        Context.Diagnostics.Record("source", $"unreachable, serving '{path}': {ex.Message}", Name);
                        break;
                    }
                    catch (Exception readError) when (!(readError is OperationCanceledException))
                    {
                        Context.Diagnostics.Record("source", $"fallback '{path}' unreadable: {readError.Message}", Name);
                    }
                }
                if (_offline == null) return false;
            }
            data = _offline;
            ServingOffline(ex, _offlineTime);
            return true;
        }

        /// <summary>
        /// A refresh failed (Import, ScheduledRefresh …). Local data from an earlier refresh is kept; with none,
        /// the persistent cache or fallback fills the target. True when something is being served.
        /// </summary>
        private bool ImportFallback(ImportConflict ifExists, Exception ex)
        {
            if (!HasFallback || ex is Security.AccessDeniedException) return false;
            if (Context.Datasets.TryGet(Target, out _))
            {
                // Keep what is there (an earlier refresh, or a store that persisted it); never replace newer data with a snapshot.
                LastError = ex;
                ServingOffline(ex, LastRefresh ?? (Status.State == ConnectionState.ServingFallback ? Status.DataTime : null));
                return true;
            }
            if (!TryFallback(ex, out var data)) return false;
            _owner.Write(this, data.Schema, data.Rows, ifExists, ChangeOperation.Replace, null);
            return true;
        }
    }
}
