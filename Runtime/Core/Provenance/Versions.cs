using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Workspaces;

namespace AroAro.DataCore.Provenance
{
    /// <summary>A dataset version kept on purpose (SPEC §12.3 Version Pinning). Costs no record copies.</summary>
    public sealed class PinnedVersion
    {
        internal PinnedVersion(string dataset, long version, DatasetState state, string reason)
        {
            Dataset = dataset; Version = version; State = state; Reason = reason; PinnedAt = DateTimeOffset.UtcNow;
        }

        /// <summary>Identity of the pinned dataset (a dataset dropped and recreated under the same name is a different one).</summary>
        public string DatasetId => State.Id;

        public string Dataset { get; }
        public long Version { get; }
        public string Reason { get; }
        public DateTimeOffset PinnedAt { get; }
        internal DatasetState State { get; }

        /// <summary>Query source name of a pinned table version: <c>dataset@v{version}</c>.</summary>
        public string SourceName => $"{Dataset}@v{Version}";

        /// <summary>Records of a collection (<c>rows</c> for tables; <c>nodes</c>/<c>edges</c> for graphs) as they were.</summary>
        public IEnumerable<DataRecord> Records(string collection = DataTable.RowsCollection) => State.Collections[collection].Records;

        public Schema Schema(string collection = DataTable.RowsCollection) => State.SchemaOf(collection);
    }

    /// <summary>
    /// Pinned dataset versions of a context (SPEC §12.3): an analysis can lock the data it depends
    /// on, read it later as <c>Query.From("orders@v12")</c>, and lineage counts it as reproducible.
    /// </summary>
    public sealed class VersionStore
    {
        private readonly DataContext _context;
        private readonly List<PinnedVersion> _pins = new List<PinnedVersion>();

        internal VersionStore(DataContext context) { _context = context; }

        public IReadOnlyList<PinnedVersion> Pins { get { lock (_pins) return _pins.ToList(); } }

        /// <summary>Keeps the current version of a dataset (idempotent per version).</summary>
        public PinnedVersion Pin(string dataset, string reason = null)
        {
            var d = _context.Datasets[dataset];
            var state = DatasetState.Capture(d);
            PinnedVersion pin;
            lock (_pins)
            {
                var existing = _pins.FirstOrDefault(p => p.Dataset == d.Name && p.Version == state.Version);
                if (existing != null && existing.DatasetId == d.Id) return existing;
                if (existing != null)
                {
                    _pins.Remove(existing);   // an earlier dataset of that name: its pin and source give way
                    _context.Queries.UnregisterSource(existing.SourceName);
                }
                pin = new PinnedVersion(d.Name, state.Version, state, reason);
                _pins.Add(pin);
            }
            if (d is DataTable) _context.Queries.RegisterSource(new PinnedSource(pin), listInCatalog: false);
            return pin;
        }

        internal void Restore(string dataset, long version, DatasetState state, string reason)
        {
            var pin = new PinnedVersion(dataset, version, state, reason);
            lock (_pins) _pins.Add(pin);
            if (state.Stored.Kind == "table") _context.Queries.RegisterSource(new PinnedSource(pin), listInCatalog: false);
        }

        public bool TryGet(string dataset, long version, out PinnedVersion pin)
        {
            lock (_pins) pin = _pins.FirstOrDefault(p => p.Dataset == dataset && p.Version == version);
            return pin != null;
        }

        public bool Unpin(string dataset, long version)
        {
            PinnedVersion pin;
            lock (_pins)
            {
                pin = _pins.FirstOrDefault(p => p.Dataset == dataset && p.Version == version);
                if (pin == null) return false;
                _pins.Remove(pin);
            }
            _context.Queries.UnregisterSource(pin.SourceName);
            return true;
        }

        /// <summary>True when a dataset version can still be read: it is current, or pinned.</summary>
        public bool IsAvailable(string dataset, long version)
            => (_context.Datasets.TryGet(dataset, out var d) && d.Version == version) || TryGet(dataset, version, out _);

        internal bool IsAvailable(string dataset, string datasetId, long version)
            => (_context.Datasets.TryGet(dataset, out var d) && d.Version == version && (datasetId == null || d.Id == datasetId))
               || (TryGet(dataset, version, out var p) && (datasetId == null || p.DatasetId == datasetId));

        private sealed class PinnedSource : IQuerySource
        {
            private readonly PinnedVersion _pin;
            public PinnedSource(PinnedVersion pin) { _pin = pin; }
            public string Name => _pin.SourceName;
            public bool IsRemote => false;
            public Schema Schema => _pin.Schema();
            public IEnumerable<object[]> Scan(CancellationToken ct) => _pin.Records().Select(r => r.Values.ToArray());
        }
    }
}
