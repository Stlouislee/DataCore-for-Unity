#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Threading;

namespace AroAro.DataCore.Platform
{
    /// <summary>
    /// Gate for engine-specific raw queries (<c>ITabularDataset.ExecuteRaw</c>). Raw SQL bypasses
    /// validation, limits and portability (SPEC §7.2, §19 Query Safety), so it is off unless an
    /// application turns it on explicitly. Portable queries go through the query IR instead.
    /// </summary>
    public static class RawQueryPolicy
    {
        private static int _enabled;

        /// <summary>Whether raw queries may run. Default: false.</summary>
        public static bool Enabled
        {
            get => Volatile.Read(ref _enabled) != 0;
            set => Volatile.Write(ref _enabled, value ? 1 : 0);
        }

        /// <summary>Enables raw queries until the returned scope is disposed (tests, tools).</summary>
        public static IDisposable Allow()
        {
            bool previous = Enabled;
            Enabled = true;
            return new Restore(previous);
        }

        internal static void Demand()
        {
            if (!Enabled)
                throw new Model.CapabilityNotSupportedException("raw-query",
                    "raw SQL is disabled by default; use the query IR (context.Queries), or set RawQueryPolicy.Enabled = true deliberately.");
        }

        private sealed class Restore : IDisposable
        {
            private readonly bool _previous;
            public Restore(bool previous) { _previous = previous; }
            public void Dispose() => Enabled = _previous;
        }
    }
}
