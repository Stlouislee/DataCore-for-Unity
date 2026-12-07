using System.Collections.Generic;
using System.Runtime.InteropServices;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Browser storage for WebGL (SPEC §12.1 Browser Storage): the file-based provider on the browser's
    /// persistent file system (IndexedDB behind <c>Application.persistentDataPath</c>), flushed to
    /// IndexedDB after every commit so data survives page reloads. Elsewhere it behaves as the file
    /// provider (the flush does nothing), which keeps one code path for every platform.
    /// </summary>
    public sealed class BrowserStorageProvider : IStorageProvider
    {
        private readonly FileStorageProvider _inner;

        /// <param name="name">A folder under the persistent data path, one per store.</param>
        public BrowserStorageProvider(string name = "datacore")
        {
            var fs = new ManagedFileSystem(UnityEngine.Application.persistentDataPath);
            _inner = new FileStorageProvider(fs, name);
        }

        public StorageProviderInfo Info { get; } = new StorageProviderInfo("browser", "1.0.0", StorageCapabilities.Persistent | StorageCapabilities.AtomicMultiDataset,
            new[] { "webgl", "desktop", "android", "ios" }, "Files on the browser's IndexedDB-backed file system (WebGL); flushed after each commit.");

        public void Open(TypeResolver types) => _inner.Open(types);
        public IReadOnlyList<StoredDataset> LoadCatalog() => _inner.LoadCatalog();
        public IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema) => _inner.LoadRecords(datasetId, collection, schema);

        public void Commit(StorageCommit commit)
        {
            _inner.Commit(commit);
            Flush();
        }

        public void Dispose()
        {
            _inner.Dispose();
            Flush();
        }

        /// <summary>Number of flushes requested (diagnostics).</summary>
        public static int Flushes { get; private set; }

        private static void Flush()
        {
            Flushes++;
#if UNITY_WEBGL && !UNITY_EDITOR
            DataCore_SyncFs();
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] private static extern void DataCore_SyncFs();
#endif
    }
}
