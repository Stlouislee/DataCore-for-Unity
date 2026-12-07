using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Quality
{
    using Query = AroAro.DataCore.Plan.Query;

    public enum IssueSeverity { Info, Warning, Error }

    /// <summary>One data-quality problem: which rule, where, what value.</summary>
    public sealed class ValidationIssue
    {
        public ValidationIssue(string rule, string dataset, RowKey? key, string field, object value, string message, IssueSeverity severity = IssueSeverity.Error)
        {
            Rule = rule; Dataset = dataset; Key = key; Field = field; Value = value; Message = message; Severity = severity;
        }
        public string Rule { get; }
        public string Dataset { get; }
        public RowKey? Key { get; }
        public string Field { get; }
        public object Value { get; }
        public string Message { get; }
        public IssueSeverity Severity { get; }
        public override string ToString() => $"[{Severity}] {Rule} {Dataset}{(Key.HasValue ? "[" + Key + "]" : "")}{(Field != null ? "." + Field : "")}: {Message}";
    }

    /// <summary>A custom domain validation (SPEC §20 <c>IDataValidator</c>, §13.2 自定义领域验证函数).</summary>
    public interface IDataValidator
    {
        string Name { get; }
        bool Applies(Dataset dataset);
        IEnumerable<ValidationIssue> Validate(DataContext context, Dataset dataset);
    }

    /// <summary>A declarative rule on one table (SPEC §13.2: null, unique, range, format, cross-field).</summary>
    public abstract class ValidationRule : IDataValidator
    {
        protected ValidationRule(string dataset, string name) { Dataset = dataset; Name = name; }
        public string Dataset { get; }
        public string Name { get; }
        public IssueSeverity Severity { get; set; } = IssueSeverity.Error;
        public bool Applies(Dataset d) => d.Name == Dataset;
        public abstract IEnumerable<ValidationIssue> Validate(DataContext context, Dataset dataset);
        protected ValidationIssue Issue(DataRecord r, string field, object value, string message) => new ValidationIssue(Name, Dataset, r?.Key, field, value, message, Severity);

        public static ValidationRule NotNull(string dataset, string field) => new Lambda(dataset, $"not_null({field})", (c, t) => t.Records.Where(r => r[field] == null).Select(r => (r, field, (object)null, "is missing")));
        public static ValidationRule Unique(string dataset, params string[] fields) => new UniqueRule(dataset, fields);

        public static ValidationRule Range(string dataset, string field, object min = null, object max = null)
            => new Lambda(dataset, $"range({field})", (c, t) => t.Records.Where(r => r[field] != null && ((min != null && DataValues.Compare(r[field], DataValues.Normalize(min, t.Schema[field].Type)) < 0) || (max != null && DataValues.Compare(r[field], DataValues.Normalize(max, t.Schema[field].Type)) > 0)))
                .Select(r => (r, field, r[field], $"{DataValues.ToCanonicalString(r[field])} is outside [{DataValues.ToCanonicalString(min) ?? "-∞"}, {DataValues.ToCanonicalString(max) ?? "∞"}]")));

        public static ValidationRule Pattern(string dataset, string field, string regex)
        {
            // The whole value must match (a pattern describes a value, not something inside it).
            var re = new Regex(@"\A(?:" + regex + @")\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return new Lambda(dataset, $"pattern({field})", (c, t) => t.Records.Where(r => r[field] is string s && !re.IsMatch(s)).Select(r => (r, field, r[field], $"'{r[field]}' does not match {regex}")));
        }

        public static ValidationRule AllowedValues(string dataset, string field, params object[] allowed)
            => new Lambda(dataset, $"allowed({field})", (c, t) =>
            {
                var set = new HashSet<object>(allowed.Select(a => DataValues.Normalize(a, t.Schema[field].Type)), ValueEqualityComparer.Instance);
                return t.Records.Where(r => r[field] != null && !set.Contains(r[field])).Select(r => (r, field, r[field], $"'{DataValues.ToCanonicalString(r[field])}' is not an allowed value"));
            });

        /// <summary>A cross-field condition every row must meet, as a query expression (e.g. <c>start &lt;= end</c>).</summary>
        public static ValidationRule Expression(string dataset, string name, ScalarExpr condition)
            => new Lambda(dataset, name, (c, t) =>
            {
                var failing = c.Queries.Execute(Query.From(t.Name).Where(new UnaryExpr(UnaryOperator.Not, condition)).Plan);
                var keys = t.Schema.PrimaryKey;
                return failing.ToDictionaries().Select(d => (keys.Count > 0 ? t.Find(keys.Select(k => d[k]).ToArray()) : null, (string)null, (object)null,
                    keys.Count > 0 ? $"fails {name}" : $"fails {name}: {string.Join(", ", d.Select(kv => kv.Key + "=" + DataValues.ToCanonicalString(kv.Value)))}"));
            });

        private sealed class Lambda : ValidationRule
        {
            private readonly Func<DataContext, DataTable, IEnumerable<(DataRecord, string, object, string)>> _check;
            public Lambda(string dataset, string name, Func<DataContext, DataTable, IEnumerable<(DataRecord, string, object, string)>> check) : base(dataset, name) { _check = check; }
            public override IEnumerable<ValidationIssue> Validate(DataContext context, Dataset dataset)
                => dataset is DataTable t ? _check(context, t).Select(x => Issue(x.Item1, x.Item2, x.Item3, x.Item4)) : Enumerable.Empty<ValidationIssue>();
        }

        private sealed class UniqueRule : ValidationRule
        {
            private readonly string[] _fields;
            public UniqueRule(string dataset, string[] fields) : base(dataset, $"unique({string.Join(",", fields)})") { _fields = fields; }
            public override IEnumerable<ValidationIssue> Validate(DataContext context, Dataset dataset)
            {
                if (!(dataset is DataTable t)) yield break;
                foreach (var g in t.Records.GroupBy(r => new ValuesKey(_fields.Select(f => r[f]).ToArray())).Where(g => g.Count() > 1 && _fields.All(f => g.First()[f] != null)))   // like SQL: rows with a null in the key are not duplicates
                    foreach (var r in g.Skip(1)) yield return Issue(r, string.Join(",", _fields), _fields.Length == 1 ? r[_fields[0]] : null, $"duplicates {g.First().Key}");
            }
        }
    }

    /// <summary>The result of a validation run: issues, and the dataset they were written to (SPEC §13.2: results are queryable data).</summary>
    public sealed class ValidationReport
    {
        internal ValidationReport(IReadOnlyList<ValidationIssue> issues, string dataset, DateTimeOffset at) { Issues = issues; Dataset = dataset; CheckedAt = at; }
        public IReadOnlyList<ValidationIssue> Issues { get; }
        public bool IsValid => Issues.All(i => i.Severity != IssueSeverity.Error);

        /// <summary>The table holding the issues (query it like any data).</summary>
        public string Dataset { get; }
        public DateTimeOffset CheckedAt { get; }
    }

    /// <summary>
    /// Data validation (SPEC §13.2): schema-declared constraints (types, non-null, unique, foreign
    /// keys), registered rules and validators, unit and CRS consistency. Issues are written to a
    /// table so they can be queried, viewed and bound like any data.
    /// </summary>
    public sealed class ValidationService
    {
        public const string DefaultReport = "_validation";
        private readonly DataContext _context;
        private readonly List<IDataValidator> _rules = new List<IDataValidator>();

        internal ValidationService(DataContext context) { _context = context; }

        public void Add(IDataValidator validator)
        {
            lock (_rules) _rules.Add(validator ?? throw new ArgumentNullException(nameof(validator)));
            if (!(validator is ValidationRule))
                _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Validator, validator.Name + "#" + Guid.NewGuid().ToString("N").Substring(0, 6), "1.0.0"), validator);
        }

        public IReadOnlyList<IDataValidator> Rules { get { lock (_rules) return _rules.ToList(); } }

        /// <summary>
        /// Issues about sensitive fields keep their rule, row and field but not the value, and get a generic
        /// message: the report is an ordinary table, and sensitive data never goes into messages (SPEC §19).
        /// </summary>
        private ValidationIssue Withhold(ValidationIssue i)
        {
            if (i.Field == null || i.Dataset == null || !_context.Datasets.TryGet(i.Dataset, out var d)) return i;
            var schema = d is DataTable t ? t.Schema : ((DataGraph)d).NodeSchema;
            bool sensitive = i.Field.Split(',').Any(f => schema.IndexOf(f) >= 0 && schema[f].HasRole(FieldRoles.Sensitive));
            return sensitive ? new ValidationIssue(i.Rule, i.Dataset, i.Key, i.Field, null, $"{i.Rule} failed (sensitive value withheld)", i.Severity) : i;
        }

        /// <summary>Validates one dataset (or all) and writes the issues to <paramref name="reportDataset"/> (replaced each run).</summary>
        public ValidationReport Run(string dataset = null, string reportDataset = DefaultReport)
        {
            var targets = dataset == null ? _context.Datasets.All.Where(d => d.Name != reportDataset).ToList() : new List<Dataset> { _context.Datasets[dataset] };
            var issues = new List<ValidationIssue>();
            foreach (var d in targets)
            {
                issues.AddRange(SchemaChecks(d));
                foreach (var r in Rules.Where(r => r.Applies(d))) issues.AddRange(r.Validate(_context, d));
            }
            issues.AddRange(Consistency(targets));
            issues = issues.Select(Withhold).ToList();
            var at = DateTimeOffset.UtcNow;
            if (reportDataset != null) Write(reportDataset, issues, at);
            return new ValidationReport(issues, reportDataset, at);
        }

        /// <summary>Declared constraints, checked against the data as it is (also catches data written before a constraint existed or loaded from outside).</summary>
        private IEnumerable<ValidationIssue> SchemaChecks(Dataset d)
        {
            if (!(d is DataTable t)) yield break;
            var s = t.Schema;
            foreach (var r in t.Records)
                foreach (var f in s.Fields)
                {
                    var v = r[f.Name];
                    if (v == null && !f.Nullable) yield return new ValidationIssue("schema.not_null", t.Name, r.Key, f.Name, null, "is missing but the field is not nullable");
                    if (v == null) continue;
                    object normalized = null; string err = null;
                    bool ok;
                    try { ok = DataValues.TryNormalize(v, f.Type, out normalized, out err, _context.Types); } catch (Exception ex) { ok = false; err = ex.Message; }
                    if (!ok) yield return new ValidationIssue("schema.type", t.Name, r.Key, f.Name, v, err);
                    if (f.Crs != null && v is Geometry g && g.Crs != null && CrsTransforms.Norm(g.Crs) != CrsTransforms.Norm(f.Crs))
                        yield return new ValidationIssue("schema.crs", t.Name, r.Key, f.Name, g.Crs, $"geometry is in {g.Crs}, the field declares {f.Crs}");
                }
            foreach (var f in s.Fields.Where(f => f.Unique))
                foreach (var g in t.Records.Where(r => r[f.Name] != null).GroupBy(r => r[f.Name], ValueEqualityComparer.Instance).Where(g => g.Count() > 1))
                    foreach (var r in g.Skip(1)) yield return new ValidationIssue("schema.unique", t.Name, r.Key, f.Name, r[f.Name], "duplicate value of a unique field");
            foreach (var fk in s.ForeignKeys)
            {
                if (!_context.Datasets.TryGet(fk.ReferencedDataset, out var target) || !(target is DataTable parent))
                {
                    yield return new ValidationIssue("schema.foreign_key", t.Name, null, string.Join(",", fk.Fields), fk.ReferencedDataset, $"referenced dataset '{fk.ReferencedDataset}' does not exist");
                    continue;
                }
                var refFields = fk.ReferencedFields ?? parent.Schema.PrimaryKey;
                if (refFields.Count != fk.Fields.Count)
                {
                    yield return new ValidationIssue("schema.foreign_key", t.Name, null, string.Join(",", fk.Fields), fk.ReferencedDataset,
                        $"'{fk.ReferencedDataset}' has no key matching {string.Join(",", fk.Fields)}; name the referenced fields");
                    continue;
                }
                var existing = new HashSet<ValuesKey>(parent.Records.Select(p => new ValuesKey(refFields.Select(x => p[x]).ToArray())));
                foreach (var r in t.Records)
                {
                    var vals = fk.Fields.Select(x => r[x]).ToArray();
                    if (vals.Any(v => v == null)) continue;
                    if (!existing.Contains(new ValuesKey(vals.Select((v, i) => DataValues.Normalize(v, parent.Schema[refFields[i]].Type)).ToArray())))
                        yield return new ValidationIssue("schema.foreign_key", t.Name, r.Key, string.Join(",", fk.Fields), vals.Length == 1 ? vals[0] : null,
                            $"no '{fk.ReferencedDataset}' row has {string.Join(",", vals.Select(DataValues.ToCanonicalString))}");
                }
            }
        }

        /// <summary>The same semantic type must use one unit, and geometries of a field one CRS (SPEC §13.2 单位与坐标系一致性).</summary>
        private IEnumerable<ValidationIssue> Consistency(IReadOnlyList<Dataset> datasets)
        {
            var fields = datasets.OfType<DataTable>().SelectMany(t => t.Schema.Fields.Select(f => (Table: t, Field: f))).ToList();
            foreach (var g in fields.Where(x => x.Field.SemanticType != null && x.Field.Unit != null).GroupBy(x => x.Field.SemanticType))
            {
                var units = g.Select(x => x.Field.Unit).Distinct().ToList();
                if (units.Count > 1)
                    foreach (var x in g.Where(x => x.Field.Unit != units[0]))
                        yield return new ValidationIssue("consistency.unit", x.Table.Name, null, x.Field.Name, x.Field.Unit,
                            $"semantic type '{g.Key}' uses units {string.Join(", ", units)}; convert before combining", IssueSeverity.Warning);
            }
            foreach (var (t, f) in fields.Where(x => x.Field.Type.Kind == DataTypeKind.Geometry))
            {
                var crs = t.Records.Select(r => (r[f.Name] as Geometry)?.Crs).Where(c => c != null).Select(CrsTransforms.Norm).Distinct().ToList();
                if (crs.Count > 1) yield return new ValidationIssue("consistency.crs", t.Name, null, f.Name, string.Join(",", crs), "geometries of one field use several coordinate systems", IssueSeverity.Warning);
            }
        }

        private void Write(string name, IReadOnlyList<ValidationIssue> issues, DateTimeOffset at)
        {
            var schema = Schema.Builder().Add("rule", DataType.String).Add("severity", DataType.String).Add("dataset", DataType.String)
                .Add("record_key", DataType.String).Add("field", DataType.String).Add("value", DataType.String).Add("message", DataType.String)
                .Add(new Field("checked_at", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Build();
            if (_context.Datasets.TryGet(name, out var existing) && !(existing is DataTable)) throw new InvalidOperationException($"'{name}' is not a table.");
            var t = existing as DataTable ?? _context.Datasets.CreateTable(name, schema, "Data quality issues (validation results)");
            t.Replace(issues.Select(i => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["rule"] = i.Rule, ["severity"] = i.Severity.ToString().ToLowerInvariant(), ["dataset"] = i.Dataset, ["record_key"] = i.Key?.ToString(),
                ["field"] = i.Field, ["value"] = i.Value is Geometry g ? g.ToWkt() : DataValues.ToCanonicalString(i.Value), ["message"] = i.Message, ["checked_at"] = at
            }), new WriteOptions { Source = "validation" });
        }
    }
}
