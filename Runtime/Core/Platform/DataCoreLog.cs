using System;

namespace AroAro.DataCore.Platform
{
    /// <summary>Severity of a <see cref="DataCoreLog"/> message.</summary>
    public enum LogLevel
    {
        Info,
        Warning,
        Error
    }

    /// <summary>
    /// Logging entry point for code that must not depend on UnityEngine.
    /// </summary>
    /// <remarks>
    /// Core and provider assemblies write here; the host decides where messages go. The Unity
    /// integration routes them to the Unity console at startup. Without a host (tests, servers,
    /// command-line tools) warnings and errors go to standard error.
    /// </remarks>
    public static class DataCoreLog
    {
        private static volatile Action<LogLevel, string> _sink = DefaultSink;
        private static volatile Action<Exception> _exceptionSink = DefaultExceptionSink;

        /// <summary>Replaces the message sink. Pass <c>null</c> to restore the default.</summary>
        public static void SetSink(Action<LogLevel, string> sink, Action<Exception> exceptionSink = null)
        {
            _sink = sink ?? DefaultSink;
            _exceptionSink = exceptionSink ?? DefaultExceptionSink;
        }

        public static void Info(string message) => Write(LogLevel.Info, message);

        public static void Warning(string message) => Write(LogLevel.Warning, message);

        public static void Error(string message) => Write(LogLevel.Error, message);

        public static void Exception(Exception exception)
        {
            if (exception == null) return;
            try { _exceptionSink(exception); }
            catch { /* a broken sink must never take the caller down */ }
        }

        private static void Write(LogLevel level, string message)
        {
            try { _sink(level, message); }
            catch { /* a broken sink must never take the caller down */ }
        }

        private static void DefaultSink(LogLevel level, string message)
        {
            if (level == LogLevel.Info) return;
            Console.Error.WriteLine($"[DataCore] {level}: {message}");
        }

        private static void DefaultExceptionSink(Exception exception)
            => Console.Error.WriteLine($"[DataCore] Exception: {exception}");
    }
}
