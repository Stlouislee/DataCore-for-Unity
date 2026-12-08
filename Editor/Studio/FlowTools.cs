using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor.Studio
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>Query Builder (SPEC §16): build (or write SQL), run, save as a named query; the IR is shown and is what gets saved.</summary>
    internal sealed class QueryTool : IStudioTool
    {
        public string Title => "Query";
        private int _mode;
        private string _sql = "SELECT * FROM ", _groupBy = "", _orderBy = "", _saveName = "";
        private bool _desc;
        private int _limit = 100;
        private readonly List<(string Field, int Op, string Value)> _filters = new List<(string, int, string)>();
        private readonly List<(int Fn, string Field, string Alias)> _aggs = new List<(int, string, string)>();
        private QueryResult _result;
        private bool _showIr;
        private static readonly string[] Ops = Enum.GetNames(typeof(CompareOp));
        private static readonly string[] Fns = { "count", "sum", "mean", "min", "max", "median", "stddev" };

        internal static PlanNode Build(StudioState s, string dataset, IEnumerable<(string Field, int Op, string Value)> filters, string groupBy,
            IEnumerable<(int Fn, string Field, string Alias)> aggs, string orderBy, bool desc, int limit)
        {
            var schema = ((DataTable)s.Context.Datasets[dataset]).Schema;
            var q = Query.From(dataset);
            foreach (var (f, op, v) in filters.Where(x => !string.IsNullOrWhiteSpace(x.Field)))
                q = q.Where(f, (CompareOp)op, DataBrowser.ParseValue(v, schema.IndexOf(f) >= 0 ? schema[f].Type : DataType.String, s.Context.Types));
            var calls = aggs.Where(a => !string.IsNullOrWhiteSpace(a.Field) || Fns[a.Fn] == "count")
                .Select(a => new AggregateCall(Fns[a.Fn], new ColumnExpr(string.IsNullOrWhiteSpace(a.Field) ? schema.PrimaryKey.FirstOrDefault() ?? schema.Fields[0].Name : a.Field),
                    string.IsNullOrWhiteSpace(a.Alias) ? Fns[a.Fn] + "_" + a.Field : a.Alias)).ToArray();
            var keys = groupBy.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            if (keys.Length > 0) q = q.GroupBy(keys).Aggregate(calls);
            else if (calls.Length > 0) q = q.Aggregate(calls);
            if (!string.IsNullOrWhiteSpace(orderBy)) q = desc ? q.OrderByDescending(orderBy.Trim()) : q.OrderBy(orderBy.Trim());
            if (limit > 0) q = q.Limit(limit);
            return q.Plan;
        }

        public void Draw(StudioState s)
        {
            _mode = GUILayout.Toolbar(_mode, new[] { "Builder", "SQL", "Saved" });
            if (_mode == 0)
            {
                s.Dataset = Gui.DatasetPopup(s, "From", s.Dataset, d => d is DataTable);
                if (s.Dataset == null) return;
                var fields = ((DataTable)s.Context.Datasets[s.Dataset]).Schema.Fields.Select(f => f.Name).ToArray();
                Gui.Header("Where");
                for (int i = 0; i < _filters.Count; i++)
                {
                    EditorGUILayout.BeginHorizontal();
                    int fi = EditorGUILayout.Popup(Math.Max(0, Array.IndexOf(fields, _filters[i].Field)), fields, GUILayout.Width(140));
                    int op = EditorGUILayout.Popup(_filters[i].Op, Ops, GUILayout.Width(110));
                    string v = EditorGUILayout.TextField(_filters[i].Value);
                    _filters[i] = (fields[fi], op, v);
                    if (GUILayout.Button("−", GUILayout.Width(22))) { _filters.RemoveAt(i); i--; }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button("+ condition", GUILayout.Width(100))) _filters.Add((fields[0], 0, ""));
                _groupBy = EditorGUILayout.TextField("Group by (comma)", _groupBy);
                Gui.Header("Aggregates");
                for (int i = 0; i < _aggs.Count; i++)
                {
                    EditorGUILayout.BeginHorizontal();
                    int fn = EditorGUILayout.Popup(_aggs[i].Fn, Fns, GUILayout.Width(90));
                    int fi = EditorGUILayout.Popup(Math.Max(0, Array.IndexOf(fields, _aggs[i].Field)), fields, GUILayout.Width(140));
                    string alias = EditorGUILayout.TextField(_aggs[i].Alias);
                    _aggs[i] = (fn, fields[fi], alias);
                    if (GUILayout.Button("−", GUILayout.Width(22))) { _aggs.RemoveAt(i); i--; }
                    EditorGUILayout.EndHorizontal();
                }
                if (GUILayout.Button("+ aggregate", GUILayout.Width(100))) _aggs.Add((0, fields[0], ""));
                EditorGUILayout.BeginHorizontal();
                _orderBy = EditorGUILayout.TextField("Order by", _orderBy);
                _desc = GUILayout.Toggle(_desc, "desc", GUILayout.Width(50));
                EditorGUILayout.EndHorizontal();
                _limit = EditorGUILayout.IntField("Limit (0 = none)", _limit);
                s.Try(() => s.CurrentPlan = Build(s, s.Dataset, _filters, _groupBy, _aggs, _orderBy, _desc, _limit));
            }
            else if (_mode == 1)
            {
                _sql = EditorGUILayout.TextArea(_sql, GUILayout.MinHeight(80));
                if (GUILayout.Button("Parse")) s.Try(() => s.CurrentPlan = s.Context.Queries.ParseSql(_sql), "Parsed.");
            }
            else
            {
                foreach (var kv in s.Context.Queries.NamedQueries)
                {
                    EditorGUILayout.BeginHorizontal();
                    GUILayout.Label(kv.Key, GUILayout.Width(200));
                    if (GUILayout.Button("Load", GUILayout.Width(60))) { s.CurrentPlan = kv.Value; _saveName = kv.Key; }
                    EditorGUILayout.EndHorizontal();
                }
            }
            if (s.CurrentPlan == null) return;
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Run")) s.Try(() => _result = s.Context.Queries.Execute(s.CurrentPlan), null);
            if (GUILayout.Button("Explain")) s.Try(() => s.Info(s.Context.Queries.Explain(s.CurrentPlan)));
            if (GUILayout.Button("Debug")) DataCoreStudio.Open("Debugger");
            _showIr = GUILayout.Toggle(_showIr, "Show IR", "Button");
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();
            _saveName = EditorGUILayout.TextField("Save as", _saveName);
            if (GUILayout.Button("Save query", GUILayout.Width(100)) && !string.IsNullOrWhiteSpace(_saveName))
                s.Try(() => s.Context.Queries.SaveNamed(_saveName, s.CurrentPlan), $"Saved '{_saveName}' (in the project; runtime: context.Queries.NamedQueries).");
            if (GUILayout.Button("Define view", GUILayout.Width(100)) && !string.IsNullOrWhiteSpace(_saveName))
                s.Try(() => s.Context.Views.Define(_saveName, s.CurrentPlan), $"Defined view '{_saveName}'.");
            EditorGUILayout.EndHorizontal();
            if (_showIr) EditorGUILayout.TextArea(s.CurrentPlan.ToJsonText(true));
            if (_result != null) { EditorGUILayout.LabelField($"{_result.Count} rows in {_result.Elapsed.TotalMilliseconds:0.#} ms"); Gui.Table(_result); }
        }
    }

    /// <summary>Query Debugger (SPEC §16): plan, per-operator rows and time, hotspots, error diagnosis.</summary>
    internal sealed class DebuggerTool : IStudioTool
    {
        public string Title => "Debugger";
        private QueryDiagnosis _d;

        public void Draw(StudioState s)
        {
            if (s.CurrentPlan == null) { EditorGUILayout.HelpBox("Build or load a query in the Query tab first.", MessageType.Info); return; }
            if (GUILayout.Button("Run with diagnostics")) _d = s.Context.Queries.Diagnose(s.CurrentPlan);
            if (_d == null) return;
            if (_d.Plan != null) { Gui.Header("Plan"); EditorGUILayout.TextArea(_d.Plan); }
            if (!_d.Succeeded)
            {
                EditorGUILayout.HelpBox($"{_d.ErrorCode}{(_d.ErrorPath != null ? " at " + _d.ErrorPath : "")}: {_d.Error.Message}", MessageType.Error);
                return;
            }
            Gui.Header($"Operators ({_d.Result.Count} rows, {_d.Result.Elapsed.TotalMilliseconds:0.##} ms, {_d.Result.ScannedRows} scanned)");
            void Node(QueryProfile p, int depth)
            {
                EditorGUILayout.LabelField(new string(' ', depth * 3) + p.Operator + " " + p.Detail, $"rows {p.Rows} · {p.Elapsed.TotalMilliseconds:0.###} ms (self {p.SelfTime.TotalMilliseconds:0.###}) · {p.Engine}");
                foreach (var c in p.Children) Node(c, depth + 1);
            }
            Node(_d.Profile, 0);
            Gui.Header("Hotspots");
            foreach (var h in _d.Hotspots()) EditorGUILayout.LabelField(h.Operator + " " + h.Detail, $"{h.SelfTime.TotalMilliseconds:0.###} ms self");
        }
    }

    /// <summary>Dataflow Designer (SPEC §16): views and operator steps, connected by what they read.</summary>
    internal sealed class DataflowTool : IStudioTool
    {
        public string Title => "Dataflow";
        private string _name = "", _params = "{}";
        private int _op;
        private readonly Dictionary<string, string> _inputs = new Dictionary<string, string>(StringComparer.Ordinal);

        public void Draw(StudioState s)
        {
            Gui.Header("Views (dependencies)");
            foreach (var v in s.Context.Diagnostics.Views())
            {
                EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                GUILayout.Label($"{v.Name}  ← {string.Join(", ", v.Dependencies)}", GUILayout.Width(380));
                GUILayout.Label($"{v.State} · {v.Rows} rows · {v.LastDuration.TotalMilliseconds:0.#} ms · {v.Subscribers} subscribers", EditorStyles.miniLabel);
                if (GUILayout.Button("Remove", GUILayout.Width(70)) && s.Context.Views.TryGet(v.Name, out var view)) s.Try(view.Dispose, $"Removed '{v.Name}'.");
                EditorGUILayout.EndHorizontal();
            }
            Gui.Header("New operator step");
            var ops = s.Context.Operators.List().Where(d => !d.HasSideEffects).OrderBy(d => d.Name).ToArray();
            if (ops.Length == 0) return;
            _op = EditorGUILayout.Popup("Operator", Math.Min(_op, ops.Length - 1), ops.Select(o => $"{o.Domain}/{o.Name}").ToArray());
            var d = ops[Math.Min(_op, ops.Length - 1)];
            EditorGUILayout.LabelField(d.Description ?? "", EditorStyles.wordWrappedMiniLabel);
            var sources = s.Context.Datasets.All.Where(x => !AroAro.DataCore.Model.DatasetNames.IsInternal(x.Name)).Select(x => x.Name).Concat(s.Context.Views.All.Select(x => x.Name)).OrderBy(x => x).ToArray();
            foreach (var port in d.Inputs)
            {
                _inputs.TryGetValue(port.Name, out var cur);
                int i = EditorGUILayout.Popup($"input: {port.Name} ({port.Kind})", Math.Max(0, Array.IndexOf(sources, cur)), sources);
                if (sources.Length > 0) _inputs[port.Name] = sources[i];
            }
            EditorGUILayout.LabelField("Parameters: " + string.Join(", ", d.Parameters.Select(p => p.Name + (p.Required ? "*" : "") + ":" + p.Type)), EditorStyles.wordWrappedMiniLabel);
            _params = EditorGUILayout.TextArea(_params, GUILayout.MinHeight(40));
            _name = EditorGUILayout.TextField("View name", _name);
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_name)))
                if (GUILayout.Button("Define step"))
                    s.Try(() =>
                    {
                        var inputs = d.Inputs.ToDictionary(p => p.Name, p => (PlanNode)new ScanNode(_inputs[p.Name]));
                        s.Context.Views.Define(_name, new ComputeNode(d.Name, inputs, JsonNode.Parse(_params)));
                    }, $"Defined '{_name}' (saved with the project's dataflows).");
        }
    }

    /// <summary>Parameter Inspector (SPEC §16).</summary>
    internal sealed class ParametersTool : IStudioTool
    {
        public string Title => "Parameters";
        private readonly Dictionary<string, string> _text = new Dictionary<string, string>(StringComparer.Ordinal);
        private string _name = "", _value = "";
        private int _type;
        private static readonly string[] Types = { "string", "int32", "int64", "float64", "bool", "timestamp", "date" };

        public void Draw(StudioState s)
        {
            foreach (var p in s.Context.Parameters.All)
            {
                if (!_text.ContainsKey(p.Name)) _text[p.Name] = p.Value == null ? "" : DataValues.ToCanonicalString(p.Value);
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label($"{p.Name} : {p.Type}", GUILayout.Width(200));
                _text[p.Name] = EditorGUILayout.TextField(_text[p.Name]);
                if (p.AllowedValues.Count > 0) GUILayout.Label("∈ " + string.Join("|", p.AllowedValues.Select(Gui.Show)), EditorStyles.miniLabel, GUILayout.Width(160));
                if (GUILayout.Button("Set", GUILayout.Width(50))) s.Try(() => p.Value = DataBrowser.ParseValue(_text[p.Name], p.Type, s.Context.Types), $"{p.Name} = {_text[p.Name]}");
                EditorGUILayout.EndHorizontal();
            }
            Gui.Header("New parameter");
            _name = EditorGUILayout.TextField("Name", _name);
            _type = EditorGUILayout.Popup("Type", _type, Types);
            _value = EditorGUILayout.TextField("Value", _value);
            if (GUILayout.Button("Create") && !string.IsNullOrWhiteSpace(_name))
                s.Try(() => { var t = DataType.Parse(Types[_type]); s.Context.Parameters.Create(_name, DataBrowser.ParseValue(_value, t, s.Context.Types), t); }, $"Created '{_name}'.");
        }
    }

    /// <summary>Selection Inspector (SPEC §16, 9.1-09): current selections, what they hold and where each change came from.</summary>
    internal sealed class SelectionsTool : IStudioTool
    {
        public string Title => "Selections";
        public void Draw(StudioState s)
        {
            foreach (var sel in s.Context.Selections.All)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField($"{sel.Name}  [{sel.Kind}{(sel.EntityType != null ? ", " + sel.EntityType : "")}] v{sel.Version}", EditorStyles.boldLabel);
                if (sel.Ids.Count > 0) EditorGUILayout.LabelField("ids", string.Join(", ", sel.Ids.Take(30).Select(Gui.Show)) + (sel.Ids.Count > 30 ? $" … ({sel.Ids.Count})" : ""));
                if (sel.Predicate != null) EditorGUILayout.LabelField("predicate", sel.Predicate.ToJson().ToJson());
                if (sel.RangeField != null) EditorGUILayout.LabelField("range", $"{sel.RangeField} ∈ [{Gui.Show(sel.RangeMin)}, {Gui.Show(sel.RangeMax)}]");
                foreach (var h in sel.History.Reverse().Take(5)) EditorGUILayout.LabelField($"  {h.At:HH:mm:ss} {h.Kind}", $"from {h.Source ?? "?"} {h.Description}");
                if (GUILayout.Button("Clear", GUILayout.Width(60))) s.Try(() => sel.Clear("editor"));
                EditorGUILayout.EndVertical();
            }
            if (!s.Context.Selections.All.Any()) EditorGUILayout.LabelField("No selections.");
        }
    }

    /// <summary>Workspace Manager (SPEC §16): branch, checkpoint, compare, roll back, publish.</summary>
    internal sealed class WorkspacesTool : IStudioTool
    {
        public string Title => "Workspaces";
        private string _name = "", _checkpoint = "";
        private readonly Dictionary<string, string> _diffs = new Dictionary<string, string>(StringComparer.Ordinal);

        public void Draw(StudioState s)
        {
            foreach (var w in s.Context.Workspaces.All)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField($"{w.Name}  ← {w.Parent?.Name ?? s.Context.Name ?? "root"}  ({w.Context.Datasets.All.Count()} datasets, {w.Checkpoints.Count} checkpoints)", EditorStyles.boldLabel);
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Use")) { s.Context = w.Context; s.Dataset = null; }
                if (GUILayout.Button("Compare")) s.Try(() => _diffs[w.Name] = w.CompareToBase().Summary);
                if (GUILayout.Button("Checkpoint")) s.Try(() => w.Checkpoint(string.IsNullOrWhiteSpace(_checkpoint) ? "cp" + (w.Checkpoints.Count + 1) : _checkpoint), "Checkpoint saved.");
                foreach (var cp in w.Checkpoints)
                    if (GUILayout.Button("↶ " + cp.Name)) s.Try(() => w.Rollback(cp.Name), $"Rolled back to '{cp.Name}'.");
                if (GUILayout.Button("Publish") && EditorUtility.DisplayDialog("Publish", $"Merge '{w.Name}' into its base?", "Publish", "Cancel"))
                    s.Try(() => { var r = w.Publish(); s.Info(r.Applied ? "Published." : $"Not published: {r.Message} ({r.Conflicts.Count} conflicts)"); });
                if (GUILayout.Button("Remove")) s.Try(() => s.Context.Workspaces.Remove(w.Name));
                EditorGUILayout.EndHorizontal();
                if (_diffs.TryGetValue(w.Name, out var d)) EditorGUILayout.LabelField(d, EditorStyles.wordWrappedLabel);
                EditorGUILayout.EndVertical();
            }
            _checkpoint = EditorGUILayout.TextField("Checkpoint name", _checkpoint);
            EditorGUILayout.BeginHorizontal();
            _name = EditorGUILayout.TextField("New workspace", _name);
            if (GUILayout.Button("Fork", GUILayout.Width(60)) && !string.IsNullOrWhiteSpace(_name)) s.Try(() => s.Context.Workspaces.Fork(_name), $"Forked '{_name}'.");
            EditorGUILayout.EndHorizontal();
        }
    }
}
