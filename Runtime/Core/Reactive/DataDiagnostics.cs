using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Reactive
{
    /// <summary>A structured diagnostic event (SPEC §3 Observability).</summary>
    public sealed class DiagnosticEvent
    {
        internal DiagnosticEvent(DateTimeOffset at, string category, string message, string subject)
        {
            At = at;
            Category = category;
            Message = message;
            Subject = subject;
        }

        public DateTimeOffset At { get; }

        /// <summary><c>query</c>, <c>view</c>, <c>commit</c>, …</summary>
        public string Category { get; }
        public string Message { get; }

        /// <summary>What it is about (view name, dataset, …).</summary>
        public string Subject { get; }

        public override string ToString() => $"{At:HH:mm:ss.fff} [{Category}] {Subject}: {Message}";
    }

    /// <summary>A point-in-time summary of a view, for monitors and agents.</summary>
    public sealed class ViewStatus
    {
        public string Name { get; internal set; }
        public ViewState State { get; internal set; }
        public long OutputVersion { get; internal set; }
        public int Rows { get; internal set; }
        public int Subscribers { get; internal set; }
        public long ComputeCount { get; internal set; }
        public TimeSpan LastDuration { get; internal set; }
        public long EstimatedBytes { get; internal set; }
        public bool IsStale { get; internal set; }
        public IReadOnlyCollection<string> Dependencies { get; internal set; }
    }

    /// <summary>
    /// Runtime observability of a context (SPEC §3 Observability, §16 Runtime Monitor, §15.1
    /// Monitoring): counters, view states, cache size and a bounded log of structured events.
    /// </summary>
    public sealed class DataDiagnostics
    {
        private readonly DataContext _context;
        private readonly object _sync = new object();
        private readonly Queue<DiagnosticEvent> _events = new Queue<DiagnosticEvent>();
        private long _queries;
        private long _queryTicks;
        private long _rowsScanned;

        internal DataDiagnostics(DataContext context) { _context = context; }

        /// <summary>How many events are kept. Default 500.</summary>
        public int Capacity { get; set; } = 500;

        /// <summary>Raised for every event (for live monitors).</summary>
        public event Action<DiagnosticEvent> EventRecorded;

        public long QueriesExecuted => Interlocked.Read(ref _queries);
        public TimeSpan QueryTime => TimeSpan.FromTicks(Interlocked.Read(ref _queryTicks));
        public long RowsScanned => Interlocked.Read(ref _rowsScanned);

        public IReadOnlyList<DiagnosticEvent> Events { get { lock (_sync) return _events.ToList(); } }

        public void Record(string category, string message, string subject = null)
        {
            var e = new DiagnosticEvent(DateTimeOffset.UtcNow, category, message, subject);
            lock (_sync)
            {
                _events.Enqueue(e);
                while (_events.Count > Math.Max(1, Capacity)) _events.Dequeue();
            }
            EventRecorded?.Invoke(e);
        }

        internal void QueryExecuted(TimeSpan elapsed, long scanned, int rows, string summary)
        {
            Interlocked.Increment(ref _queries);
            Interlocked.Add(ref _queryTicks, elapsed.Ticks);
            Interlocked.Add(ref _rowsScanned, scanned);
            Record("query", $"{rows} rows, {scanned} scanned, {elapsed.TotalMilliseconds:0.#} ms", summary);
        }

        /// <summary>Current state of every view.</summary>
        public IReadOnlyList<ViewStatus> Views()
            => _context.Views.All.Select(v => new ViewStatus
            {
                Name = v.Name,
                State = v.State,
                OutputVersion = v.OutputVersion,
                Rows = v.Computation.Result?.Count ?? 0,
                Subscribers = v.SubscriberCount,
                ComputeCount = v.Computation.ComputeCount,
                LastDuration = v.Computation.LastDuration,
                EstimatedBytes = v.Computation.EstimatedBytes,
                IsStale = v.IsStale,
                Dependencies = v.Dependencies
            }).ToList();

        public int ChangeSubscribers => _context.Changes.SubscriberCount;
        public long CachedResultBytes => _context.Views.CachedBytes;
        public int PendingFrameWork => DataCoreFrameLoop.Pending;
        public TimeSpan LastFrameTime => DataCoreFrameLoop.LastFrameTime;
    }
}
