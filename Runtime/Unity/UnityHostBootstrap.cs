using AroAro.DataCore.Events;
using AroAro.DataCore.Platform;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Connects the engine-independent Core to Unity: console logging, the persistent data path,
    /// focus/quit notifications and the main-thread dispatcher.
    /// </summary>
    internal static class UnityHostBootstrap
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Install()
        {
            DataCoreLog.SetSink(Write, Debug.LogException);
            DataCoreHost.PersistentDataPath = Application.persistentDataPath;
#if UNITY_WEBGL && !UNITY_EDITOR
            DataCoreScheduler.UseInline();
#endif
            DataCoreMainThread.RethrowUnhandled = false;
            DataCoreMainThread.Capture();

            Application.focusChanged -= OnFocusChanged;
            Application.focusChanged += OnFocusChanged;
            Application.quitting -= DataCoreHost.NotifyQuitting;
            Application.quitting += DataCoreHost.NotifyQuitting;
        }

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
