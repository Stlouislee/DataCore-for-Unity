using System.Collections.Generic;
using Unity.Entities;

namespace AroAro.DataCore.Ecs
{
    /// <summary>
    /// Updates registered syncs of its world once per frame, in registration order (register a view
    /// sync before the selection syncs that use it). Syncs can also be updated by hand instead.
    /// </summary>
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    public partial class DataCoreEntitySyncSystem : SystemBase
    {
        private static readonly List<IEntitySync> Registered = new List<IEntitySync>();

        /// <summary>Updates <paramref name="sync"/> every frame in the system of <see cref="IEntitySync.World"/>.</summary>
        public static void Register(IEntitySync sync) { lock (Registered) if (!Registered.Contains(sync)) Registered.Add(sync); }

        public static bool Unregister(IEntitySync sync) { lock (Registered) return Registered.Remove(sync); }

        protected override void OnUpdate()
        {
            IEntitySync[] syncs;
            lock (Registered) syncs = Registered.ToArray();
            foreach (var s in syncs)
                if (s.World == World) s.Update();
        }
    }
}
