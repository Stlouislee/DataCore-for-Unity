using System;
using System.Collections.Generic;
using System.Text;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// Secrets from environment variables (CI, servers, batch mode). A key maps to <c>prefix + KEY</c>: ASCII letters
    /// and digits upper-cased, every other character <c>_</c> — so <c>orders-api</c> is read from
    /// <c>DATACORE_SECRET_ORDERS_API</c>. Because of that normalization, different keys can map to one variable
    /// (<c>orders-api</c>, <c>Orders.API</c>, <c>orders_api</c>): this store refuses a key whose variable another key already
    /// used in this store (<see cref="InvalidOperationException"/>), so two connections cannot silently share a secret.
    /// <see cref="Set"/> keeps a value for this process only (it never writes the environment or a file);
    /// such values take precedence over the environment until removed.
    /// </summary>
    public sealed class EnvironmentCredentialStore : ICredentialStore
    {
        public const string DefaultPrefix = "DATACORE_SECRET_";
        private readonly Dictionary<string, string> _overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _keyOfVariable = new Dictionary<string, string>(StringComparer.Ordinal);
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

        /// <summary>The variable of a key, refusing a key that collides with another key already used here.</summary>
        private string Claim(string key)
        {
            var variable = VariableFor(key);
            lock (_keyOfVariable)
            {
                if (_keyOfVariable.TryGetValue(variable, out var other) && other != key)
                    throw new InvalidOperationException($"Credential keys '{other}' and '{key}' both map to the environment variable {variable}; rename one.");
                _keyOfVariable[variable] = key;
            }
            return variable;
        }

        public bool TryGet(string key, out string secret)
        {
            secret = null;
            if (string.IsNullOrEmpty(key)) return false;
            var variable = Claim(key);
            lock (_overrides) if (_overrides.TryGetValue(key, out secret)) return true;
            secret = _read(variable);
            return !string.IsNullOrEmpty(secret);
        }

        public void Set(string key, string secret)
        {
            Claim(key);
            lock (_overrides) _overrides[key] = secret;
        }

        public bool Remove(string key) { if (string.IsNullOrEmpty(key)) return false; lock (_overrides) return _overrides.Remove(key); }
    }
}
