using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>How the build reacts to content problems (DX §7 D2): not checked, logged, or failing the build on errors.</summary>
    public enum ContentValidationLevel { Off, Warn, Error }

    /// <summary>
    /// Project Settings → DataCore (DX K8/K9): the content the build ships, where it goes under StreamingAssets, the
    /// size budget and how strictly the build checks it. Stored in <see cref="AssetPath"/> (outside <c>Assets/</c>, so it
    /// never ships). With no content declared here, by code (<see cref="DataContentBuild.Register"/>) or by a provider,
    /// the build hook does nothing.
    /// </summary>
    public sealed class DataContentSettings : ScriptableObject
    {
        public const string AssetPath = "ProjectSettings/DataCoreContent.asset";

        /// <summary>One <see cref="ContentItem"/> as Unity serializes it.</summary>
        [Serializable]
        public sealed class Item
        {
            [Tooltip("Where the app reads it, e.g. shipped:/cities.parquet")] public string location = "shipped:/";
            [Tooltip("Optional: the file or folder to copy there at build time, relative to the project (e.g. Assets/Data/cities.parquet)")] public string source;
            [Tooltip("data, definitions, pack, project or file; empty: from the file")] public string kind;
            [Tooltip("Optional: the dataset it fills (checked against the declared schema)")] public string dataset;
            [Tooltip("Optional: platforms it is for (android, ios, webgl, desktop, mobile); empty: all")] public List<string> platforms = new List<string>();
            [Tooltip("Columns or members that are ordinary data although named like secrets (secret, token …)")] public List<string> allowFields = new List<string>();
            [Tooltip("Optional: why the secret rules do not apply to this item (empty: they apply)")] public string ignoreSecretRules;

            public ContentItem ToItem() => new ContentItem(location, string.IsNullOrWhiteSpace(source) ? null : source, string.IsNullOrWhiteSpace(kind) ? null : kind)
            {
                Dataset = string.IsNullOrWhiteSpace(dataset) ? null : dataset,
                Platforms = (platforms ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
                AllowFields = (allowFields ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
                IgnoreSecretRules = string.IsNullOrWhiteSpace(ignoreSecretRules) ? null : ignoreSecretRules
            };

            public static Item From(ContentItem i) => new Item
            {
                location = i.Location, source = i.Source, kind = i.Kind, dataset = i.Dataset, platforms = (i.Platforms ?? Array.Empty<string>()).ToList(),
                allowFields = (i.AllowFields ?? Array.Empty<string>()).ToList(), ignoreSecretRules = i.IgnoreSecretRules
            };
        }

        [SerializeField] private List<Item> content = new List<Item>();
        [SerializeField, Tooltip("Optional: a content list (datacore-content JSON) in the project, e.g. written by CI; added to the items above")] private string contentFile;
        [SerializeField, Tooltip("Folder under StreamingAssets for shipped content (ShippedContentOptions.Root)")] private string root = "DataCore";
        [SerializeField] private ContentValidationLevel level = ContentValidationLevel.Error;
        [SerializeField, Tooltip("Written to the manifest; empty: a fingerprint of the files")] private string contentVersion;
        [SerializeField, Tooltip("Optional: definitions JSON of the released version, to check schema compatibility")] private string publishedDefinitions;
        [SerializeField, Tooltip("0: the platform's default")] private int maxTotalMB;
        [SerializeField, Tooltip("0: the platform's default")] private int maxFileMB;
        [SerializeField, Tooltip("0: the platform's default")] private int maxInMemoryMB;
        [SerializeField, Tooltip("Remove the files the build placed once it finishes")] private bool cleanupAfterBuild = true;

        public List<Item> Content => content;
        public string ContentFile { get => contentFile; set => contentFile = value; }
        public string Root { get => string.IsNullOrWhiteSpace(root) ? "DataCore" : root; set => root = value; }

        /// <summary>The root exactly as set (checked by <see cref="DataContentBuild.RootProblem"/>; an empty one is an error).</summary>
        public string RootSetting => root;

        /// <summary>Why the <see cref="ContentFile"/> could not be read at the last <see cref="ToContentSet"/>, or <c>null</c>.</summary>
        public string ContentFileProblem { get; private set; }
        public ContentValidationLevel Level { get => level; set => level = value; }
        public string ContentVersion { get => contentVersion; set => contentVersion = value; }
        public string PublishedDefinitions { get => publishedDefinitions; set => publishedDefinitions = value; }
        public int MaxTotalMB { get => maxTotalMB; set => maxTotalMB = value; }
        public int MaxFileMB { get => maxFileMB; set => maxFileMB = value; }
        public int MaxInMemoryMB { get => maxInMemoryMB; set => maxInMemoryMB = value; }
        public bool CleanupAfterBuild { get => cleanupAfterBuild; set => cleanupAfterBuild = value; }

        /// <summary>Whether anything is declared here (items or a content file).</summary>
        public bool HasContent => (content != null && content.Count > 0) || !string.IsNullOrWhiteSpace(contentFile);

        /// <summary>The declared items (and the content file's, resolved against <paramref name="projectPath"/>) as a content list.</summary>
        public ContentSet ToContentSet(string projectPath = null)
        {
            var set = new ContentSet((content ?? new List<Item>()).Where(i => i != null && !string.IsNullOrWhiteSpace(i.location)).Select(i => i.ToItem()),
                string.IsNullOrWhiteSpace(contentVersion) ? null : contentVersion);
            ContentFileProblem = null;
            if (!string.IsNullOrWhiteSpace(contentFile))
            {
                try
                {
                    var path = Path.IsPathRooted(contentFile) ? contentFile : Path.Combine(projectPath ?? DataContentBuild.ProjectPath, contentFile);
                    var file = ContentSet.Parse(File.ReadAllText(path));
                    set.Items.AddRange(file.Items);
                    if (set.ContentVersion == null) set.ContentVersion = file.ContentVersion;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException || ex is ArgumentException)
                {
                    ContentFileProblem = ex.Message;
                }
            }
            return set;
        }

        /// <summary>Replaces the declared items with <paramref name="set"/>'s.</summary>
        public void SetContent(ContentSet set)
        {
            content = (set?.Items ?? new List<ContentItem>()).Select(Item.From).ToList();
            if (set?.ContentVersion != null) contentVersion = set.ContentVersion;
        }

        /// <summary>The budget: the platform's default with any limit set here replacing it.</summary>
        public ContentBudget BudgetFor(PlatformCapabilities target)
        {
            var b = ContentBudget.For(target);
            if (maxTotalMB > 0) b.MaxTotalBytes = maxTotalMB * 1024L * 1024;
            if (maxFileMB > 0) b.MaxFileBytes = maxFileMB * 1024L * 1024;
            if (maxInMemoryMB > 0) b.MaxInMemoryBytes = maxInMemoryMB * 1024L * 1024;
            return b;
        }

        private static DataContentSettings _instance;

        /// <summary>The project's settings (loaded from <see cref="AssetPath"/>, or empty).</summary>
        public static DataContentSettings Instance
        {
            get
            {
                if (_instance != null) return _instance;
                if (File.Exists(AssetPath))
                    _instance = InternalEditorUtility.LoadSerializedFileAndForget(AssetPath).OfType<DataContentSettings>().FirstOrDefault();
                if (_instance == null) _instance = CreateInstance<DataContentSettings>();
                _instance.hideFlags = HideFlags.HideAndDontSave;
                return _instance;
            }
        }

        /// <summary>Writes the settings to <see cref="AssetPath"/>.</summary>
        public void Save() => InternalEditorUtility.SaveToSerializedFileAndForget(new UnityEngine.Object[] { this }, AssetPath, true);
    }

    /// <summary>Project Settings → DataCore.</summary>
    internal static class DataContentSettingsProvider
    {
        [SettingsProvider]
        public static SettingsProvider Create() => new SettingsProvider("Project/DataCore", SettingsScope.Project)
        {
            label = "DataCore",
            keywords = new HashSet<string>(new[] { "DataCore", "content", "StreamingAssets", "shipped", "budget", "secrets" }),
            guiHandler = _ =>
            {
                var settings = DataContentSettings.Instance;
                var so = new SerializedObject(settings);
                EditorGUILayout.HelpBox("Content the build ships. With nothing declared the build is untouched. The build copies each source to its shipped:/ location under "
                    + "StreamingAssets, writes the manifest, checks everything for the target and removes what it placed afterwards. CI can call DataContentBuild.Prepare or DataContentCli.", MessageType.None);
                EditorGUI.BeginChangeCheck();
                foreach (var name in new[] { "content", "contentFile", "root", "level", "contentVersion", "publishedDefinitions", "maxTotalMB", "maxFileMB", "maxInMemoryMB", "cleanupAfterBuild" })
                    EditorGUILayout.PropertyField(so.FindProperty(name), true);
                if (EditorGUI.EndChangeCheck()) { so.ApplyModifiedPropertiesWithoutUndo(); settings.Save(); }
                EditorGUILayout.Space();
                if (GUILayout.Button("Validate for the active build target")) DataContentBuild.ValidateContentMenu();
            }
        };
    }
}
