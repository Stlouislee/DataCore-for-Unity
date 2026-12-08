using System;
using System.Security.Cryptography;
using System.Text;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>
    /// Connection secrets entered in the editor, kept in this user's <see cref="EditorPrefs"/> under a key that
    /// includes a hash of the project path (DX K11): they survive domain reloads and editor restarts, and are never
    /// written to <c>Assets/</c>, <c>ProjectSettings/</c>, projects or definitions — those hold only the credential key.
    /// Installed as the editor platform's store (<see cref="UnityHostBootstrap.Credentials"/>), so the Studio and play
    /// mode in the editor read them. EditorPrefs are not encrypted: use it for development secrets only.
    /// </summary>
    public sealed class EditorCredentialStore : ICredentialStore
    {
        public EditorCredentialStore(string projectPath = null)
        {
            Prefix = "AroAro.DataCore.Credentials." + Hash(projectPath ?? Application.dataPath) + ".";
        }

        /// <summary>The EditorPrefs key prefix of this project's secrets.</summary>
        public string Prefix { get; }

        public bool TryGet(string key, out string secret)
        {
            secret = null;
            if (string.IsNullOrEmpty(key) || !EditorPrefs.HasKey(Prefix + key)) return false;
            secret = EditorPrefs.GetString(Prefix + key);
            return true;
        }

        public void Set(string key, string secret)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A credential key is required.", nameof(key));
            EditorPrefs.SetString(Prefix + key, secret ?? "");
        }

        public bool Remove(string key)
        {
            if (string.IsNullOrEmpty(key) || !EditorPrefs.HasKey(Prefix + key)) return false;
            EditorPrefs.DeleteKey(Prefix + key);
            return true;
        }

        private static string Hash(string path)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant()));
                var sb = new StringBuilder();
                for (int i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>Makes the editor platform use this store (idempotent; runs on every domain reload).</summary>
        [InitializeOnLoadMethod]
        public static void Install()
        {
            if (UnityHostBootstrap.Credentials is EditorCredentialStore) return;
            UnityHostBootstrap.Credentials = new EditorCredentialStore();
            UnityHostBootstrap.InstallHost();
        }
    }
}
