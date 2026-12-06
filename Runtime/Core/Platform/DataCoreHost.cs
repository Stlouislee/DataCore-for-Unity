using System;
using System.Threading;

namespace AroAro.DataCore.Platform
{
    /// <summary>
    /// What Core needs to know about the process it runs in, without depending on any engine.
    /// </summary>
    /// <remarks>
    /// The Unity integration fills this in at startup (persistent data path, focus and quit
    /// notifications). Other hosts can set it themselves; the defaults suit tests and servers.
    /// </remarks>
    public static class DataCoreHost
    {
        private static string _persistentDataPath;

        /// <summary>
        /// Directory for data that must survive restarts. Relative database paths resolve against
        /// it. Defaults to the process's current directory when no host has set it.
        /// </summary>
        public static string PersistentDataPath
        {
            get => Volatile.Read(ref _persistentDataPath) ?? Environment.CurrentDirectory;
            set => Volatile.Write(ref _persistentDataPath, value);
        }

        /// <summary>
        /// Raised when the application loses focus or is suspended — the last moment buffered
        /// state is reliably written on mobile platforms.
        /// </summary>
        public static event Action Suspending;

        /// <summary>Raised when the application is about to quit.</summary>
        public static event Action Quitting;

        /// <summary>Called by the host when the application loses focus or is suspended.</summary>
        public static void NotifySuspending() => Raise(Suspending);

        /// <summary>Called by the host when the application is about to quit.</summary>
        public static void NotifyQuitting() => Raise(Quitting);

        private static void Raise(Action handlers)
        {
            if (handlers == null) return;
            foreach (Action handler in handlers.GetInvocationList())
            {
                try { handler(); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }
        }
    }
}
