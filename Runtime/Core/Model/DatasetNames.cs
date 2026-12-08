using System;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// Which dataset names are special. <b>Hidden</b> datasets (any name starting with <c>_</c>, such as an exported
    /// <c>_audit</c> table) are left out of captured definitions and of content loaded as a seed. <b>Internal</b> datasets
    /// (<see cref="InternalPrefix"/>, e.g. the seed records <c>_datacore_seed</c>) are DataCore's own bookkeeping: they
    /// are not saved or packed (unless <c>ProjectSaveOptions.IncludeInternal</c>), not listed in the catalog, the editor
    /// or agent tools, and cannot be written, created or dropped through the public API.
    /// </summary>
    public static class DatasetNames
    {
        public const string InternalPrefix = "_datacore_";

        public static bool IsInternal(string name) => name != null && name.StartsWith(InternalPrefix, StringComparison.Ordinal);

        public static bool IsHidden(string name) => name != null && name.StartsWith("_", StringComparison.Ordinal);
    }

    /// <summary>Lets DataCore's own code write internal datasets on this thread (synchronous regions only).</summary>
    internal static class InternalDatasets
    {
        [ThreadStatic] private static int _depth;

        public static bool Allowed => _depth > 0;

        public static IDisposable Allow() { _depth++; return new Exit(); }

        public static void Check(string name, string what)
        {
            if (!Allowed && DatasetNames.IsInternal(name))
                throw new Security.AccessDeniedException($"'{name}' is an internal DataCore dataset; it cannot be {what} directly.");
        }

        private sealed class Exit : IDisposable
        {
            private bool _done;
            public void Dispose() { if (!_done) { _done = true; _depth--; } }
        }
    }
}
