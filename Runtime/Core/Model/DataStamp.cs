using System.Threading;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// Process-wide, strictly increasing stamps for every input a view can depend on (dataset
    /// commits, parameter and selection changes, view results, identity mappings). Unlike
    /// per-object versions, a stamp is never reused — not even by an object deleted and created
    /// again under the same name — so "same stamp" always means "same state".
    /// </summary>
    public static class DataStamp
    {
        private static long _last;

        public static long Next() => Interlocked.Increment(ref _last);
    }
}
