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

        /// <summary>
        /// Makes the editor platform use this store (idempotent; runs on every domain reload). In Play mode the
        /// platform gets a <see cref="PlayModeCredentialStore"/> over it instead: the running app reads the editor's
        /// secrets, but what it sets stays in memory and is gone when Play mode ends. A store the app set itself
        /// (<see cref="UnityHostBootstrap.Credentials"/>) is never replaced in Play mode; Unity raises
        /// <c>EnteredPlayMode</c> after <c>BeforeSceneLoad</c>, Awake, Start and the first Update.
        /// </summary>
        [InitializeOnLoadMethod]
        public static void Install() => Install(EditorApplication.isPlayingOrWillChangePlaymode);

        internal static void Install(bool playing)
        {
            if (!_watching)
            {
                _watching = true;
                EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            }
            var current = UnityHostBootstrap.Credentials;
            // A store the app set itself (e.g. in BeforeSceneLoad, which runs before EnteredPlayMode) is used as it is,
            // except an EditorCredentialStore set in edit mode, which Play mode wraps so runtime writes stay in memory.
            // A store set while playing ends with Play mode: the editor's store comes back in edit mode.
            if (UnityHostBootstrap.AppCredentials && !(playing && !UnityHostBootstrap.AppCredentialsSetWhilePlaying && current is EditorCredentialStore))
            {
                if (playing || !UnityHostBootstrap.AppCredentialsSetWhilePlaying) return;
                UnityHostBootstrap.SetEditorCredentials(new EditorCredentialStore());
                UnityHostBootstrap.InstallHost();                                  // keeps the mounts
                return;
            }
            if (playing ? current is PlayModeCredentialStore : current is EditorCredentialStore) return;
            var editor = current is PlayModeCredentialStore p ? p.Persistent : current as EditorCredentialStore ?? new EditorCredentialStore();
            UnityHostBootstrap.SetEditorCredentials(playing ? new PlayModeCredentialStore(editor) : editor);
            UnityHostBootstrap.InstallHost();                                      // keeps the mounts
        }

        /// <summary>
        /// Entering Play mode: the Play mode store (the mounts made so far, e.g. in BeforeSceneLoad and Awake, stay).
        /// Back in edit mode: the editor's store, and a session with no mounts, so Play mode content does not leak into
        /// the Studio or the next Play session.
        /// </summary>
        internal static void OnPlayModeStateChanged(PlayModeStateChange s)
        {
            if (s == PlayModeStateChange.ExitingEditMode || s == PlayModeStateChange.EnteredPlayMode) Install(true);
            else if (s == PlayModeStateChange.EnteredEditMode)
            {
                Install(false);
                UnityHostBootstrap.ResetSession();
            }
        }

        private static bool _watching;
    }

    /// <summary>
    /// The credential store of Play mode in the editor: reads fall through to the editor's secrets
    /// (<see cref="EditorCredentialStore"/>); what the running app sets or removes stays in memory and is
    /// discarded when Play mode ends, so runtime code never writes EditorPrefs.
    /// </summary>
    public sealed class PlayModeCredentialStore : ICredentialStore
    {
        private readonly System.Collections.Generic.Dictionary<string, string> _set = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        private readonly System.Collections.Generic.HashSet<string> _removed = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        public PlayModeCredentialStore(ICredentialStore persistent) { Persistent = persistent ?? throw new ArgumentNullException(nameof(persistent)); }

        /// <summary>The editor's store (the Studio writes secrets typed in Play mode here explicitly).</summary>
        public ICredentialStore Persistent { get; }

        public bool TryGet(string key, out string secret)
        {
            secret = null;
            if (string.IsNullOrEmpty(key)) return false;
            lock (_set)
            {
                if (_set.TryGetValue(key, out secret)) return true;
                if (_removed.Contains(key)) return false;
            }
            return Persistent.TryGet(key, out secret);
        }

        public void Set(string key, string secret)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A credential key is required.", nameof(key));
            lock (_set) { _set[key] = secret; _removed.Remove(key); }
        }

        public bool Remove(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            bool had = TryGet(key, out _);
            lock (_set) { _set.Remove(key); _removed.Add(key); }
            return had;
        }
    }
}
