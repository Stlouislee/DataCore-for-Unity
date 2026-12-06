using System;

namespace AroAro.DataCore.Model
{
    /// <summary>Base class for errors DataCore reports deliberately (as opposed to bugs).</summary>
    public abstract class DataCoreException : Exception
    {
        protected DataCoreException(string message, Exception inner = null) : base(message, inner) { }

        /// <summary>Stable machine-readable category, e.g. <c>constraint_violation</c>.</summary>
        public abstract string Code { get; }
    }

    /// <summary>A write would break a schema constraint (key, uniqueness, nullability, type).</summary>
    public sealed class ConstraintViolationException : DataCoreException
    {
        public ConstraintViolationException(string dataset, string field, string message)
            : base($"{dataset}{(field != null ? "." + field : "")}: {message}")
        {
            Dataset = dataset;
            Field = field;
        }

        public string Dataset { get; }
        public string Field { get; }
        public override string Code => "constraint_violation";
    }

    /// <summary>A transaction was based on a version that another commit has since replaced.</summary>
    public sealed class DataConflictException : DataCoreException
    {
        public DataConflictException(string dataset, long expectedVersion, long actualVersion)
            : base($"'{dataset}' changed while the transaction was open (expected v{expectedVersion}, now v{actualVersion}). Nothing was committed.")
        {
            Dataset = dataset;
            ExpectedVersion = expectedVersion;
            ActualVersion = actualVersion;
        }

        public string Dataset { get; }
        public long ExpectedVersion { get; }
        public long ActualVersion { get; }
        public override string Code => "version_conflict";
    }

    /// <summary>The requested capability is not available here (platform, provider or connector).</summary>
    public sealed class CapabilityNotSupportedException : DataCoreException
    {
        public CapabilityNotSupportedException(string capability, string reason)
            : base($"Capability '{capability}' is not supported: {reason}")
        {
            Capability = capability;
        }

        public string Capability { get; }
        public override string Code => "capability_not_supported";
    }

    /// <summary>No dataset (or other catalog resource) with the given name exists.</summary>
    public sealed class ResourceNotFoundException : DataCoreException
    {
        public ResourceNotFoundException(string kind, string name)
            : base($"No {kind} named '{name}'.")
        {
            Kind = kind;
            Name = name;
        }

        public string Kind { get; }
        public string Name { get; }
        public override string Code => "not_found";
    }

    /// <summary>Persisting a commit failed; in-memory state was left unchanged.</summary>
    public sealed class StorageException : DataCoreException
    {
        public StorageException(string message, Exception inner = null) : base(message, inner) { }
        public override string Code => "storage_error";
    }
}
