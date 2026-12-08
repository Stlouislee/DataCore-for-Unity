using System;
using System.Collections.Generic;
using System.Text;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// Secrets from environment variables (CI, servers, batch mode): the key <c>orders-api</c> is read from
    /// <c>DATACORE_SECRET_ORDERS_API</c> (prefix + key in upper case, other characters as <c>_</c>).
    /// <see cref="Set"/> keeps a value for this process only (it never writes the environment or a file);
    /// such values take precedence over the environment until removed.
    /// </summary>
    public sealed class EnvironmentCredentialStore : ICredentialStore
    {
        public const string DefaultPrefix = "DATACORE_SECRET_";
        private readonly Dictionary<string, string> _overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Func<string, string> _read;

        public EnvironmentCredentialStore(string prefix = DefaultPrefix) : this(prefix, Environment.GetEnvironmentVariable) { }

        /// <summary>A store over any variable source (tests, a parsed <c>.env</c> file kept out of the repository).</summary>
        public EnvironmentCredentialStore(string prefix, Func<string, string> read)
        {
            Prefix = prefix ?? "";
            _read = read ?? throw new ArgumentNullException(nameof(read));
        }

        public string Prefix { get; }

        /// <summary>The variable that holds <paramref name="key"/>.</summary>
        public string VariableFor(string key)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A credential key is required.", nameof(key));
            var sb = new StringBuilder(Prefix);
            foreach (var ch in key) sb.Append(ch < 128 && char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_');
            return sb.ToString();
        }

        public bool TryGet(string key, out string secret)
        {
            lock (_overrides) if (_overrides.TryGetValue(key ?? "", out secret)) return true;
            secret = _read(VariableFor(key));
            return !string.IsNullOrEmpty(secret);
        }

        public void Set(string key, string secret)
        {
            VariableFor(key);   // validates the key
            lock (_overrides) _overrides[key] = secret;
        }

        public bool Remove(string key) { lock (_overrides) return _overrides.Remove(key ?? ""); }
    }
}
