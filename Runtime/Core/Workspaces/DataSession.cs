using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Workspaces
{
    public enum SessionKind { User, Application, Agent }

    /// <summary>
    /// A runtime context for a user, an application instance or an agent (SPEC §4 Session, §11.1):
    /// who it is, which workspaces it has open, its temporary variables and the jobs it started.
    /// Ending it cancels its running jobs and forgets its variables; workspaces outlive it and can
    /// be opened again by another session.
    /// </summary>
    public sealed class DataSession : IDisposable
    {
        private readonly SessionCollection _owner;
        private readonly List<Workspace> _open = new List<Workspace>();
        private readonly List<DataJob> _jobs = new List<DataJob>();
        private Workspace _active;

        internal DataSession(SessionCollection owner, string user, SessionKind kind)
        {
            _owner = owner;
            Id = Guid.NewGuid().ToString("N");
            User = user;
            Kind = kind;
            Started = DateTimeOffset.UtcNow;
        }

        public string Id { get; }
        public string User { get; }
        public SessionKind Kind { get; }
        public DateTimeOffset Started { get; }
        public bool IsEnded { get; private set; }

        /// <summary>Temporary values of this session (not saved).</summary>
        public ConcurrentDictionary<string, object> Variables { get; } = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        public IReadOnlyList<Workspace> OpenWorkspaces { get { lock (_open) return _open.Where(w => !w.IsDisposed).ToList(); } }

        /// <summary>The workspace new work goes to; null means the root context.</summary>
        public Workspace Active
        {
            get { lock (_open) return _active != null && !_active.IsDisposed ? _active : null; }
            set
            {
                if (value != null) Open(value);
                lock (_open) _active = value;
            }
        }

        /// <summary>The context of the active workspace, or the root.</summary>
        public DataContext Context => Active?.Context ?? _owner.Root;

        public Workspace Open(string workspace) => Open(_owner.Root.Workspaces[workspace]);

        public Workspace Open(Workspace w)
        {
            ThrowIfEnded();
            lock (_open) if (!_open.Contains(w)) _open.Add(w);
            return w;
        }

        public void Close(Workspace w)
        {
            lock (_open) { _open.Remove(w); if (_active == w) _active = null; }
        }

        /// <summary>Runs an operator in the active context and tracks the job as this session's.</summary>
        public DataJob Run(string op, IReadOnlyDictionary<string, OperatorInput> inputs, IReadOnlyDictionary<string, object> parameters = null, ExecutionOptions options = null)
        {
            ThrowIfEnded();
            var job = Context.Jobs.Run(op, inputs, parameters, options);
            lock (_jobs) _jobs.Add(job);
            return job;
        }

        public IReadOnlyList<DataJob> Jobs { get { lock (_jobs) return _jobs.ToList(); } }

        private void ThrowIfEnded()
        {
            if (IsEnded) throw new ObjectDisposedException("session " + Id);
        }

        /// <summary>Ends the session: running jobs are cancelled, variables cleared, workspaces closed (not deleted).</summary>
        public void Dispose()
        {
            if (IsEnded) return;
            IsEnded = true;
            lock (_jobs) foreach (var j in _jobs.Where(j => j.Status == JobStatus.Running || j.Status == JobStatus.Queued)) j.Cancel();
            Variables.Clear();
            lock (_open) { _open.Clear(); _active = null; }
            _owner.Ended(this);
        }
    }

    /// <summary>The live sessions of a root context.</summary>
    public sealed class SessionCollection
    {
        private readonly List<DataSession> _sessions = new List<DataSession>();

        internal SessionCollection(DataContext root) { Root = root; }

        internal DataContext Root { get; }

        public DataSession Start(string user = null, SessionKind kind = SessionKind.User)
        {
            var s = new DataSession(this, user, kind);
            lock (_sessions) _sessions.Add(s);
            return s;
        }

        public IReadOnlyList<DataSession> All { get { lock (_sessions) return _sessions.ToList(); } }

        internal void Ended(DataSession s) { lock (_sessions) _sessions.Remove(s); }

        internal void EndAll()
        {
            foreach (var s in All) s.Dispose();
        }
    }
}
