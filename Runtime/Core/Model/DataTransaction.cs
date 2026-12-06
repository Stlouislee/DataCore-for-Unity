using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// A set of data changes with an explicit commit boundary (SPEC §12.2). Changes made inside
    /// a transaction are visible to code running in it and invisible to everyone else until
    /// <see cref="Commit"/>; commit is atomic across all datasets of the context.
    /// </summary>
    /// <remarks>
    /// Optimistic concurrency: the transaction remembers each dataset's version when it first
    /// reads or writes it. If another commit changed that dataset meanwhile, <see cref="Commit"/> throws
    /// <see cref="DataConflictException"/> and commits nothing.
    /// Only datasets the transaction writes are checked: reading A and writing B does not detect a
    /// concurrent change to A (write skew), as usual for optimistic snapshot-style transactions.
    /// Writes made outside any transaction run in their own single-operation transaction; they stage
    /// optimistically and retry on conflict, so callbacks they invoke (a DeleteWhere predicate)
    /// may run more than once and should not have side effects.
    /// </remarks>
    public sealed class DataTransaction : IDisposable
    {
        private readonly DataContext _context;
        private readonly Dictionary<Dataset, DatasetStage> _stages = new Dictionary<Dataset, DatasetStage>();

        internal DataTransaction(DataContext context, bool implicitScope)
        {
            _context = context;
            Implicit = implicitScope;
            Id = Guid.NewGuid().ToString("N");
        }

        public string Id { get; }

        public TransactionState State { get; private set; } = TransactionState.Active;

        internal bool Implicit { get; }

        internal IEnumerable<DatasetStage> Stages => _stages.Values;

        internal bool TryGetStage(Dataset dataset, out DatasetStage stage) => _stages.TryGetValue(dataset, out stage);

        internal DatasetStage Stage(Dataset dataset)
        {
            EnsureActive();
            if (!_stages.TryGetValue(dataset, out var stage))
            {
                stage = new DatasetStage(dataset, _context.ReadVersion(dataset));
                _stages[dataset] = stage;
            }
            return stage;
        }

        /// <summary>Commits every change atomically, then notifies subscribers.</summary>
        /// <exception cref="DataConflictException">A dataset changed since this transaction first read or wrote it.</exception>
        /// <exception cref="StorageException">Persisting failed; nothing was committed.</exception>
        public void Commit()
        {
            CommitInternal();
            // Subscribers run after the transaction has ended, so their own writes start new transactions.
            _context.Changes.Drain();
        }

        internal void CommitInternal()
        {
            EnsureActive();
            try
            {
                _context.CommitCore(this);
                State = TransactionState.Committed;
            }
            catch
            {
                State = TransactionState.Failed;
                throw;
            }
            finally
            {
                _context.EndTransaction(this);
            }
        }

        /// <summary>Discards every change.</summary>
        public void Rollback()
        {
            if (State != TransactionState.Active) return;
            State = TransactionState.RolledBack;
            _stages.Clear();
            _context.EndTransaction(this);
        }

        /// <summary>Rolls back if not committed.</summary>
        public void Dispose() => Rollback();

        private void EnsureActive()
        {
            if (State != TransactionState.Active) throw new InvalidOperationException($"The transaction is {State}.");
        }
    }

    public enum TransactionState
    {
        Active,
        Committed,
        RolledBack,
        Failed
    }

    /// <summary>One dataset's part of a transaction.</summary>
    internal sealed class DatasetStage
    {
        public DatasetStage(Dataset dataset, long baseVersion)
        {
            Dataset = dataset;
            BaseVersion = baseVersion;
        }

        public Dataset Dataset { get; }
        public long BaseVersion { get; }
        public Dictionary<string, CollectionOverlay> Overlays { get; } = new Dictionary<string, CollectionOverlay>(StringComparer.Ordinal);
        public HashSet<ChangeOperation> Operations { get; } = new HashSet<ChangeOperation>();
        public DateTimeOffset? EventTime { get; set; }
        public string Source { get; set; }
        public bool DefinitionChanged { get; set; }

        public CollectionOverlay Overlay(string collection)
        {
            if (!Overlays.TryGetValue(collection, out var o))
            {
                o = new CollectionOverlay(Dataset.Collection(collection));
                Overlays[collection] = o;
            }
            return o;
        }

        public bool HasChanges => DefinitionChanged || Overlays.Values.Any(o => !o.IsEmpty);
    }
}
