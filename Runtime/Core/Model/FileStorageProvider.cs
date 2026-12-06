using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// Keeps a context's data in plain files (SPEC §12.1 File-based): a <c>catalog.json</c> and
    /// one JSON-lines file per collection, through the platform's <see cref="IFileSystem"/>.
    /// A commit writes changed collections to new files and then replaces the catalog, which
    /// names the files in use: a crash before the catalog is written leaves the previous state.
    /// </summary>
    public sealed class FileStorageProvider : IStorageProvider
    {
        private readonly IFileSystem _fs;
        private readonly string _dir;
        private readonly object _sync = new object();
        private TypeResolver _types;
        private Dictionary<string, StoredDataset> _catalog = new Dictionary<string, StoredDataset>(StringComparer.Ordinal);
        private Dictionary<string, string> _files = new Dictionary<string, string>(StringComparer.Ordinal);       // "id/collection" → file
        private readonly Dictionary<string, Dictionary<string, string>> _cache = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        private long _generation;

        public FileStorageProvider(IFileSystem fileSystem, string directory)
        {
            _fs = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            _dir = string.IsNullOrEmpty(directory) ? throw new ArgumentException("A directory is required.", nameof(directory)) : directory.TrimEnd('/', '\\');
        }

        public StorageProviderInfo Info { get; } = new StorageProviderInfo("file", "1.0.0", StorageCapabilities.AtomicMultiDataset,
            description: "JSON files in a directory; portable and readable.");

        private string Path(string name) => _dir + "/" + name;

        public void Open(TypeResolver types)
        {
            _types = types;
            var text = Read(Path("catalog.json"));
            if (text == null) return;
            var n = JsonNode.Parse(text);
            _generation = n.GetInt64("generation");
            _catalog = n.Required("datasets").Items.Select(Workspaces.DataProject.StoredFromJson).ToDictionary(d => d.Id, StringComparer.Ordinal);
            _files = n.Required("files").Members.ToDictionary(m => m.Key, m => m.Value.AsString(), StringComparer.Ordinal);
        }

        public IReadOnlyList<StoredDataset> LoadCatalog() { lock (_sync) return _catalog.Values.ToList(); }

        public IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema)
        {
            Dictionary<string, string> rows;
            lock (_sync) rows = Collection(datasetId + "/" + collection);
            return rows.Select(r =>
            {
                var node = JsonNode.Parse(r.Value);
                var values = new object[schema.Fields.Count];
                for (int i = 0; i < values.Length; i++) values[i] = DataValues.FromJson(node[schema.Fields[i].Name] ?? JsonNode.Null, schema.Fields[i].Type, _types);
                return new StoredRecord(r.Key, values);
            }).ToList();
        }

        private Dictionary<string, string> Collection(string key)
        {
            if (_cache.TryGetValue(key, out var c)) return c;
            c = new Dictionary<string, string>(StringComparer.Ordinal);
            if (_files.TryGetValue(key, out var file))
                foreach (var line in (Read(Path(file)) ?? "").Split('\n'))
                {
                    if (line.Length == 0) continue;
                    int tab = line.IndexOf('\t');
                    c[Unescape(line.Substring(0, tab))] = line.Substring(tab + 1);
                }
            _cache[key] = c;
            return c;
        }

        public void Commit(StorageCommit commit)
        {
            var encoded = commit.Writes.Select(w => (w, w.Upserts.Select(r => (r.Key.ToStorageString(), Encode(r))).ToList())).ToList();
            lock (_sync)
            {
                long gen = _generation + 1;
                var catalog = new Dictionary<string, StoredDataset>(_catalog, StringComparer.Ordinal);
                var files = new Dictionary<string, string>(_files, StringComparer.Ordinal);
                var changed = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                var obsolete = new List<string>();
                foreach (var id in commit.DroppedDatasetIds)
                {
                    catalog.Remove(id);
                    foreach (var k in files.Keys.Where(k => k.StartsWith(id + "/", StringComparison.Ordinal)).ToList()) { obsolete.Add(files[k]); files.Remove(k); }
                }
                foreach (var d in commit.CatalogUpserts) catalog[d.Id] = d;
                foreach (var (write, rows) in encoded)
                {
                    string key = write.DatasetId + "/" + write.Collection;
                    var c = write.Truncate ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(Collection(key), StringComparer.Ordinal);
                    foreach (var k in write.Deletes) c.Remove(k.ToStorageString());
                    foreach (var (k, v) in rows) c[k] = v;
                    changed[key] = c;
                }
                // 1. New collection files (the old ones stay in use until the catalog moves on).
                foreach (var kv in changed)
                {
                    string file = $"data/{kv.Key}.{gen}.tsv";
                    var sb = new StringBuilder();
                    foreach (var r in kv.Value.OrderBy(x => x.Key, StringComparer.Ordinal)) sb.Append(Escape(r.Key)).Append('\t').Append(r.Value).Append('\n');
                    Write(Path(file), sb.ToString());
                    if (files.TryGetValue(kv.Key, out var old)) obsolete.Add(old);
                    files[kv.Key] = file;
                }
                // 2. The catalog: from here on the new state is the state.
                var fileMap = JsonNode.Object();
                foreach (var kv in files.OrderBy(k => k.Key, StringComparer.Ordinal)) fileMap.Set(kv.Key, kv.Value);
                Write(Path("catalog.json"), JsonNode.Object().Set("format", "datacore-files").Set("version", 1L).Set("generation", gen)
                    .Set("datasets", JsonNode.Array(catalog.Values.OrderBy(d => d.Id, StringComparer.Ordinal).Select(Workspaces.DataProject.StoredJson)))
                    .Set("files", fileMap).ToJson(indented: true));
                _generation = gen;
                _catalog = catalog;
                _files = files;
                foreach (var kv in changed) _cache[kv.Key] = kv.Value;
                foreach (var id in commit.DroppedDatasetIds)
                    foreach (var k in _cache.Keys.Where(k => k.StartsWith(id + "/", StringComparison.Ordinal)).ToList()) _cache.Remove(k);
                // 3. Clean up files no longer referenced (best effort).
                foreach (var f in obsolete) { try { _fs.Delete(Path(f)); } catch (IOException) { } }
            }
        }

        private string Encode(DataRecord record)
        {
            var o = JsonNode.Object();
            foreach (var f in record.Schema.Fields) o.Set(f.Name, DataValues.ToJson(record[f.Name], f.Type, _types));
            return o.ToJson();
        }

        private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n");
        private static string Unescape(string s)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length) { char n = s[++i]; sb.Append(n == 't' ? '\t' : n == 'n' ? '\n' : n); }
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }

        private string Read(string path)
        {
            if (!_fs.Exists(path)) return null;
            using (var st = _fs.OpenRead(path))
            using (var r = new StreamReader(st, new UTF8Encoding(false))) return r.ReadToEnd();
        }

        private void Write(string path, string text)
        {
            using (var st = _fs.OpenWrite(path))
            {
                var bytes = new UTF8Encoding(false).GetBytes(text);
                st.Write(bytes, 0, bytes.Length);
            }
        }

        public void Dispose() { }
    }
}
