using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Quality;
using AroAro.DataCore.Tooling;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor.Studio
{
    /// <summary>Data Explorer (SPEC §16): browse, search, create, drop datasets; names must be unique.</summary>
    internal sealed class ExplorerTool : IStudioTool
    {
        public string Title => "Explorer";
        private string _search = "", _newName = "", _newDescription = "";
        private int _kind;

        public void Draw(StudioState s)
        {
            _search = EditorGUILayout.TextField("Search", _search);
            var hits = string.IsNullOrWhiteSpace(_search) ? s.Context.Datasets.All.ToList()
                : s.Context.Datasets.All.Where(d => d.Name.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0
                    || (d.Description ?? "").IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0
                    || s.Context.Catalog.Search(_search).Any(e => e.Name == d.Name)).ToList();
            foreach (var d in hits.OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                string size = d is DataTable t ? $"{t.Count} rows" : d is DataGraph g ? $"{g.NodeCount} nodes, {g.EdgeCount} edges" : "";
                GUILayout.Label($"{d.Name}  ({(d is DataGraph ? "graph" : "table")}, v{d.Version}, {size})", GUILayout.Width(360));
                GUILayout.Label(d.Description ?? "", EditorStyles.miniLabel);
                if (GUILayout.Button("Inspect", GUILayout.Width(70))) { s.Dataset = d.Name; DataInspectorWindow.Open(s.Context, d.Name); }
                if (GUILayout.Button("Profile", GUILayout.Width(60))) { s.Dataset = d.Name; DataCoreStudio.Open("Profiler"); }
                if (GUILayout.Button("Drop", GUILayout.Width(50)) && EditorUtility.DisplayDialog("Drop dataset", $"Drop '{d.Name}' and its data?", "Drop", "Cancel"))
                    s.Try(() => s.Context.Datasets.Drop(d.Name), $"Dropped '{d.Name}'.");
                EditorGUILayout.EndHorizontal();
            }
            Gui.Header("Create");
            _newName = EditorGUILayout.TextField("Name", _newName);
            bool taken = !string.IsNullOrWhiteSpace(_newName) && s.Context.Datasets.Contains(_newName);
            if (taken) EditorGUILayout.HelpBox($"A dataset named '{_newName}' already exists.", MessageType.Warning);
            _kind = EditorGUILayout.Popup("Kind", _kind, new[] { "Table (schema from the Schema Designer)", "Graph" });
            _newDescription = EditorGUILayout.TextField("Description", _newDescription);
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_newName) || taken))
                if (GUILayout.Button("Create"))
                    s.Try(() =>
                    {
                        if (_kind == 0) s.Context.Datasets.CreateTable(_newName, SchemaTool.Draft.Build(), _newDescription);
                        else s.Context.Datasets.CreateGraph(_newName, description: _newDescription);
                        s.Dataset = _newName;
                    }, $"Created '{_newName}'.");
        }
    }

    /// <summary>Connection Manager (SPEC §16): configure a connector, test it, preview remote datasets and schemas, register a source.</summary>
    internal sealed class ConnectionsTool : IStudioTool
    {
        public string Title => "Connections";
        private int _connector, _mode;
        private string _name = "", _credentialKey = "", _secret = "", _dataset = "";
        private readonly List<(string Key, string Value)> _options = new List<(string, string)> { ("url", ""), ("path", ""), ("format", "") };
        private IDataConnector _probe;
        private string _status;
        private IReadOnlyList<DatasetDescriptor> _found;
        private Schema _schema;
        private static readonly string[] Connectors = { "file", "http", "gateway" };

        public void Draw(StudioState s)
        {
            foreach (var src in s.Context.Sources.All)
            {
                EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                GUILayout.Label($"{src.Name}  [{src.Descriptor.Name}, {src.Mode}] {src.Status.State} {src.Status.Message}", GUILayout.Width(420));
                if (src.LastError != null) GUILayout.Label(src.LastError.Message, EditorStyles.miniLabel);
                if (GUILayout.Button("Refresh", GUILayout.Width(70))) s.Try(() => src.RefreshAsync().GetAwaiter().GetResult(), $"Refreshed '{src.Name}'.");
                if (GUILayout.Button("Remove", GUILayout.Width(70))) s.Try(() => s.Context.Sources.Remove(src.Name), $"Removed '{src.Name}'.");
                EditorGUILayout.EndHorizontal();
            }
            Gui.Header("New connection");
            _name = EditorGUILayout.TextField("Source name", _name);
            _connector = EditorGUILayout.Popup("Connector", _connector, Connectors);
            for (int i = 0; i < _options.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                var k = EditorGUILayout.TextField(_options[i].Key, GUILayout.Width(120));
                var v = EditorGUILayout.TextField(_options[i].Value);
                _options[i] = (k, v);
                if (GUILayout.Button("−", GUILayout.Width(22))) { _options.RemoveAt(i); i--; }
                EditorGUILayout.EndHorizontal();
            }
            if (GUILayout.Button("+ option", GUILayout.Width(90))) _options.Add(("", ""));
            _credentialKey = EditorGUILayout.TextField(new GUIContent("Credential key", "Saved with the configuration; the secret is not."), _credentialKey);
            _secret = EditorGUILayout.PasswordField(new GUIContent("Secret", "Kept in the platform credential store only."), _secret);
            _mode = EditorGUILayout.Popup("Mode", _mode, Enum.GetNames(typeof(SourceMode)));
            _dataset = EditorGUILayout.TextField("Remote dataset", _dataset);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Test connection")) s.Try(() =>
            {
                _probe = NewConnector();
                StoreSecret(s);
                var st = s.Context.Sources.TestAsync(_probe, Options()).GetAwaiter().GetResult();
                _status = $"{st.State} {st.Message}";
            }, "Connection tested.");
            using (new EditorGUI.DisabledScope(_probe == null))
            {
                if (GUILayout.Button("Discover datasets")) s.Try(() => _found = s.Context.Sources.DiscoverAsync(_probe).GetAwaiter().GetResult());
                if (GUILayout.Button("Preview schema")) s.Try(() => _schema = s.Context.Sources.PreviewSchemaAsync(_probe, _dataset).GetAwaiter().GetResult());
            }
            EditorGUILayout.EndHorizontal();
            if (_status != null) EditorGUILayout.LabelField("Status", _status);
            if (_found != null)
                foreach (var d in _found)
                    if (GUILayout.Button($"{d.Dataset.Name} ({d.Kind}{(d.EstimatedRows.HasValue ? ", ~" + d.EstimatedRows + " rows" : "")})", EditorStyles.linkLabel)) _dataset = d.Dataset.Path;
            if (_schema != null) foreach (var f in _schema.Fields) EditorGUILayout.LabelField("  " + f.Name, f.Type.ToString());
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_name)))
                if (GUILayout.Button("Register source"))
                    s.Try(() =>
                    {
                        StoreSecret(s);
                        s.Context.Sources.Register(_name, NewConnector(), new SourceOptions { Mode = (SourceMode)_mode, Dataset = _dataset, Connection = Options() });
                    }, $"Registered '{_name}'.");
        }

        private IDataConnector NewConnector() => DataDefinitions.ConnectorFactories[Connectors[_connector]]();

        private ConnectionOptions Options()
        {
            var o = new ConnectionOptions { CredentialKey = string.IsNullOrWhiteSpace(_credentialKey) ? null : _credentialKey };
            foreach (var (k, v) in _options) if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrEmpty(v)) o[k] = v;
            return o;
        }

        private void StoreSecret(StudioState s)
        {
            if (string.IsNullOrEmpty(_secret) || string.IsNullOrWhiteSpace(_credentialKey)) return;
            (s.Context.Platform.Credentials ?? throw new InvalidOperationException("The platform has no credential store.")).Set(_credentialKey, _secret);
            _secret = "";
        }
    }

    /// <summary>Schema Designer (SPEC §16): fields, types, keys, constraints, relations; create a table, migrate one, or save/load schema JSON.</summary>
    internal sealed class SchemaTool : IStudioTool
    {
        public string Title => "Schema";

        internal sealed class FieldDraft
        {
            public string Name = "field", Type = "string", Role = "", Unit = "", Crs = "", Description = "";
            public bool Key, Nullable = true, Unique, Indexed;
        }

        internal sealed class SchemaDraft
        {
            public readonly List<FieldDraft> Fields = new List<FieldDraft> { new FieldDraft { Name = "id", Type = "int32", Key = true, Nullable = false } };
            public readonly List<(string Fields, string Dataset)> ForeignKeys = new List<(string, string)>();

            public Schema Build()
            {
                var b = Schema.Builder();
                foreach (var f in Fields)
                {
                    var field = new Field(f.Name, DataType.Parse(f.Type), f.Nullable && !f.Key);
                    if (!string.IsNullOrWhiteSpace(f.Role)) field = field.WithRole(f.Role);
                    if (!string.IsNullOrWhiteSpace(f.Unit)) field = field.WithUnit(f.Unit);
                    if (!string.IsNullOrWhiteSpace(f.Crs)) field = field.WithCrs(f.Crs);
                    if (!string.IsNullOrWhiteSpace(f.Description)) field = field.WithDescription(f.Description);
                    if (f.Unique) field = field.AsUnique();
                    if (f.Indexed) field = field.AsIndexed();
                    b.Add(field);
                }
                var keys = Fields.Where(f => f.Key).Select(f => f.Name).ToArray();
                if (keys.Length > 0) b.PrimaryKey(keys);
                foreach (var (fields, ds) in ForeignKeys.Where(x => !string.IsNullOrWhiteSpace(x.Fields) && !string.IsNullOrWhiteSpace(x.Dataset)))
                    b.ForeignKey(new ForeignKey(fields.Split(',').Select(x => x.Trim()).ToArray(), ds));
                return b.Build();
            }

            public void Load(Schema schema)
            {
                Fields.Clear(); ForeignKeys.Clear();
                foreach (var f in schema.Fields)
                    Fields.Add(new FieldDraft
                    {
                        Name = f.Name, Type = f.Type.ToString(), Key = schema.PrimaryKey.Contains(f.Name), Nullable = f.Nullable, Unique = f.Unique, Indexed = f.Indexed,
                        Role = f.Roles.FirstOrDefault(r => r != FieldRoles.PrimaryKey) ?? "", Unit = f.Unit ?? "", Crs = f.Crs ?? "", Description = f.Description ?? ""
                    });
                foreach (var fk in schema.ForeignKeys) ForeignKeys.Add((string.Join(",", fk.Fields), fk.ReferencedDataset));
            }
        }

        /// <summary>The schema being designed (also used by the Explorer's Create).</summary>
        internal static readonly SchemaDraft Draft = new SchemaDraft();
        private static readonly string[] Types = { "string", "categorical", "int32", "int64", "float64", "decimal", "bool", "date", "timestamp", "duration", "uuid", "geometry", "coordinate", "binary", "blobref" };
        private static readonly string[] Roles = { "", FieldRoles.EventTime, FieldRoles.EntityId, FieldRoles.Label, FieldRoles.Measure, FieldRoles.Dimension, FieldRoles.Geometry, FieldRoles.Sensitive };
        private string _target = "";

        public void Draw(StudioState s)
        {
            for (int i = 0; i < Draft.Fields.Count; i++)
            {
                var f = Draft.Fields[i];
                EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                f.Name = EditorGUILayout.TextField(f.Name, GUILayout.Width(120));
                f.Type = Types[Math.Max(0, EditorGUILayout.Popup(Array.IndexOf(Types, f.Type), Types, GUILayout.Width(90)))];
                f.Key = GUILayout.Toggle(f.Key, "key", GUILayout.Width(40));
                f.Nullable = GUILayout.Toggle(f.Nullable && !f.Key, "null", GUILayout.Width(40));
                f.Unique = GUILayout.Toggle(f.Unique, "unique", GUILayout.Width(56));
                f.Indexed = GUILayout.Toggle(f.Indexed, "index", GUILayout.Width(50));
                f.Role = Roles[Math.Max(0, EditorGUILayout.Popup(Array.IndexOf(Roles, f.Role), Roles.Select(r => r == "" ? "(role)" : r).ToArray(), GUILayout.Width(90)))];
                f.Unit = EditorGUILayout.TextField(f.Unit, GUILayout.Width(50));
                f.Crs = EditorGUILayout.TextField(f.Crs, GUILayout.Width(80));
                if (GUILayout.Button("−", GUILayout.Width(22))) { Draft.Fields.RemoveAt(i); i--; }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.LabelField("name · type · key · nullable · unique · index · role · unit · crs", EditorStyles.miniLabel);
            if (GUILayout.Button("+ field", GUILayout.Width(80))) Draft.Fields.Add(new FieldDraft { Name = "field" + Draft.Fields.Count });
            Gui.Header("Relations (foreign keys)");
            for (int i = 0; i < Draft.ForeignKeys.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                var fields = EditorGUILayout.TextField("fields", Draft.ForeignKeys[i].Fields);
                var ds = EditorGUILayout.TextField("→ dataset", Draft.ForeignKeys[i].Dataset);
                Draft.ForeignKeys[i] = (fields, ds);
                if (GUILayout.Button("−", GUILayout.Width(22))) { Draft.ForeignKeys.RemoveAt(i); i--; }
                EditorGUILayout.EndHorizontal();
            }
            if (GUILayout.Button("+ relation", GUILayout.Width(90))) Draft.ForeignKeys.Add(("", ""));

            Gui.Header("Use");
            _target = EditorGUILayout.TextField("Table", _target);
            EditorGUILayout.BeginHorizontal();
            bool exists = s.Context.Datasets.TryGet(_target, out var existing) && existing is DataTable;
            if (GUILayout.Button(exists ? "Migrate existing table" : "Create table") && !string.IsNullOrWhiteSpace(_target))
                s.Try(() =>
                {
                    if (exists) { var changes = SchemaDesign.Apply((DataTable)existing, Draft.Build()); s.Info($"Migrated '{_target}': {changes.Count} changes."); }
                    else { s.Context.Datasets.CreateTable(_target, Draft.Build()); s.Info($"Created '{_target}'."); }
                });
            if (GUILayout.Button("Load from dataset") && exists) Draft.Load(((DataTable)existing).Schema);
            if (GUILayout.Button("Save JSON…"))
            {
                var path = EditorUtility.SaveFilePanel("Save schema", Application.dataPath, (_target.Length > 0 ? _target : "schema") + ".schema", "json");
                if (!string.IsNullOrEmpty(path)) s.Try(() => System.IO.File.WriteAllText(path, Draft.Build().ToJson(s.Context.Types).ToJson(true)), "Saved; load it at runtime with Schema.Parse.");
            }
            if (GUILayout.Button("Load JSON…"))
            {
                var path = EditorUtility.OpenFilePanel("Load schema", Application.dataPath, "json");
                if (!string.IsNullOrEmpty(path)) s.Try(() => Draft.Load(Schema.Parse(System.IO.File.ReadAllText(path), s.Context.Types)), "Loaded.");
            }
            EditorGUILayout.EndHorizontal();
        }
    }

    /// <summary>Data Inspector (SPEC §16): opens one window per dataset; a dataset already open is focused, not opened again.</summary>
    internal sealed class InspectorTool : IStudioTool
    {
        public string Title => "Inspector";
        public void Draw(StudioState s)
        {
            s.Dataset = Gui.DatasetPopup(s, "Dataset", s.Dataset);
            if (s.Dataset != null && GUILayout.Button("Open inspector")) DataInspectorWindow.Open(s.Context, s.Dataset);
            Gui.Header("Open inspectors");
            foreach (var key in DataInspectorWindow.OpenKeys) EditorGUILayout.LabelField(key);
        }
    }

    public sealed class DataInspectorWindow : EditorWindow
    {
        private static readonly Dictionary<string, DataInspectorWindow> Open_ = new Dictionary<string, DataInspectorWindow>(StringComparer.Ordinal);
        internal static IEnumerable<string> OpenKeys => Open_.Keys.ToList();

        private DataContext _context;
        private string _dataset, _sort, _search = "", _collection;
        private bool _descending;
        private int _page, _pageSize = 50, _selected = -1;
        private Plan.QueryResult _rows;
        private long _count;
        private readonly Dictionary<string, string> _edit = new Dictionary<string, string>(StringComparer.Ordinal);
        private Vector2 _scroll;
        private string _error;

        private static string Key(DataContext c, string dataset) => $"{c.GetHashCode()}/{dataset}";

        /// <summary>Opens the inspector for a dataset, or focuses the one already open (SPEC §16: 同一数据集不重复开窗).</summary>
        public static DataInspectorWindow Open(DataContext context, string dataset)
        {
            var key = Key(context, dataset);
            if (Open_.TryGetValue(key, out var w) && w != null) { w.Focus(); return w; }
            w = CreateInstance<DataInspectorWindow>();
            w._context = context; w._dataset = dataset;
            w.titleContent = new GUIContent(dataset);
            Open_[key] = w;
            w.Show();
            w.Reload();
            return w;
        }

        private void OnDestroy() { if (_context != null) Open_.Remove(Key(_context, _dataset)); }

        private void Reload()
        {
            try
            {
                _error = null;
                _rows = DataBrowser.Page(_context, _dataset, _page, _pageSize, _sort, _descending, _search, _collection);
                _count = DataBrowser.Count(_context, _dataset, _search, _collection);
            }
            catch (Exception ex) { _error = ex.Message; }
            Repaint();
        }

        private void OnGUI()
        {
            if (_context == null || !DataContext.Live.Contains(_context) || !_context.Datasets.Contains(_dataset)) { EditorGUILayout.HelpBox("The dataset is no longer available.", MessageType.Warning); return; }
            var ds = _context.Datasets[_dataset];
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (ds is DataGraph)
            {
                int c = GUILayout.Toolbar(_collection == "edges" ? 1 : 0, new[] { "Nodes", "Edges" }, EditorStyles.toolbarButton, GUILayout.Width(120));
                string col = c == 1 ? "edges" : null;
                if (col != _collection) { _collection = col; _page = 0; _sort = null; Reload(); }
            }
            var s = EditorGUILayout.TextField(_search, EditorStyles.toolbarSearchField, GUILayout.Width(200));
            if (s != _search) { _search = s; _page = 0; Reload(); }
            var fields = _rows?.Schema.Fields.Select(f => f.Name).ToArray() ?? Array.Empty<string>();
            int si = EditorGUILayout.Popup(Math.Max(0, Array.IndexOf(fields, _sort)), fields, EditorStyles.toolbarPopup, GUILayout.Width(120));
            if (fields.Length > 0 && fields[si] != _sort) { _sort = fields[si]; Reload(); }
            bool d = GUILayout.Toggle(_descending, "desc", EditorStyles.toolbarButton, GUILayout.Width(40));
            if (d != _descending) { _descending = d; Reload(); }
            GUILayout.FlexibleSpace();
            long pages = Math.Max(1, (_count + _pageSize - 1) / _pageSize);
            if (GUILayout.Button("◀", EditorStyles.toolbarButton) && _page > 0) { _page--; Reload(); }
            GUILayout.Label($"page {_page + 1}/{pages} · {_count} rows", EditorStyles.miniLabel);
            if (GUILayout.Button("▶", EditorStyles.toolbarButton) && _page + 1 < pages) { _page++; Reload(); }
            if (GUILayout.Button("Reload", EditorStyles.toolbarButton)) Reload();
            EditorGUILayout.EndHorizontal();
            if (_error != null) EditorGUILayout.HelpBox(_error, MessageType.Error);
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            Gui.Table(_rows, _pageSize, i =>
            {
                _selected = i; _edit.Clear();
                for (int c = 0; c < _rows.Schema.Fields.Count; c++) _edit[_rows.Schema.Fields[c].Name] = _rows.Rows[i][c] == null ? "" : DataValues.ToCanonicalString(_rows.Rows[i][c]);
            }, _selected);
            EditorGUILayout.EndScrollView();
            if (ds is DataTable table && _selected >= 0 && _rows != null && _selected < _rows.Count) DrawEditor(table);
        }

        /// <summary>Edits the selected row (SPEC §16 Data Explorer 编辑).</summary>
        private void DrawEditor(DataTable table)
        {
            EditorGUILayout.LabelField("Edit row", EditorStyles.boldLabel);
            foreach (var f in table.Schema.Fields)
                using (new EditorGUI.DisabledScope(table.Schema.PrimaryKey.Contains(f.Name)))
                    _edit[f.Name] = EditorGUILayout.TextField(f.Name, _edit.TryGetValue(f.Name, out var v) ? v : "");
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Save"))
                Guard(() =>
                {
                    var key = table.Schema.PrimaryKey.Select(k => DataBrowser.ParseValue(_edit[k], table.Schema[k].Type, _context.Types)).ToArray();
                    var changes = table.Schema.Fields.Where(f => !table.Schema.PrimaryKey.Contains(f.Name))
                        .ToDictionary(f => f.Name, f => DataBrowser.ParseValue(_edit[f.Name], f.Type, _context.Types));
                    table.Patch(key.Length == 1 ? key[0] : key, changes);
                });
            if (GUILayout.Button("Delete"))
                Guard(() => table.Delete(table.Schema.PrimaryKey.Select(k => DataBrowser.ParseValue(_edit[k], table.Schema[k].Type, _context.Types)).ToArray()));
            if (GUILayout.Button("Insert as new"))
                Guard(() => table.Insert(table.Schema.Fields.ToDictionary(f => f.Name, f => DataBrowser.ParseValue(_edit[f.Name], f.Type, _context.Types))));
            EditorGUILayout.EndHorizontal();
        }

        private void Guard(Action a)
        {
            try { a(); _selected = -1; Reload(); }
            catch (Exception ex) { _error = ex.Message; }
        }
    }

    /// <summary>Graph Inspector (SPEC §16): nodes, edges, properties, adjacency.</summary>
    internal sealed class GraphTool : IStudioTool
    {
        public string Title => "Graph";
        private string _node = "";
        private GraphNodeView _view;

        public void Draw(StudioState s)
        {
            s.Dataset = Gui.DatasetPopup(s, "Graph", s.Dataset, d => d is DataGraph);
            if (s.Dataset == null || !(s.Context.Datasets[s.Dataset] is DataGraph g)) return;
            EditorGUILayout.LabelField($"{g.NodeCount} nodes, {g.EdgeCount} edges");
            EditorGUILayout.BeginHorizontal();
            _node = EditorGUILayout.TextField("Node id", _node);
            if (GUILayout.Button("Show", GUILayout.Width(60))) s.Try(() => _view = DataBrowser.Node(s.Context, s.Dataset, _node));
            EditorGUILayout.EndHorizontal();
            if (_view == null)
            {
                Gui.Header("Nodes");
                foreach (var n in g.Nodes.Take(50))
                    if (GUILayout.Button(DataValues.ToCanonicalString(n.Key.Parts[0]), EditorStyles.linkLabel)) { _node = DataValues.ToCanonicalString(n.Key.Parts[0]); s.Try(() => _view = DataBrowser.Node(s.Context, s.Dataset, _node)); }
                return;
            }
            Gui.Header("Properties");
            foreach (var f in _view.Node.Schema.Fields) EditorGUILayout.LabelField(f.Name, Gui.Show(_view.Node[f.Name]));
            Gui.Header($"Outgoing ({_view.Outgoing.Count})");
            foreach (var e in _view.Outgoing) Edge(s, e, DataGraph.EdgeToField);
            Gui.Header($"Incoming ({_view.Incoming.Count})");
            foreach (var e in _view.Incoming) Edge(s, e, DataGraph.EdgeFromField);
            Gui.Header("Neighbours");
            foreach (var n in _view.Neighbours)
                if (GUILayout.Button(n, EditorStyles.linkLabel)) { _node = n; s.Try(() => _view = DataBrowser.Node(s.Context, s.Dataset, n)); }
            if (GUILayout.Button("Back to node list")) _view = null;
        }

        private void Edge(StudioState s, DataRecord e, string other)
        {
            var props = string.Join(", ", e.Schema.Fields.Where(f => f.Name != DataGraph.EdgeFromField && f.Name != DataGraph.EdgeToField).Select(f => f.Name + "=" + Gui.Show(e[f.Name])));
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(DataValues.ToCanonicalString(e[other]), EditorStyles.linkLabel, GUILayout.Width(160))) { _node = DataValues.ToCanonicalString(e[other]); s.Try(() => _view = DataBrowser.Node(s.Context, s.Dataset, _node)); }
            GUILayout.Label(props, EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();
        }
    }

    /// <summary>Data Profiler (SPEC §16): statistics, quality, distributions — and validation.</summary>
    internal sealed class ProfilerTool : IStudioTool
    {
        public string Title => "Profiler";
        private DataProfile _profile;
        private ValidationReport _report;
        private int _sample;

        public void Draw(StudioState s)
        {
            s.Dataset = Gui.DatasetPopup(s, "Dataset", s.Dataset);
            if (s.Dataset == null) return;
            _sample = EditorGUILayout.IntField(new GUIContent("Sample rows (0 = exact)"), _sample);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Profile")) s.Try(() => _profile = s.Context.Profiles.Get(s.Dataset, _sample > 0 ? new ProfileOptions { SampleSize = _sample } : null));
            if (GUILayout.Button("Validate")) s.Try(() => _report = s.Context.Validation.Run(s.Dataset));
            EditorGUILayout.EndHorizontal();
            if (_profile != null)
            {
                EditorGUILayout.LabelField($"{(_profile.IsExact ? "Exact" : "Sampled (estimates)")} · {_profile.TotalRows} rows · ~{_profile.EstimatedBytes / 1024} KB · v{_profile.Version}");
                foreach (var f in _profile.Fields)
                {
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.LabelField($"{f.Name} : {f.Type}  [{f.Kind}]", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField($"missing {f.MissingRate:P1} · distinct {f.Distinct}{(f.IsUnique ? " · unique" : "")}");
                    foreach (var m in f.Metrics) EditorGUILayout.LabelField("  " + m.Key, m.Value is System.Collections.IEnumerable e && !(m.Value is string) ? string.Join(", ", e.Cast<object>().Select(Gui.Show)) : Gui.Show(m.Value));
                    EditorGUILayout.EndVertical();
                }
                foreach (var m in _profile.Graph) EditorGUILayout.LabelField(m.Key, Gui.Show(m.Value));
            }
            if (_report != null)
            {
                Gui.Header(_report.IsValid ? "Valid" : $"{_report.Issues.Count} issues");
                foreach (var i in _report.Issues.Take(200)) EditorGUILayout.LabelField($"{i.Severity} {i.Rule} {i.Key?.ToString()} {i.Field}", i.Message);
            }
        }
    }
}
