using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Entities;
using UnityEngine;

namespace AroAro.DataCore.Ecs
{
    /// <summary>
    /// Updates the syncs registered for its world once per frame, in registration order (register a
    /// view sync before the selection syncs that use it). A sync that throws is logged and does not stop
    /// the others; disposed syncs are dropped. Registrations of a world end when the system is destroyed
    /// with it, and all of them on domain reload or entering play mode. Syncs can also be updated by hand.
    /// </summary>
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    public partial class DataCoreEntitySyncSystem : SystemBase
    {
        private static readonly Dictionary<World, List<IEntitySync>> Registered = new Dictionary<World, List<IEntitySync>>();

        /// <summary>Updates <paramref name="sync"/> every frame in the system of <see cref="IEntitySync.World"/>.</summary>
        public static void Register(IEntitySync sync)
        {
            if (sync == null) throw new ArgumentNullException(nameof(sync));
            if (sync.IsDisposed) throw new ObjectDisposedException(sync.GetType().Name, "A disposed sync cannot be registered.");
            if (sync.World == null || !sync.World.IsCreated) throw new InvalidOperationException("The sync's world no longer exists.");
            lock (Registered)
            {
                foreach (var w in Registered.Keys.Where(w => !w.IsCreated).ToList()) Registered.Remove(w);
                if (!Registered.TryGetValue(sync.World, out var list)) Registered[sync.World] = list = new List<IEntitySync>();
                if (!list.Contains(sync)) list.Add(sync);
            }
        }

        public static bool Unregister(IEntitySync sync)
        {
            if (sync == null) return false;
            lock (Registered)
            {
                bool removed = false;
                foreach (var list in Registered.Values) removed |= list.Remove(sync);
                return removed;
            }
        }

        /// <summary>Syncs registered for <paramref name="world"/>.</summary>
        public static int RegisteredCount(World world)
        {
            lock (Registered) return world != null && Registered.TryGetValue(world, out var list) ? list.Count : 0;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetRegistrations() { lock (Registered) Registered.Clear(); }

        protected override void OnUpdate()
        {
            IEntitySync[] syncs;
            lock (Registered)
            {
                if (!Registered.TryGetValue(World, out var list)) return;
                list.RemoveAll(s => s.IsDisposed);
                syncs = list.ToArray();
            }
            foreach (var s in syncs)
            {
                if (s.IsDisposed) continue;
                try { s.Update(); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }

        protected override void OnDestroy()
        {
            lock (Registered) Registered.Remove(World);
        }
    }
}
