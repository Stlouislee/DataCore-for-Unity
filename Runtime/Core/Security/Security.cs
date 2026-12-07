using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Security
{
    /// <summary>Who is acting (SPEC §19 Authentication): a user, an app or an agent, with roles and claims.</summary>
    public sealed class DataPrincipal
    {
        public DataPrincipal(string id, IEnumerable<string> roles = null, IReadOnlyDictionary<string, string> claims = null, string name = null)
        {
            Id = string.IsNullOrEmpty(id) ? throw new ArgumentException("A principal needs an id.", nameof(id)) : id;
            Name = name ?? id;
            Roles = new HashSet<string>(roles ?? Array.Empty<string>(), StringComparer.Ordinal);
            Claims = claims ?? new Dictionary<string, string>();
        }

        public string Id { get; }
        public string Name { get; }
        public IReadOnlyCollection<string> Roles { get; }
        public IReadOnlyDictionary<string, string> Claims { get; }
        public bool IsInRole(string role) => ((HashSet<string>)Roles).Contains(role);

        /// <summary>The app itself, when nobody signed in (policies decide what it may do).</summary>
        public static readonly DataPrincipal Application = new DataPrincipal("application", new[] { "application" });

        /// <summary>An unauthenticated caller of a service.</summary>
        public static readonly DataPrincipal Anonymous = new DataPrincipal("anonymous", new[] { "anonymous" });
        public override string ToString() => Id;
    }

    /// <summary>Turns a credential (token, API key …) into a principal (SPEC §19: 对接应用或外部身份).</summary>
    public interface IIdentityProvider
    {
        /// <summary>The principal, or null when the credential is not valid.</summary>
        DataPrincipal Authenticate(string credential);
    }

    public enum DataAction
    {
        Read, ReadSensitive, Write, Create, Drop, Export,
        /// <summary>Run an operator.</summary>
        Execute,
        /// <summary>Write to an external source (SPEC §19 写回).</summary>
        WriteBack,
        /// <summary>Fork, merge, publish, remove workspaces.</summary>
        ManageWorkspace
    }

    public sealed class AccessRequest
    {
        internal AccessRequest(DataPrincipal principal, DataAction action, string kind, string resource, string field = null)
        {
            Principal = principal; Action = action; Kind = kind; Resource = resource; Field = field;
        }
        public DataPrincipal Principal { get; }
        public DataAction Action { get; }

        /// <summary><c>dataset</c>, <c>operator</c>, <c>source</c>, <c>workspace</c>.</summary>
        public string Kind { get; }
        public string Resource { get; }
        public string Field { get; }
        public override string ToString() => $"{Principal} {Action} {Kind}:{Resource}{(Field != null ? "." + Field : "")}";
    }

    public sealed class AccessDecision
    {
        public static readonly AccessDecision Allow = new AccessDecision(true, null);
        public static AccessDecision Deny(string reason) => new AccessDecision(false, reason);
        private AccessDecision(bool allowed, string reason) { Allowed = allowed; Reason = reason; }
        public bool Allowed { get; }
        public string Reason { get; }
    }

    /// <summary>
    /// Authorization (SPEC §19, §20 <c>IPolicyProvider</c>): datasets, fields, operations and workspaces.
    /// Every registered policy must allow an action; with none registered everything is allowed.
    /// </summary>
    public interface IPolicyProvider
    {
        AccessDecision Authorize(AccessRequest request);
    }

    /// <summary>An action refused by policy (locally, or reported by a server).</summary>
    public sealed class AccessDeniedException : DataCoreException
    {
        public AccessDeniedException(string message, AccessRequest request = null) : base(message) { Request = request; }
        public AccessRequest Request { get; }
        public override string Code => "access_denied";
    }

    public sealed class AuditEntry
    {
        internal AuditEntry(DateTimeOffset at, string principal, DataAction action, string kind, string resource, string field, bool allowed, string detail)
        {
            At = at; Principal = principal; Action = action; Kind = kind; Resource = resource; Field = field; Allowed = allowed; Detail = detail;
        }
        public DateTimeOffset At { get; }
        public string Principal { get; }
        public DataAction Action { get; }
        public string Kind { get; }
        public string Resource { get; }
        public string Field { get; }
        public bool Allowed { get; }
        public string Detail { get; }
        public override string ToString() => $"{At:u} {Principal} {(Allowed ? "did" : "was refused")} {Action} {Kind}:{Resource}{(Field != null ? "." + Field : "")} {Detail}";
    }

    /// <summary>
    /// Security of a context (SPEC §19): the acting principal (per call flow), policies, sensitive-field
    /// masking, operator trust and an audit log of writes, exports, write-backs, operator runs and
    /// refusals. The client is not the final trust boundary for remote data: servers must authorize
    /// independently (the gateway passes the caller's credential on).
    /// </summary>
    public sealed class DataSecurity
    {
        private readonly DataContext _context;
        private readonly List<IPolicyProvider> _policies = new List<IPolicyProvider>();
        private readonly AsyncLocal<DataPrincipal> _current = new AsyncLocal<DataPrincipal>();
        private readonly List<AuditEntry> _audit = new List<AuditEntry>();
        private readonly HashSet<string> _trusted = new HashSet<string>(StringComparer.Ordinal);

        internal DataSecurity(DataContext context) { _context = context; }

        private DataSecurity _parent;

        /// <summary>
        /// A workspace context shares its base's security: the same acting principal, policies, isolation
        /// rules and audit log — data copied into a workspace keeps the rules it had (SPEC §19).
        /// </summary>
        internal void InheritFrom(DataSecurity parent) { _parent = parent; }

        public IIdentityProvider IdentityProvider { get; set; }

        /// <summary>The principal for code that did not say who it acts for.</summary>
        public DataPrincipal DefaultPrincipal { get; set; } = DataPrincipal.Application;

        public DataPrincipal Current => _parent != null ? _parent.Current : _current.Value ?? DefaultPrincipal;

        /// <summary>Acts as <paramref name="principal"/> for the rest of this call flow (dispose to return).</summary>
        public IDisposable As(DataPrincipal principal)
        {
            if (_parent != null) return _parent.As(principal);
            var previous = _current.Value;
            _current.Value = principal ?? throw new ArgumentNullException(nameof(principal));
            return new Scope(() => _current.Value = previous);
        }

        /// <summary>Authenticates a credential with the identity provider and acts as the principal.</summary>
        public IDisposable SignIn(string credential)
        {
            var p = (IdentityProvider ?? throw new InvalidOperationException("No identity provider is configured.")).Authenticate(credential)
                ?? throw new AccessDeniedException("The credential was not accepted.");
            return As(p);
        }

        public void AddPolicy(IPolicyProvider policy)
        {
            lock (_policies) _policies.Add(policy ?? throw new ArgumentNullException(nameof(policy)));
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Policy, policy.GetType().Name + "#" + Guid.NewGuid().ToString("N").Substring(0, 6), "1.0.0"), policy);
        }

        public bool HasPolicies { get { lock (_policies) return _policies.Count > 0 || (_parent?.HasPolicies ?? false); } }

        /// <summary>
        /// Operators that may run in this process. When set (non-empty), any other operator must run on an
        /// isolated backend (SPEC §19: 未受信任的算子只能经隔离 Provider 执行); built-ins are always trusted.
        /// </summary>
        public bool RequireIsolationForUntrusted { get => _requireIsolation || (_parent?.RequireIsolationForUntrusted ?? false); set => _requireIsolation = value; }
        private bool _requireIsolation;
        public void Trust(string operatorName) { lock (_trusted) _trusted.Add(operatorName); }
        public bool IsTrusted(string operatorName, bool builtIn)
        {
            if (builtIn) return true;
            lock (_trusted) if (_trusted.Contains(operatorName)) return true;
            return _parent?.IsTrusted(operatorName, false) ?? false;
        }

        public AccessDecision Decide(DataAction action, string kind, string resource, string field = null)
        {
            List<IPolicyProvider> ps;
            lock (_policies) ps = _policies.ToList();
            var req = new AccessRequest(Current, action, kind, resource, field);
            foreach (var p in ps)
            {
                var d = p.Authorize(req);
                if (!d.Allowed) return d;
            }
            return _parent?.Decide(action, kind, resource, field) ?? AccessDecision.Allow;
        }

        /// <summary>Throws <see cref="AccessDeniedException"/> unless every policy allows; refusals (and audited actions) are logged.</summary>
        public void Demand(DataAction action, string kind, string resource, string field = null, bool audit = false)
        {
            var d = Decide(action, kind, resource, field);
            if (!d.Allowed)
            {
                Audit(action, kind, resource, field, false, d.Reason);
                throw new AccessDeniedException($"{Current} may not {action} {kind} '{resource}'{(field != null ? " field '" + field + "'" : "")}: {d.Reason}",
                    new AccessRequest(Current, action, kind, resource, field));
            }
            if (audit) Audit(action, kind, resource, field, true, null);
        }

        public bool Allows(DataAction action, string kind, string resource, string field = null) => Decide(action, kind, resource, field).Allowed;

        // ── Audit (SPEC §19 审计日志) ───────────────────────────────

        public int AuditCapacity { get; set; } = 100_000;
        public event Action<AuditEntry> Audited;

        public void Audit(DataAction action, string kind, string resource, string field, bool allowed, string detail)
        {
            if (_parent != null) { _parent.Audit(action, kind, "[" + _context.Name + "] " + resource, field, allowed, detail); return; }
            var e = new AuditEntry(DateTimeOffset.UtcNow, Current.Id, action, kind, resource, field, allowed, detail);
            lock (_audit)
            {
                _audit.Add(e);
                if (_audit.Count > AuditCapacity) _audit.RemoveAt(0);
            }
            Audited?.Invoke(e);
        }

        public IReadOnlyList<AuditEntry> AuditLog { get { lock (_audit) return _audit.ToList(); } }

        /// <summary>Copies the audit log into a table (query it like any data).</summary>
        public DataTable ExportAudit(string dataset = "_audit")
        {
            var schema = Schema.Builder().Add(new Field("at", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Add("principal", DataType.String).Add("action", DataType.String)
                .Add("kind", DataType.String).Add("resource", DataType.String).Add("field", DataType.String).Add("allowed", DataType.Bool).Add("detail", DataType.String).Build();
            var entries = AuditLog;
            // As the caller: copying the log out needs the same rights as creating and writing that table.
            var t = _context.Datasets.TryGet(dataset, out var d) ? (DataTable)d : _context.Datasets.CreateTable(dataset, schema, "Audit log");
            t.Replace(entries.Select(e => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["at"] = e.At, ["principal"] = e.Principal, ["action"] = e.Action.ToString(), ["kind"] = e.Kind, ["resource"] = e.Resource,
                ["field"] = e.Field, ["allowed"] = e.Allowed, ["detail"] = e.Detail
            }));
            return t;
        }

        /// <summary>Sensitive fields of a schema that the current principal may not read (they are masked).</summary>
        internal HashSet<string> MaskedFields(string dataset, Schema schema)
        {
            var masked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in schema.Fields.Where(f => f.HasRole(FieldRoles.Sensitive)))
                if (!Allows(DataAction.ReadSensitive, "dataset", dataset, f.Name)) masked.Add(f.Name);
            return masked;
        }

        private sealed class Scope : IDisposable
        {
            private Action _undo;
            public Scope(Action undo) { _undo = undo; }
            public void Dispose() { Interlocked.Exchange(ref _undo, null)?.Invoke(); }
        }
    }

    /// <summary>A role-based policy: rules grant actions on resources to roles; anything not granted is refused.</summary>
    public sealed class RolePolicy : IPolicyProvider
    {
        private readonly List<(string Role, DataAction Action, string Kind, string Resource, string Field)> _grants = new List<(string, DataAction, string, string, string)>();

        /// <summary>Grants <paramref name="action"/> on resources matching <paramref name="resource"/> (<c>*</c> = all; <c>prefix*</c>) to a role.</summary>
        public RolePolicy Grant(string role, DataAction action, string kind = "*", string resource = "*", string field = "*")
        {
            _grants.Add((role, action, kind, resource, field));
            return this;
        }

        public RolePolicy GrantAll(string role, string kind = "*", string resource = "*")
        {
            foreach (DataAction a in Enum.GetValues(typeof(DataAction))) Grant(role, a, kind, resource);
            return this;
        }

        private static bool Match(string pattern, string value) => pattern == "*" || value == null && pattern == "*"
            || (pattern.EndsWith("*") ? (value ?? "").StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.Ordinal) : pattern == value);

        public AccessDecision Authorize(AccessRequest r)
            => _grants.Any(g => r.Principal.IsInRole(g.Role) && g.Action == r.Action && Match(g.Kind, r.Kind) && Match(g.Resource, r.Resource) && (r.Field == null || Match(g.Field, r.Field)))
                ? AccessDecision.Allow : AccessDecision.Deny($"no role of {r.Principal} is granted {r.Action}");
    }

    /// <summary>A static token → principal map (tests, local tools, simple deployments).</summary>
    public sealed class TokenIdentityProvider : IIdentityProvider
    {
        private readonly Dictionary<string, DataPrincipal> _tokens = new Dictionary<string, DataPrincipal>(StringComparer.Ordinal);
        public TokenIdentityProvider Add(string token, DataPrincipal principal) { _tokens[token] = principal; return this; }
        public DataPrincipal Authenticate(string credential)
        {
            if (credential == null) return null;
            if (credential.StartsWith("Bearer ", StringComparison.Ordinal)) credential = credential.Substring(7);
            return _tokens.TryGetValue(credential, out var p) ? p : null;
        }
    }
}

namespace AroAro.DataCore.Security
{
    /// <summary>Replaces values of fields the caller may not read with nothing (null).</summary>
    internal static class Masking
    {
        public static DataRecord Mask(DataRecord r, HashSet<string> masked)
        {
            var values = r.CopyValues();
            for (int i = 0; i < values.Length; i++) if (masked.Contains(r.Schema.Fields[i].Name)) values[i] = null;
            return new DataRecord(r.Schema, r.Key, values);
        }
    }
}
