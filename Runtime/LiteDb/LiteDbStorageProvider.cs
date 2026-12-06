using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using LiteDB;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// Persists a <see cref="DataContext"/> in a LiteDB file (SPEC §12.1 Embedded Database).
    /// </summary>
    /// <remarks>
    /// <para>Opens the file in <c>Direct</c> mode: one process owns it. Shared mode needs a named
    /// mutex, which Android (and so Meta Quest) does not provide — the cause of old issue #2.</para>
    /// <para>Each commit runs in one LiteDB transaction, so it is atomic across datasets.</para>
    /// <para>Numbers, booleans and text are stored as native BSON values (queryable by LiteDB);
    /// other types are stored as their DataCore JSON form, which round-trips exactly. BSON dates
    /// are not used because they keep only milliseconds.</para>
    /// </remarks>
    public sealed class LiteDbStorageProvider : IStorageProvider
    {
        private const string CatalogCollection = "dc_catalog";
        private readonly object _sync = new object();
        private readonly string _path;
        private readonly bool _ownsDatabase;
        private LiteDatabase _db;
        private TypeResolver _types;

        /// <param name="path">Database file. Relative paths resolve against <see cref="DataCoreHost.PersistentDataPath"/>.</param>
        public LiteDbStorageProvider(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A database path is required.", nameof(path));
            _path = System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.GetFullPath(System.IO.Path.Combine(DataCoreHost.PersistentDataPath, path));
            _ownsDatabase = true;
        }

        /// <summary>Uses an already-open database (e.g. an in-memory LiteDB stream in tests). The caller disposes it.</summary>
        public LiteDbStorageProvider(LiteDatabase database)
        {
            _db = database ?? throw new ArgumentNullException(nameof(database));
            _ownsDatabase = false;
        }

        public string DatabasePath => _path;

        public StorageProviderInfo Info { get; } = new StorageProviderInfo("litedb", "5.0",
            StorageCapabilities.Persistent | StorageCapabilities.AtomicMultiDataset | StorageCapabilities.SingleThreaded,
            new[] { "desktop", "android", "ios", "server" },
            "LiteDB file in Direct mode (single process).");

        public void Open(TypeResolver types)
        {
            _types = types;
            if (_db != null) return;
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _db = new LiteDatabase(new ConnectionString { Filename = _path, Connection = ConnectionType.Direct });
        }

        public IReadOnlyList<StoredDataset> LoadCatalog()
        {
            lock (_sync)
            {
                return _db.GetCollection(CatalogCollection).FindAll().Select(d => new StoredDataset(
                    d["_id"].AsString, d["name"].AsString, d["kind"].AsString, d["version"].AsInt64,
                    JsonNode.Parse(d["definition"].AsString))).ToList();
            }
        }

        public IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema)
        {
            List<BsonDocument> docs;
            lock (_sync) docs = _db.GetCollection(CollectionName(datasetId, collection)).FindAll().ToList();
            return docs.Select(d =>
            {
                var values = new object[schema.Fields.Count];
                for (int i = 0; i < values.Length; i++)
                {
                    var f = schema.Fields[i];
                    values[i] = d.TryGetValue(FieldName(f.Name), out var bv) ? Decode(bv, f.Type) : null;
                }
                return new StoredRecord(d["_id"].AsString, values);
            }).ToList();
        }

        public void Commit(StorageCommit commit)
        {
            // Encode first: a value that cannot be stored fails before the transaction starts.
            var writes = commit.Writes.Select(w => (w, w.Upserts.Select(r => Encode(r)).ToList())).ToList();
            lock (_sync)
            {
                if (!_db.BeginTrans()) throw new StorageException("LiteDB transaction could not be started (one is already open on this thread).");
                try
                {
                    var catalog = _db.GetCollection(CatalogCollection);
                    var emptied = new List<string>();
                    foreach (var id in commit.DroppedDatasetIds)
                    {
                        // LiteDB cannot drop a collection inside a transaction: empty it here, drop it after commit.
                        foreach (var name in _db.GetCollectionNames().Where(n => n.StartsWith(Prefix(id), StringComparison.Ordinal)).ToList())
                        {
                            _db.GetCollection(name).DeleteAll();
                            emptied.Add(name);
                        }
                        catalog.Delete(id);
                    }
                    foreach (var d in commit.CatalogUpserts)
                    {
                        catalog.Upsert(new BsonDocument
                        {
                            ["_id"] = d.Id,
                            ["name"] = d.Name,
                            ["kind"] = d.Kind,
                            ["version"] = d.Version,
                            ["definition"] = d.Definition.ToString()
                        });
                    }
                    foreach (var (write, docs) in writes)
                    {
                        var col = _db.GetCollection(CollectionName(write.DatasetId, write.Collection));
                        if (write.Truncate) col.DeleteAll();
                        foreach (var k in write.Deletes) col.Delete(k.ToStorageString());
                        foreach (var doc in docs) col.Upsert(doc);
                    }
                    _db.Commit();
                    foreach (var name in emptied)
                    {
                        try { _db.DropCollection(name); }
                        catch (LiteException ex) { DataCoreLog.Warning($"Emptied collection '{name}' could not be dropped: {ex.Message}"); }
                    }
                }
                catch
                {
                    _db.Rollback();
                    throw;
                }
            }
        }

        private static string Prefix(string datasetId) => "dc_" + datasetId + "_";

        private static string CollectionName(string datasetId, string collection) => Prefix(datasetId) + collection;

        /// <summary>BSON field names cannot start with '$' or contain '.'; such names are escaped.</summary>
        private static string FieldName(string name)
        {
            if (name == "_id") return "_f_id";
            if (name.IndexOf('.') < 0 && !name.StartsWith("$", StringComparison.Ordinal) && !name.StartsWith("_f_", StringComparison.Ordinal)) return name;
            return "_f_" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(name)).Replace('/', '-').Replace('+', '_').Replace("=", "");
        }

        private BsonDocument Encode(DataRecord record)
        {
            var doc = new BsonDocument { ["_id"] = record.Key.ToStorageString() };
            foreach (var f in record.Schema.Fields) doc[FieldName(f.Name)] = Encode(record[f.Name], f.Type);
            return doc;
        }

        private BsonValue Encode(object value, DataType type)
        {
            if (value == null) return BsonValue.Null;
            switch (type.Kind)
            {
                case DataTypeKind.Bool: return new BsonValue((bool)value);
                case DataTypeKind.Int32: return new BsonValue((int)value);
                case DataTypeKind.Int64: return new BsonValue((long)value);
                case DataTypeKind.UInt32: return new BsonValue((long)(uint)value);
                case DataTypeKind.UInt64: return new BsonValue((decimal)(ulong)value);
                case DataTypeKind.Float32: return new BsonValue((double)(float)value);
                case DataTypeKind.Float64: return new BsonValue((double)value);
                case DataTypeKind.Decimal: return new BsonValue((decimal)value);
                case DataTypeKind.String:
                case DataTypeKind.Categorical: return new BsonValue((string)value);
                default: return new BsonValue(DataValues.ToJson(value, type, _types).ToString());
            }
        }

        private object Decode(BsonValue value, DataType type)
        {
            if (value == null || value.IsNull) return null;
            switch (type.Kind)
            {
                case DataTypeKind.Bool: return value.AsBoolean;
                case DataTypeKind.Int32: return value.AsInt32;
                case DataTypeKind.Int64: return value.AsInt64;
                case DataTypeKind.UInt32: return (uint)value.AsInt64;
                case DataTypeKind.UInt64: return (ulong)value.AsDecimal;
                case DataTypeKind.Float32: return (float)value.AsDouble;
                case DataTypeKind.Float64: return value.AsDouble;
                case DataTypeKind.Decimal: return value.AsDecimal;
                case DataTypeKind.String:
                case DataTypeKind.Categorical: return value.AsString;
                default: return DataValues.FromJson(JsonNode.Parse(value.AsString), type, _types);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_ownsDatabase) _db?.Dispose();
                _db = null;
            }
        }
    }
}
