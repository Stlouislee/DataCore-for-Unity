using AroAro.DataCore.Events;
using AroAro.DataCore.Platform;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Connects the engine-independent Core to Unity: console logging, the persistent data path,
    /// focus/quit notifications, exception policy and the main-thread dispatcher.
    /// </summary>
    /// <remarks>
    /// Host services are installed both when the editor loads scripts (edit mode, editor windows,
    /// EditMode tests) and when the player starts; the main thread is captured only at runtime,
    /// where a player loop exists to pump posted callbacks.
    /// Code that creates stores in its own <c>SubsystemRegistration</c> callback may run before
    /// this one; call <see cref="InstallHost"/> first in that case.
    /// </remarks>
    public static class UnityHostBootstrap
    {
        private static bool _hostInstalled;

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void InstallInEditor() => InstallHost();
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void InstallAtRuntime()
        {
            InstallHost();
#if UNITY_WEBGL && !UNITY_EDITOR
            DataCoreScheduler.UseInline();
            InsertTimerPump();
#endif
            DataCoreMainThread.Capture();
        }

        /// <summary>Routes Core logging, paths and lifecycle events to Unity. Idempotent.</summary>
        public static void InstallHost()
        {
            DataCoreLog.SetSink(Write, Debug.LogException);
            DataCoreHost.PersistentDataPath = Application.persistentDataPath;
            DataCoreMainThread.RethrowUnhandled = false;
            if (_hostInstalled) return;
            _hostInstalled = true;
            Application.focusChanged += OnFocusChanged;
            Application.quitting += DataCoreHost.NotifyQuitting;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.quitting += DataCoreHost.NotifyQuitting;
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private struct DataCoreTimerPump { }

        /// <summary>Without threads, DataCore timers fire from the player loop.</summary>
        private static void InsertTimerPump()
        {
            var loop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != typeof(UnityEngine.PlayerLoop.Update)) continue;
                var update = loop.subSystemList[i];
                var systems = new System.Collections.Generic.List<UnityEngine.LowLevel.PlayerLoopSystem>(update.subSystemList ?? new UnityEngine.LowLevel.PlayerLoopSystem[0]);
                if (systems.Exists(s => s.type == typeof(DataCoreTimerPump))) return;
                systems.Add(new UnityEngine.LowLevel.PlayerLoopSystem
                {
                    type = typeof(DataCoreTimerPump),
                    updateDelegate = DataCoreScheduler.PumpTimers
                });
                update.subSystemList = systems.ToArray();
                loop.subSystemList[i] = update;
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(loop);
                return;
            }
        }
#endif

        private static void OnFocusChanged(bool hasFocus)
        {
            if (!hasFocus) DataCoreHost.NotifySuspending();
        }

        private static void Write(LogLevel level, string message)
        {
            switch (level)
            {
                case LogLevel.Error: Debug.LogError(message); break;
                case LogLevel.Warning: Debug.LogWarning(message); break;
                default: Debug.Log(message); break;
            }
        }
    }
}
