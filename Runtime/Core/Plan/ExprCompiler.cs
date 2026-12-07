using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    /// <summary>An output field of a plan node.</summary>
    public sealed class QueryField
    {
        public QueryField(string name, DataType type, string qualifier = null, Field source = null, string dataset = null)
        {
            Name = name;
            Type = type;
            Qualifier = qualifier;
            Source = source;
            Dataset = dataset;
        }

        /// <summary>Dataset the field was read from (unlike <see cref="Qualifier"/>, not changed by aliases).</summary>
        public string Dataset { get; }

        public string Name { get; }
        public DataType Type { get; }

        /// <summary>Input alias the field came from (join disambiguation).</summary>
        public string Qualifier { get; }

        /// <summary>Schema field it was read from, if any (keeps unit, semantic type, …).</summary>
        public Field Source { get; }

        /// <summary>The name without qualifier.</summary>
        public string BaseName => Qualifier != null && Name.StartsWith(Qualifier + ".", StringComparison.Ordinal) ? Name.Substring(Qualifier.Length + 1) : Name;

        internal QueryField Renamed(string name) => new QueryField(name, Type, Qualifier, Source, Dataset);
        internal QueryField Unqualified(string name) => new QueryField(name, Type, null, Source, Dataset);

        /// <summary>A schema field carrying the source metadata under this name and type.</summary>
        public Field ToField()
        {
            var f = new Field(Name, Type);
            if (Source == null) return f;
            if (Source.Unit != null) f = f.WithUnit(Source.Unit);
            if (Source.SemanticType != null) f = f.WithSemanticType(Source.SemanticType);
            if (Source.Description != null) f = f.WithDescription(Source.Description);
            if (Source.Crs != null) f = f.WithCrs(Source.Crs);
            foreach (var r in Source.Roles.Where(r => r != FieldRoles.PrimaryKey)) f = f.WithRole(r);
            return f;
        }

        public override string ToString() => $"{Name}: {Type}";
    }

    /// <summary>Resolves column references against a node's input fields.</summary>
    internal sealed class Scope
    {
        public Scope(IReadOnlyList<QueryField> fields) { Fields = fields; }

        public IReadOnlyList<QueryField> Fields { get; }

        /// <summary>Stands for the field with the event-time role (SPEC §5.3), so time filters need not name it.</summary>
        public const string EventTime = "$event_time";

        /// <summary>Stands for the geometry field (SPEC §9.1 Spatial Selection on any spatial dataset).</summary>
        public const string GeometryField = "$geometry";

        public int Resolve(string name, string path)
        {
            if (name == GeometryField)
            {
                var geo = Enumerable.Range(0, Fields.Count).Where(i => Fields[i].Type.Kind == DataTypeKind.Geometry).ToList();
                if (geo.Count == 1) return geo[0];
                throw new QueryValidationException(geo.Count == 0 ? "No geometry field here." : "Several geometry fields here; name one.", path);
            }
            if (name == EventTime)
            {
                var roles = Enumerable.Range(0, Fields.Count).Where(i => Fields[i].Source != null && Fields[i].Source.HasRole(FieldRoles.EventTime)).ToList();
                if (roles.Count == 1) return roles[0];
                throw new QueryValidationException(roles.Count == 0 ? "No field has the event_time role; name the time field." : "Several fields have the event_time role; name the time field.", path);
            }
            int exact = -1;
            for (int i = 0; i < Fields.Count; i++)
                if (Fields[i].Name == name) { if (exact >= 0) throw Ambiguous(name, path); exact = i; }
            if (exact >= 0) return exact;

            int dot = name.IndexOf('.');
            if (dot > 0)
            {
                string q = name.Substring(0, dot), n = name.Substring(dot + 1);
                var hits = Enumerable.Range(0, Fields.Count).Where(i => Fields[i].Qualifier == q && Fields[i].BaseName == n).ToList();
                if (hits.Count == 1) return hits[0];
                if (hits.Count > 1) throw Ambiguous(name, path);
            }

            var byBase = Enumerable.Range(0, Fields.Count).Where(i => Fields[i].BaseName == name).ToList();
            if (byBase.Count == 1) return byBase[0];
            if (byBase.Count > 1) throw Ambiguous(name, path);
            throw new QueryValidationException($"Unknown field '{name}'. Available: {string.Join(", ", Fields.Select(f => f.Name))}.", path);
        }

        private QueryValidationException Ambiguous(string name, string path)
            => new QueryValidationException($"Field '{name}' is ambiguous; qualify it ({string.Join(", ", Fields.Where(f => f.BaseName == name || f.Name == name).Select(f => f.Qualifier + "." + f.BaseName))}).", path);
    }

    /// <summary>Values (and optionally declared types) for a query's parameters.</summary>
    public sealed class ParameterValues
    {
        private readonly Dictionary<string, (object Value, DataType Type, bool HasValue)> _values = new Dictionary<string, (object, DataType, bool)>(StringComparer.Ordinal);

        public static readonly ParameterValues None = new ParameterValues();

        public ParameterValues Set(string name, object value, DataType type = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A parameter needs a name.", nameof(name));
            _values[name] = (value, type, true);
            return this;
        }

        /// <summary>Declares a parameter's type without a value (enough to validate a plan).</summary>
        public ParameterValues Declare(string name, DataType type)
        {
            _values[name] = (null, type ?? throw new ArgumentNullException(nameof(type)), false);
            return this;
        }

        public bool TryGet(string name, out object value, out DataType type, out bool hasValue)
        {
            if (_values.TryGetValue(name, out var v)) { value = v.Value; type = v.Type; hasValue = v.HasValue; return true; }
            value = null; type = null; hasValue = false;
            return false;
        }

        public IEnumerable<string> Names => _values.Keys;
    }

    /// <summary>A compiled scalar expression.</summary>
    internal sealed class Compiled
    {
        public Compiled(DataType type, Func<object[], object> eval, bool constant = false)
        {
            Type = type;
            Eval = eval;
            IsConstant = constant;
        }

        public DataType Type { get; }
        public Func<object[], object> Eval { get; }
        public bool IsConstant { get; }

        /// <summary>Vectorized form over a chunk's selected rows, or null (then <see cref="Columnar.Fallback"/> runs <see cref="Eval"/> per row).</summary>
        public Func<Chunk, int[], int, ColumnVector> Vec { get; set; }

        /// <summary>Input columns the expression reads, or null when unknown (all).</summary>
        public int[] Refs { get; set; }

        internal Compiled With(Func<Chunk, int[], int, ColumnVector> vec, int[] refs) { Vec = vec; Refs = refs; return this; }

        internal static int[] RefsOf(params Compiled[] parts)
        {
            var set = new SortedSet<int>();
            foreach (var p in parts)
            {
                if (p == null) continue;
                if (p.Refs == null && !p.IsConstant) return null;
                if (p.Refs != null) set.UnionWith(p.Refs);
            }
            var a = new int[set.Count];
            set.CopyTo(a);
            return a;
        }
    }

    /// <summary>
    /// Type-checks expressions and turns them into closures (no runtime code generation, so it
    /// works under IL2CPP). Comparisons use <see cref="DataValues.Compare"/>; logic is
    /// three-valued (a comparison with a missing value is missing, and filters keep only true).
    /// </summary>
    internal sealed class ExprCompiler
    {
        private readonly QueryEnvironment _env;

        public ExprCompiler(QueryEnvironment env) { _env = env; }

        public Compiled Compile(ScalarExpr e, Scope scope, string path)
        {
            switch (e)
            {
                case LiteralExpr l:
                    { var v = l.Value; return new Compiled(l.Type, _ => v, true) { Refs = Array.Empty<int>() }; }
                case ColumnExpr c:
                    {
                        int i = scope.Resolve(c.Name, path);
                        return new Compiled(scope.Fields[i].Type, row => row[i]).With((ch, sel, n) => ch.Columns[i], new[] { i });
                    }
                case ParameterExpr p:
                    {
                        var (value, type) = _env.Parameter(p.Name, path);
                        return new Compiled(type, _ => value, true) { Refs = Array.Empty<int>() };
                    }
                case UnaryExpr u: return Unary(u, scope, path);
                case BinaryExpr b: return Binary(b, scope, path);
                case InExpr i: return In(i, scope, path);
                case InSubqueryExpr s: return InSubquery(s, scope, path);
                case ExistsExpr x:
                    {
                        var sub = _env.CompileSubplan(x.Query, path + "/exists");
                        bool neg = x.Negated;
                        bool? cached = null;
                        return new Compiled(DataType.Bool, _ => (cached ??= sub.Run(_env).Any()) != neg) { Refs = Array.Empty<int>() };
                    }
                case CallExpr call: return Call(call, scope, path);
                case SelectionExpr sel: return Selection(sel, scope, path);
                case CaseExpr cs: return Case(cs, scope, path);
                case CastExpr cast:
                    {
                        var inner = Compile(cast.Operand, scope, path);
                        var target = cast.Type;
                        return new Compiled(target, row =>
                        {
                            var v = inner.Eval(row);
                            if (!DataValues.TryCast(v, target, out var r, out var err, _env.Types))
                                throw new QueryExecutionException($"{path}: cast failed: {err}");
                            return r;
                        }, inner.IsConstant) { Refs = inner.Refs };
                    }
                default:
                    throw new QueryValidationException($"Unsupported expression '{e.Kind}'.", path);
            }
        }

        public Compiled CompilePredicate(ScalarExpr e, Scope scope, string path)
        {
            var c = Compile(e, scope, path);
            if (c.Type.Kind != DataTypeKind.Bool && c.Type.Kind != DataTypeKind.Null) throw new QueryValidationException($"A condition must be boolean, not {c.Type}.", path);
            return c;
        }

        private Compiled Unary(UnaryExpr u, Scope scope, string path)
        {
            var a = Compile(u.Operand, scope, path);
            switch (u.Operator)
            {
                case UnaryOperator.IsNull:
                case UnaryOperator.IsNotNull:
                    {
                        bool isNull = u.Operator == UnaryOperator.IsNull;
                        return new Compiled(DataType.Bool, r => (a.Eval(r) == null) == isNull).With((ch, sel, n) =>
                        {
                            var v = Columnar.Eval(a, ch, sel, n);
                            var o = new BoolVec(ch.Count);
                            for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; o.Values[i] = v.IsNull(i) == isNull; }
                            return o;
                        }, a.Refs);
                    }
                case UnaryOperator.Not:
                    if (a.Type.Kind != DataTypeKind.Bool && a.Type.Kind != DataTypeKind.Null) throw new QueryValidationException($"NOT needs a boolean, not {a.Type}.", path);
                    return new Compiled(DataType.Bool, r => a.Eval(r) is bool b ? (object)!b : null).With((ch, sel, n) =>
                    {
                        var v = Columnar.Eval(a, ch, sel, n);
                        var o = new BoolVec(ch.Count);
                        for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; o.Set(i, v.Get(i) is bool b ? (object)!b : null); }
                        return o;
                    }, a.Refs);
                case UnaryOperator.Negate:
                    if (!a.Type.IsNumeric && a.Type.Kind != DataTypeKind.Duration) throw new QueryValidationException($"Cannot negate {a.Type}.", path);
                    var t = a.Type.IsInteger ? DataType.Int64 : a.Type;
                    return new Compiled(t, r => a.Eval(r) switch
                    {
                        null => null,
                        double d => -d,
                        float f => -f,
                        decimal m => -m,
                        TimeSpan s => s.Negate(),
                        object o => (object)checked(-TypeRules.ToInt64(o))
                    }) { Refs = a.Refs };
            }
            throw new QueryValidationException($"Unknown unary operator {u.Operator}.", path);
        }

        private Compiled Binary(BinaryExpr b, Scope scope, string path)
        {
            var l = Compile(b.Left, scope, path);
            var r = Compile(b.Right, scope, path);
            switch (b.Operator)
            {
                case BinaryOperator.And:
                case BinaryOperator.Or:
                    if ((l.Type.Kind != DataTypeKind.Bool && l.Type.Kind != DataTypeKind.Null) || (r.Type.Kind != DataTypeKind.Bool && r.Type.Kind != DataTypeKind.Null))
                        throw new QueryValidationException($"{b.Operator} needs booleans, not {l.Type} and {r.Type}.", path);
                    {
                        bool and = b.Operator == BinaryOperator.And;
                        // AND stops at false, OR at true: the right side runs only where the left did not decide.
                        Func<object, bool> undecided = x => !(x is bool xb && xb != and);
                        Func<object[], object> eval = and
                            ? (Func<object[], object>)(row =>
                            {
                                var x = l.Eval(row);
                                if (x is bool xb && !xb) return false;
                                var y = r.Eval(row);
                                if (y is bool yb && !yb) return false;
                                return x == null || y == null ? null : (object)true;
                            })
                            : row =>
                            {
                                var x = l.Eval(row);
                                if (x is bool xb && xb) return true;
                                var y = r.Eval(row);
                                if (y is bool yb && yb) return true;
                                return x == null || y == null ? null : (object)false;
                            };
                        return new Compiled(DataType.Bool, eval).With((ch, sel, n) =>
                        {
                            var o = new BoolVec(ch.Count);
                            var x = Columnar.Eval(l, ch, sel, n);
                            int m = n;
                            var rest = Columnar.Where(x, sel, ref m, undecided);
                            var y = Columnar.Eval(r, ch, rest, m);
                            var open = Arena.Bools(ch.Count);
                            for (int k = 0; k < m; k++) open[rest[k]] = true;
                            for (int k = 0; k < n; k++)
                            {
                                int i = sel == null ? k : sel[k];
                                var xv = x.Get(i);
                                if (!open[i]) { o.Set(i, !and); continue; }
                                var yv = y.Get(i);
                                if (yv is bool yb && yb != and) { o.Set(i, !and); continue; }
                                o.Set(i, xv == null || yv == null ? null : (object)and);
                            }
                            return o;
                        }, Compiled.RefsOf(l, r));
                    }

                case BinaryOperator.Equal:
                case BinaryOperator.NotEqual:
                case BinaryOperator.Less:
                case BinaryOperator.LessOrEqual:
                case BinaryOperator.Greater:
                case BinaryOperator.GreaterOrEqual:
                    {
                        if (!TypeRules.Comparable(l.Type, r.Type))
                            throw new QueryValidationException($"Cannot compare {l.Type} with {r.Type}.", path);
                        bool equality = b.Operator == BinaryOperator.Equal || b.Operator == BinaryOperator.NotEqual;
                        if (l.Type.Kind == DataTypeKind.Null || r.Type.Kind == DataTypeKind.Null)
                            return new Compiled(DataType.Bool, _ => null, true); // anything compared with NULL is unknown
                        if (!equality && !(l.Type.IsOrderable && r.Type.IsOrderable))
                            throw new QueryValidationException($"{l.Type} values have no order.", path);
                        var op = b.Operator;
                        var cmp = new Compiled(DataType.Bool, row =>
                        {
                            var x = l.Eval(row);
                            if (x == null) return null;
                            var y = r.Eval(row);
                            if (y == null) return null;
                            if (equality)
                            {
                                bool eq = ValueEqualityComparer.Instance.Equals(x, y) || (x is not string && DataValues.Compare(x, y) == 0 && IsNumber(x) && IsNumber(y));
                                return op == BinaryOperator.Equal ? eq : !eq;
                            }
                            int c = DataValues.Compare(x, y);
                            return op switch
                            {
                                BinaryOperator.Less => c < 0,
                                BinaryOperator.LessOrEqual => c <= 0,
                                BinaryOperator.Greater => c > 0,
                                _ => c >= 0
                            };
                        });
                        return cmp.With((ch, sel, n) =>
                        {
                            // The right side runs only where the left is present, as in the row engine.
                            var x = Columnar.Eval(l, ch, sel, n);
                            int m = n;
                            var s1 = Columnar.NonNull(x, sel, ref m);
                            var y = Columnar.Eval(r, ch, s1, m);
                            var s2 = Columnar.NonNull(y, s1, ref m);
                            return Columnar.Compare(op, x, y, ch.Count, s2, m);
                        }, Compiled.RefsOf(l, r));
                    }

                case BinaryOperator.Like:
                case BinaryOperator.StartsWith:
                case BinaryOperator.EndsWith:
                case BinaryOperator.Contains:
                    {
                        if (l.Type.Kind == DataTypeKind.Null || r.Type.Kind == DataTypeKind.Null) return new Compiled(DataType.Bool, _ => null, true);
                        if (!l.Type.IsText || !r.Type.IsText) throw new QueryValidationException($"{b.Operator} needs text, not {l.Type} and {r.Type}.", path);
                        var op = b.Operator;
                        return new Compiled(DataType.Bool, row =>
                        {
                            if (!(l.Eval(row) is string s) || !(r.Eval(row) is string p)) return null;
                            return op switch
                            {
                                BinaryOperator.StartsWith => s.StartsWith(p, StringComparison.Ordinal),
                                BinaryOperator.EndsWith => s.EndsWith(p, StringComparison.Ordinal),
                                BinaryOperator.Contains => s.IndexOf(p, StringComparison.Ordinal) >= 0,
                                _ => Like(s, 0, p, 0)
                            };
                        }) { Refs = Compiled.RefsOf(l, r) };
                    }

                default:
                    return Arithmetic(b.Operator, l, r, path);
            }
        }

        private static bool IsNumber(object v) => v is int || v is long || v is uint || v is ulong || v is decimal || v is double || v is float;

        private Compiled Arithmetic(BinaryOperator op, Compiled l, Compiled r, string path)
        {
            if (l.Type.Kind == DataTypeKind.Null || r.Type.Kind == DataTypeKind.Null)
            {
                var other = l.Type.Kind == DataTypeKind.Null ? r.Type : l.Type;
                return new Compiled(other.IsInteger ? DataType.Int64 : other, _ => null, true);
            }
            if (l.Type.IsNumeric && r.Type.IsNumeric)
            {
                var t = op == BinaryOperator.Divide && l.Type.IsInteger && r.Type.IsInteger ? DataType.Float64 : TypeRules.Arithmetic(l.Type, r.Type);
                return new Compiled(t, row => TypeRules.Apply(op, l.Eval(row), r.Eval(row), t), l.IsConstant && r.IsConstant)
                    .With((ch, sel, n) => Columnar.Arithmetic(op, Columnar.Eval(l, ch, sel, n), Columnar.Eval(r, ch, sel, n), t, ch.Count, sel, n), Compiled.RefsOf(l, r));
            }
            if (op == BinaryOperator.Add && l.Type.IsText && r.Type.IsText)
                return new Compiled(DataType.String, row => l.Eval(row) is string a && r.Eval(row) is string c ? a + c : null) { Refs = Compiled.RefsOf(l, r) };
            if (l.Type.Kind == DataTypeKind.Timestamp && r.Type.Kind == DataTypeKind.Timestamp && op == BinaryOperator.Subtract)
                return new Compiled(DataType.Duration, row => l.Eval(row) is DateTimeOffset a && r.Eval(row) is DateTimeOffset c ? (object)(a - c) : null) { Refs = Compiled.RefsOf(l, r) };
            if (l.Type.Kind == DataTypeKind.Timestamp && r.Type.Kind == DataTypeKind.Duration && (op == BinaryOperator.Add || op == BinaryOperator.Subtract))
                return new Compiled(DataType.Timestamp, row => l.Eval(row) is DateTimeOffset a && r.Eval(row) is TimeSpan s ? (object)(op == BinaryOperator.Add ? a + s : a - s) : null) { Refs = Compiled.RefsOf(l, r) };
            if (l.Type.Kind == DataTypeKind.Duration && r.Type.Kind == DataTypeKind.Duration && (op == BinaryOperator.Add || op == BinaryOperator.Subtract))
                return new Compiled(DataType.Duration, row => l.Eval(row) is TimeSpan a && r.Eval(row) is TimeSpan s ? (object)(op == BinaryOperator.Add ? a + s : a - s) : null) { Refs = Compiled.RefsOf(l, r) };
            if (l.Type.Kind == DataTypeKind.Date && r.Type.Kind == DataTypeKind.Date && op == BinaryOperator.Subtract)
                return new Compiled(DataType.Int64, row => l.Eval(row) is DcDate a && r.Eval(row) is DcDate c ? (object)(long)(a.DaysSinceEpoch - c.DaysSinceEpoch) : null) { Refs = Compiled.RefsOf(l, r) };
            throw new QueryValidationException($"Operator {op} does not apply to {l.Type} and {r.Type}.", path);
        }

        /// <summary>SQL LIKE: <c>%</c> any run, <c>_</c> one character, ordinal.</summary>
        internal static bool Like(string s, int i, string p, int j)
        {
            while (j < p.Length)
            {
                char c = p[j];
                if (c == '%')
                {
                    while (j < p.Length && p[j] == '%') j++;
                    if (j == p.Length) return true;
                    for (int k = i; k <= s.Length; k++) if (Like(s, k, p, j)) return true;
                    return false;
                }
                if (i >= s.Length) return false;
                if (c != '_' && c != s[i]) return false;
                i++; j++;
            }
            return i == s.Length;
        }

        private Compiled In(InExpr e, Scope scope, string path)
        {
            var operand = Compile(e.Operand, scope, path);
            List<object> constants = null;
            List<Compiled> dynamic = null;
            if (e.ListParameter != null)
            {
                var (value, _) = _env.Parameter(e.ListParameter, path, list: true);
                constants = new List<object>();
                if (value != null)
                    foreach (var item in (IEnumerable)value)
                    {
                        if (!DataValues.TryNormalize(item, operand.Type, out var n, out var err, _env.Types))
                            throw new QueryValidationException($"Parameter '{e.ListParameter}' holds a value that is not {operand.Type}: {err}", path);
                        constants.Add(n);
                    }
            }
            else
            {
                var compiled = e.Values.Select(v => Compile(v, scope, path)).ToList();
                foreach (var c in compiled)
                    if (!TypeRules.Comparable(operand.Type, c.Type)) throw new QueryValidationException($"IN list value of type {c.Type} cannot match {operand.Type}.", path);
                if (compiled.All(c => c.IsConstant)) constants = compiled.Select(c => c.Eval(null)).ToList();
                else dynamic = compiled;
            }
            bool neg = e.Negated;
            if (constants != null)
            {
                var set = new HashSet<object>(constants.Where(c => c != null), ValueEqualityComparer.Instance);
                bool hasNull = constants.Any(c => c == null);
                // For int64 columns: the same set as longs, built once (null when a constant is not an integer).
                var longSet = new Lazy<HashSet<long>>(() => constants.All(c => c == null || c is long || c is int)
                    ? new HashSet<long>(constants.Where(c => c != null).Select(c => c is long cl ? cl : (int)c)) : null);
                return new Compiled(DataType.Bool, row =>
                {
                    var v = operand.Eval(row);
                    if (v == null) return null;
                    if (set.Contains(v)) return !neg;
                    return hasNull ? null : (object)neg;
                }).With((ch, sel, n) =>
                {
                    var x = Columnar.Eval(operand, ch, sel, n);
                    var o = new BoolVec(ch.Count);
                    var lx = Columnar.Longs(x, sel, n);
                    var longs = lx != null ? longSet.Value : null;
                    for (int k = 0; k < n; k++)
                    {
                        int i = sel == null ? k : sel[k];
                        if (x.IsNull(i)) { o.Set(i, null); continue; }
                        bool hit = longs != null ? longs.Contains(lx[i]) : set.Contains(x.Get(i));
                        o.Set(i, hit ? !neg : hasNull ? null : (object)neg);
                    }
                    return o;
                }, operand.Refs);
            }
            return new Compiled(DataType.Bool, row =>
            {
                var v = operand.Eval(row);
                if (v == null) return null;
                bool sawNull = false;
                foreach (var c in dynamic)
                {
                    var x = c.Eval(row);
                    if (x == null) { sawNull = true; continue; }
                    if (DataValues.Compare(v, x) == 0) return !neg;
                }
                return sawNull ? null : (object)neg;
            }) { Refs = Compiled.RefsOf(new[] { operand }.Concat(dynamic).ToArray()) };
        }

        private Compiled InSubquery(InSubqueryExpr e, Scope scope, string path)
        {
            var operand = Compile(e.Operand, scope, path);
            var sub = _env.CompileSubplan(e.Query, path + "/in");
            if (sub.Fields.Count != 1) throw new QueryValidationException("An IN subquery must return exactly one field.", path);
            if (!TypeRules.Comparable(operand.Type, sub.Fields[0].Type)) throw new QueryValidationException($"IN subquery returns {sub.Fields[0].Type}, which cannot match {operand.Type}.", path);
            HashSet<object> set = null;
            bool hasNull = false;
            bool neg = e.Negated;
            return new Compiled(DataType.Bool, row =>
            {
                if (set == null)
                {
                    set = new HashSet<object>(ValueEqualityComparer.Instance);
                    foreach (var r in sub.Run(_env)) { if (r[0] == null) hasNull = true; else set.Add(r[0]); }
                }
                var v = operand.Eval(row);
                if (v == null) return null;
                if (set.Contains(v)) return !neg;
                return hasNull ? null : (object)neg;
            }) { Refs = operand.Refs };
        }

        private Compiled Selection(SelectionExpr e, Scope scope, string path)
        {
            if (!_env.Context.Selections.TryGet(e.Selection, out var selection))
                throw new QueryValidationException($"Unknown selection '{e.Selection}'.", path);
            _env.SelectionsRead[selection.Name] = selection.Version;
            _env.Stamps["selection:" + selection.Name] = selection.Stamp;
            string field = e.Field;
            if (selection.EntityType != null) _env.Stamps["identity"] = _env.Context.Identity.Stamp;
            if (field == null && selection.EntityType != null)
            {
                // Entity-typed selection: the mapping of the dataset the field was read from (aliases do not matter).
                foreach (var f in scope.Fields)
                {
                    var mapped = _env.Context.Identity.FieldFor(f.Dataset ?? f.Qualifier ?? "", selection.EntityType);
                    if (mapped != null && mapped == (f.Source?.Name ?? f.BaseName)) { field = f.Name; break; }
                }
                if (field == null)
                    throw new QueryValidationException($"No field here is mapped to entity type '{selection.EntityType}'; map one with context.Identity.Map or give the field.", path);
            }
            var dataset = field != null ? scope.Fields.Where(f => f.Name == field || f.BaseName == field).Select(f => f.Dataset ?? f.Qualifier).FirstOrDefault() : null;
            var predicate = selection.ToPredicate(field, dataset);
            if (predicate == null) return new Compiled(DataType.Bool, _ => e.EmptyMatches, true) { Refs = Array.Empty<int>() };
            return CompilePredicate(predicate, scope, path + "/selection:" + selection.Name);
        }

        private Compiled Call(CallExpr call, Scope scope, string path)
        {
            if (!_env.Functions.TryGetScalar(call.Function, out var fn))
            {
                string hint = _env.Functions.TryGetAggregate(call.Function, out _) ? " It is an aggregate; use it in an aggregate node." : "";
                throw new QueryValidationException($"Unknown function '{call.Function}'.{hint}", path);
            }
            var args = call.Args.Select(a => Compile(a, scope, path)).ToList();
            if (!fn.TryResolve(args.Select(a => a.Type).ToList(), out var type, out var error))
                throw new QueryValidationException($"{call.Function}: {error}", path);
            if (!fn.IsDeterministic) _env.NonDeterministic = true;
            return new Compiled(type, row =>
            {
                var values = new object[args.Count];
                for (int i = 0; i < values.Length; i++) values[i] = args[i].Eval(row);
                try { return DataValues.Normalize(fn.Invoke(values), type, _env.Types); }
                catch (DataCoreException) { throw; }
                catch (Exception ex) { throw new QueryExecutionException($"{path}: {call.Function} failed: {ex.Message}", ex); }
            }, fn.IsDeterministic && args.All(a => a.IsConstant)) { Refs = Compiled.RefsOf(args.ToArray()) };
        }

        private Compiled Case(CaseExpr c, Scope scope, string path)
        {
            var whens = c.Branches.Select(b => (When: CompilePredicate(b.When, scope, path), Then: Compile(b.Then, scope, path))).ToList();
            var otherwise = c.Else != null ? Compile(c.Else, scope, path) : null;
            DataType type = whens[0].Then.Type;
            foreach (var t in whens.Skip(1).Select(w => w.Then.Type).Concat(otherwise != null ? new[] { otherwise.Type } : Array.Empty<DataType>()))
                if (!TypeRules.TryCommon(type, t, out type)) throw new QueryValidationException($"CASE branches have no common type ({whens[0].Then.Type}, {t}).", path);
            var result = type;
            return new Compiled(result, row =>
            {
                foreach (var (w, t) in whens)
                    if (w.Eval(row) is bool b && b) return DataValues.Normalize(t.Eval(row), result);
                return otherwise != null ? DataValues.Normalize(otherwise.Eval(row), result) : null;
            }) { Refs = Compiled.RefsOf(whens.SelectMany(w => new[] { w.When, w.Then }).Concat(new[] { otherwise }).ToArray()) };
        }
    }
}
