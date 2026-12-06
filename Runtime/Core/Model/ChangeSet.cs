using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>Kind of change a <see cref="DataChangeSet"/> carries (SPEC §10).</summary>
    public enum ChangeOperation
    {
        /// <summary>New records added.</summary>
        Append,
        /// <summary>Records added or fully replaced by key.</summary>
        Upsert,
        /// <summary>Records removed.</summary>
        Delete,
        /// <summary>Some fields of existing records changed.</summary>
        Patch,
        /// <summary>The whole content replaced.</summary>
        Replace,
        /// <summary>The structure changed (see <see cref="DataChangeSet.Schema"/>).</summary>
        SchemaChange,
        /// <summary>Several kinds of change committed together (a transaction).</summary>
        Mixed
    }

    /// <summary>One record's change: <see cref="Before"/> is null for an insert, <see cref="After"/> null for a delete.</summary>
    public sealed class RecordChange
    {
        public RecordChange(string collection, RowKey key, DataRecord before, DataRecord after)
        {
            Collection = collection;
            Key = key;
            Before = before;
            After = after;
        }

        /// <summary>Part of the dataset: <c>null</c> for tables, <c>"nodes"</c> or <c>"edges"</c> for graphs.</summary>
        public string Collection { get; }

        public RowKey Key { get; }
        public DataRecord Before { get; }
        public DataRecord After { get; }

        public bool IsInsert => Before == null && After != null;
        public bool IsDelete => Before != null && After == null;
        public bool IsUpdate => Before != null && After != null;

        /// <summary>Names of fields whose value differs between <see cref="Before"/> and <see cref="After"/>.</summary>
        public IEnumerable<string> ChangedFields()
        {
            if (Before == null || After == null) return (After ?? Before).Schema.Fields.Select(f => f.Name);
            return After.Schema.Fields.Select(f => f.Name)
                .Where(n => !Before.TryGetValue(n, out var b) || !ValueEqualityComparer.Instance.Equals(b, After[n]));
        }
    }

    /// <summary>
    /// A structured, versioned change to one dataset (SPEC §10): what changed, from which
    /// version to which, when it happened, when DataCore received it, and who made it.
    /// </summary>
    public sealed class DataChangeSet
    {
        public DataChangeSet(string datasetId, string datasetName, long baseVersion, long newVersion, ChangeOperation operation,
            IReadOnlyList<RecordChange> changes, DateTimeOffset eventTime, DateTimeOffset receivedAt, string source,
            Schema schema = null, string transactionId = null)
        {
            DatasetId = datasetId;
            DatasetName = datasetName;
            BaseVersion = baseVersion;
            NewVersion = newVersion;
            Operation = operation;
            Changes = changes ?? Array.Empty<RecordChange>();
            EventTime = eventTime;
            ReceivedAt = receivedAt;
            Source = source;
            Schema = schema;
            TransactionId = transactionId;
        }

        public string DatasetId { get; }
        public string DatasetName { get; }
        public long BaseVersion { get; }
        public long NewVersion { get; }
        public ChangeOperation Operation { get; }

        /// <summary>The record-level changes (the payload).</summary>
        public IReadOnlyList<RecordChange> Changes { get; }

        /// <summary>When the change happened in the real world (supplied by the writer; defaults to <see cref="ReceivedAt"/>).</summary>
        public DateTimeOffset EventTime { get; }

        /// <summary>When DataCore committed it.</summary>
        public DateTimeOffset ReceivedAt { get; }

        /// <summary>Who or what made the change (component, user, agent, connector).</summary>
        public string Source { get; }

        /// <summary>The new schema, for <see cref="ChangeOperation.SchemaChange"/>.</summary>
        public Schema Schema { get; }

        /// <summary>Transaction that committed this change.</summary>
        public string TransactionId { get; }

        public override string ToString() => $"{DatasetName} v{BaseVersion}→v{NewVersion} {Operation} ({Changes.Count} records)";
    }

    /// <summary>Who is writing and when the change happened; attached to the resulting change sets.</summary>
    public sealed class WriteOptions
    {
        public static readonly WriteOptions Default = new WriteOptions();

        /// <summary>Real-world time of the change; <c>null</c> means "now".</summary>
        public DateTimeOffset? EventTime { get; set; }

        /// <summary>Origin of the change, e.g. <c>"user"</c>, <c>"agent:planner"</c>, <c>"connector:mqtt"</c>.</summary>
        public string Source { get; set; }
    }
}
