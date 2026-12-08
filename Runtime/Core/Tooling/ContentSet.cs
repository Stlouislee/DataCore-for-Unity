using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Tooling
{
    /// <summary>What a <see cref="ContentItem"/> is (<see cref="ContentItem.Kind"/>). Other strings are allowed and treated as <see cref="File"/>.</summary>
    public static class ContentKinds
    {
        /// <summary>A data file read by a format (<c>csv</c>, <c>parquet</c>, <c>json</c> …).</summary>
        public const string Data = "data";

        /// <summary>A <see cref="DataDefinitions"/> JSON document.</summary>
        public const string Definitions = "definitions";

        /// <summary>A packed project (<c>.dcpack</c>, <see cref="Workspaces.ProjectExchange.Pack(Model.DataContext, string)"/>).</summary>
        public const string Pack = "pack";

        /// <summary>A project folder (<c>.dcproject</c>, <see cref="Workspaces.DataProject.Save"/>).</summary>
        public const string Project = "project";

        /// <summary>Any other file: shipped and checked for secrets, not read.</summary>
        public const string File = "file";
    }

    /// <summary>
    /// One piece of content an app ships or loads (DX K7/K8/K9): where the app reads it at run time
    /// (<see cref="Location"/>), where it is now while authoring (<see cref="Source"/>), and what it is.
    /// Serializable; the build places <see cref="Source"/> at <see cref="Location"/> when the location is on
    /// <c>shipped:</c>.
    /// </summary>
    public sealed class ContentItem
    {
        public ContentItem() { }

        public ContentItem(string location, string source = null, string kind = null)
        {
            Location = location; Source = source; Kind = kind;
        }

        /// <summary>
        /// Where the app reads the content: <c>shipped:/cities.parquet</c> (shipped in the build), <c>persistent:/…</c>,
        /// another mount, a plain path or an <c>http(s)</c> URL.
        /// </summary>
        public string Location { get; set; }

        /// <summary>
        /// Optional: where the content is while authoring (a file or folder, relative to the project or absolute). The
        /// build copies it to <see cref="Location"/>, which must then be on <c>shipped:</c>. Without it the content
        /// is expected at <see cref="Location"/> already.
        /// </summary>
        public string Source { get; set; }

        /// <summary>One of <see cref="ContentKinds"/>, or <c>null</c> to infer it from the file (<see cref="ContentValidator.KindOf"/>).</summary>
        public string Kind { get; set; }

        /// <summary>Optional: the dataset this content fills (checked against the declared schema of that table).</summary>
        public string Dataset { get; set; }

        /// <summary>Optional: the format name (<c>csv</c>, <c>parquet</c> …) when the extension does not say.</summary>
        public string Format { get; set; }

        /// <summary>Platforms the content is for (<c>android</c>, <c>ios</c>, <c>webgl</c>, <c>desktop</c>, <c>mobile</c>); empty means all.</summary>
        public IReadOnlyList<string> Platforms { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Columns or members of this item that are ordinary data although named like secrets (<c>secret</c>, <c>token</c> …):
        /// the named-field secret rules skip them. Known token formats are still reported.
        /// </summary>
        public IReadOnlyList<string> AllowFields { get; set; } = Array.Empty<string>();

        /// <summary>
        /// When set (to the reason), the secret rules do not apply to this item; reports show one information issue with the
        /// reason instead. Without a reason it is ignored and reported.
        /// </summary>
        public string IgnoreSecretRules { get; set; }

        /// <summary>The path to read the content from while authoring or building: <see cref="Source"/>, else <see cref="Location"/>.</summary>
        public string ReadPath => string.IsNullOrEmpty(Source) ? Location : Source;

        /// <summary>Whether the content is meant for <paramref name="platform"/> (<c>mobile</c> covers <c>android</c> and <c>ios</c>).</summary>
        public bool AppliesTo(string platform) => ContentSet.Listed(Platforms, platform);

        public JsonNode ToJson()
        {
            var n = JsonNode.Object().Set("location", Location).SetIf("source", Source).SetIf("kind", Kind).SetIf("dataset", Dataset).SetIf("format", Format);
            if (Platforms != null && Platforms.Count > 0) n.Set("platforms", JsonNode.Array(Platforms.Select(JsonNode.From)));
            if (AllowFields != null && AllowFields.Count > 0) n.Set("allowFields", JsonNode.Array(AllowFields.Select(JsonNode.From)));
            n.SetIf("ignoreSecretRules", IgnoreSecretRules);
            return n;
        }

        /// <exception cref="FormatException">The JSON is not a content item.</exception>
        public static ContentItem FromJson(JsonNode n) => Workspaces.DataContentPlan.Checked(() =>
        {
            if (n == null || n.Kind != JsonKind.Object) throw new FormatException("A content item is a JSON object.");
            var item = new ContentItem
            {
                Location = n.GetString("location") ?? throw new FormatException("A content item needs a 'location'."),
                Source = n.GetString("source"), Kind = n.GetString("kind"), Dataset = n.GetString("dataset"), Format = n.GetString("format"),
                IgnoreSecretRules = n.GetString("ignoreSecretRules")
            };
            if (n["allowFields"] is JsonNode af && !af.IsNull)
            {
                if (af.Kind != JsonKind.Array) throw new FormatException("'allowFields' must be an array of strings.");
                item.AllowFields = af.Items.Select(x => x.AsString()).ToList();
            }
            if (n["platforms"] is JsonNode p && !p.IsNull)
            {
                if (p.Kind != JsonKind.Array) throw new FormatException("'platforms' must be an array of strings.");
                item.Platforms = p.Items.Select(x => x.AsString()).ToList();
            }
            return item;
        });

        public override string ToString() => Source != null ? $"{Location} (from {Source})" : Location;
    }

    /// <summary>
    /// The content an app declares (DX K8/K9): a list of <see cref="ContentItem"/>s and an optional content version.
    /// This is the input of <see cref="ContentValidator.Validate(ContentSet, IFileSystem, PlatformCapabilities, ContentValidationOptions)"/>
    /// and of the editor build step; a content plan (DX K7) adds load order and seed options on top of the same items.
    /// JSON: <c>{"format":"datacore-content","version":1,"contentVersion":…,"items":[{"location":…,"source":…,"kind":…}]}</c>.
    /// </summary>
    public sealed class ContentSet
    {
        public const string FormatName = "datacore-content";
        public const int FormatVersion = 1;

        public ContentSet() { }

        public ContentSet(IEnumerable<ContentItem> items, string contentVersion = null)
        {
            if (items != null) Items.AddRange(items);
            ContentVersion = contentVersion;
        }

        public List<ContentItem> Items { get; } = new List<ContentItem>();

        /// <summary>The app's label for this content; written to the shipped manifest.</summary>
        public string ContentVersion { get; set; }

        public bool IsEmpty => Items.Count == 0;

        /// <summary>Adds an item and returns this set.</summary>
        public ContentSet Add(string location, string source = null, string kind = null)
        {
            Items.Add(new ContentItem(location, source, kind));
            return this;
        }

        /// <summary>All the items of several sets as one (the first non-empty content version wins).</summary>
        public static ContentSet Merge(IEnumerable<ContentSet> sets)
        {
            var all = new ContentSet();
            foreach (var s in sets ?? Enumerable.Empty<ContentSet>())
            {
                if (s == null) continue;
                all.Items.AddRange(s.Items.Where(i => i != null));
                if (string.IsNullOrEmpty(all.ContentVersion)) all.ContentVersion = s.ContentVersion;
            }
            return all;
        }

        public JsonNode ToJson()
            => JsonNode.Object().Set("format", FormatName).Set("version", FormatVersion).SetIf("contentVersion", ContentVersion)
                .Set("items", JsonNode.Array(Items.Select(i => i.ToJson())));

        /// <exception cref="FormatException">The JSON is not a content list.</exception>
        public static ContentSet FromJson(JsonNode n) => Workspaces.DataContentPlan.Checked(() =>
        {
            if (n == null || n.Kind != JsonKind.Object || n.GetString("format") != FormatName) throw new FormatException("Not a DataCore content list.");
            if (n.GetInt64("version", FormatVersion) > FormatVersion) throw new FormatException($"Content list version {n.GetInt64("version")} is newer than this DataCore reads ({FormatVersion}).");
            var set = new ContentSet { ContentVersion = n.GetString("contentVersion") };
            foreach (var i in n["items"]?.Items ?? Array.Empty<JsonNode>()) set.Items.Add(ContentItem.FromJson(i));
            return set;
        });

        public static ContentSet Parse(string json) => Workspaces.DataContentPlan.Checked(() => FromJson(JsonNode.Parse(json)));

        public override string ToString() => ToJson().ToJson(indented: true);

        internal static bool Listed(IReadOnlyList<string> platforms, string platform)
            => platforms == null || platforms.Count == 0 || platforms.Contains("any") || platforms.Contains(platform)
               || (platform == "ios" || platform == "android") && platforms.Contains("mobile");
    }
}
