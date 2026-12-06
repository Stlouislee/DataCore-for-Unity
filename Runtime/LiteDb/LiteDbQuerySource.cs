#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Query;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// Exposes a LiteDB-backed table (the <see cref="LiteDbTabularDataset"/> API) to the query
    /// engine, evaluating filters and limits inside LiteDB (SPEC §7.2 算子下推, Database Engine).
    /// </summary>
    /// <remarks>
    /// <para>Only predicates whose LiteDB result provably equals the managed engine's are pushed:
    /// comparisons of a field with a literal, IS [NOT] NULL, IN over literals, AND and OR. NOT is
    /// declined (LiteDB and three-valued logic disagree on missing values). Each pushed predicate is
    /// compiled by <see cref="LiteDbPredicateCompiler"/>, which itself declines anything it cannot
    /// prove; when it declines at run time, the same predicate is evaluated row by row with the
    /// reference evaluator, so the result is identical either way.</para>
    /// <para>Field types: numeric columns are float64, text columns string, boolean bool; others
    /// are exposed as their canonical text.</para>
    /// </remarks>
    public sealed class LiteDbQuerySource : IPushdownSource
    {
        private readonly LiteDbTabularDataset _dataset;

        public LiteDbQuerySource(ITabularDataset dataset, string name = null)
        {
            _dataset = dataset as LiteDbTabularDataset ?? throw new ArgumentException("A LiteDB-backed table is required.", nameof(dataset));
            Name = name ?? dataset.Name;
            var b = Schema.Builder();
            foreach (var col in dataset.ColumnNames)
            {
                var t = dataset.GetColumnType(col) switch
                {
                    ColumnType.Numeric => DataType.Float64,
                    ColumnType.Boolean => DataType.Bool,
                    ColumnType.DateTime => DataType.Timestamp,   // instants, UTC
                    _ => DataType.String
                };
                b.Add(col, t);
            }
            Schema = b.Build();
        }

        public string Name { get; }
        public Schema Schema { get; }
        public bool IsRemote => false;
        public string EngineName => "litedb";

        /// <summary>Times the engine ran the filter vs fell back to row-by-row evaluation (diagnostics).</summary>
        public int EngineRuns { get; private set; }
        public int FallbackRuns { get; private set; }

        public IEnumerable<object[]> Scan(CancellationToken ct) => FullScan(ct);

        public bool CanFilter(ScalarExpr predicate) => Translate(predicate) != null && ColumnsVerified(predicate);

        /// <summary>
        /// Every referenced column holds only values of its declared family (or missing), checked
        /// against the data right now. A column that mixes types (the legacy API does not enforce
        /// column types) would compare differently in LiteDB than in the managed engine, which sees
        /// ill-typed cells as missing — so such filters are not pushed.
        /// </summary>
        private bool ColumnsVerified(ScalarExpr predicate)
        {
            var facts = _dataset.ColumnFacts;
            foreach (var name in predicate.ReferencedColumns())
            {
                var f = Field(new ColumnExpr(name));
                if (f == null) return false;
                bool ok = f.Type.Kind == DataTypeKind.Float64 ? facts.IsDoubleOrMissing(f.Name)
                        : f.Type.Kind == DataTypeKind.String && facts.IsTextOrMissing(f.Name);
                if (!ok) return false;
            }
            return true;
        }

        public IEnumerable<object[]> ScanWhere(ScalarExpr predicate, long? limit, CancellationToken ct)
        {
            var legacy = predicate != null ? Translate(predicate) : Predicate.True;
            if (legacy == null || (predicate != null && !ColumnsVerified(predicate)))
            {
                FallbackRuns++;
                return null; // the engine scans and filters with its own semantics
            }
            int max = limit.HasValue ? (int)Math.Min(limit.Value, int.MaxValue) : int.MaxValue;
            var rows = _dataset.TryFindRows(legacy, 0, max);
            if (rows == null)
            {
                FallbackRuns++;
                return null;
            }
            EngineRuns++;
            var dicts = rows.Select(r => (IReadOnlyDictionary<string, object>)Schema.Fields.ToDictionary(f => f.Name,
                f => r.Data.TryGetValue(f.Name, out var bv) ? BsonValueConverter.FromBsonValue(bv) : null));
            return Rows(dicts, ct);
        }

        private IEnumerable<object[]> FullScan(CancellationToken ct)
            => Rows(_dataset.Query().ToDictionaries().Select(d => (IReadOnlyDictionary<string, object>)d), ct);

        private IEnumerable<object[]> Rows(IEnumerable<IReadOnlyDictionary<string, object>> dicts, CancellationToken ct)
        {
            foreach (var d in dicts)
            {
                ct.ThrowIfCancellationRequested();
                var row = new object[Schema.Fields.Count];
                for (int i = 0; i < row.Length; i++)
                {
                    var f = Schema.Fields[i];
                    d.TryGetValue(f.Name, out var v);
                    row[i] = Convert(v, f.Type);
                }
                yield return row;
            }
        }

        private static object Convert(object v, DataType t)
        {
            if (v == null) return null;
            if (t.Kind == DataTypeKind.String && !(v is string)) return DataValues.ToCanonicalString(v);
            // A cell whose value does not fit the column's declared type is reported as missing.
            return DataValues.TryNormalize(v, t, out var n, out _) ? n : null;
        }

        /// <summary>The equivalent legacy predicate, or null when equivalence is not guaranteed.</summary>
        private Predicate Translate(ScalarExpr e)
        {
            switch (e)
            {
                case BinaryExpr b when b.Operator == BinaryOperator.And:
                    { var l = Translate(b.Left); var r = Translate(b.Right); return l != null && r != null ? Predicate.And(l, r) : null; }
                case BinaryExpr b when b.Operator == BinaryOperator.Or:
                    { var l = Translate(b.Left); var r = Translate(b.Right); return l != null && r != null ? Predicate.Or(l, r) : null; }
                case UnaryExpr u when u.Operand is ColumnExpr c && Field(c) != null:
                    return u.Operator == UnaryOperator.IsNull ? Predicate.IsNull(Field(c).Name)
                         : u.Operator == UnaryOperator.IsNotNull ? Predicate.IsNotNull(Field(c).Name) : null;
                case InExpr i when !i.Negated && i.ListParameter == null && i.Operand is ColumnExpr ic && Field(ic) != null
                                   && i.Values.All(v => v is LiteralExpr lv && lv.Value != null && Fits(Field(ic), lv)):
                    return Predicate.In(Field(ic).Name, i.Values.Select(v => Operand(Field(ic), (LiteralExpr)v)).ToArray());
                case BinaryExpr b:
                    {
                        var (col, lit, flipped) = b.Left is ColumnExpr lc && b.Right is LiteralExpr rl ? (lc, rl, false)
                            : b.Right is ColumnExpr rc && b.Left is LiteralExpr ll ? (rc, ll, true) : (null, null, false);
                        if (col == null || lit.Value == null) return null;
                        var f = Field(col);
                        if (f == null || !Fits(f, lit)) return null;
                        QueryOp? op = b.Operator switch
                        {
                            BinaryOperator.Equal => QueryOp.Eq,
                            BinaryOperator.NotEqual => QueryOp.Ne,
                            BinaryOperator.Less => flipped ? QueryOp.Gt : QueryOp.Lt,
                            BinaryOperator.LessOrEqual => flipped ? QueryOp.Ge : QueryOp.Le,
                            BinaryOperator.Greater => flipped ? QueryOp.Lt : QueryOp.Gt,
                            BinaryOperator.GreaterOrEqual => flipped ? QueryOp.Le : QueryOp.Ge,
                            BinaryOperator.StartsWith when !flipped => QueryOp.StartsWith,
                            BinaryOperator.EndsWith when !flipped => QueryOp.EndsWith,
                            BinaryOperator.Contains when !flipped => QueryOp.Contains,
                            _ => null
                        };
                        return op.HasValue ? Predicate.Compare(f.Name, op.Value, Operand(f, lit)) : null;
                    }
                default:
                    return null;
            }
        }

        private Field Field(ColumnExpr c)
        {
            string name = c.Name;
            if (!Schema.Contains(name) && name.StartsWith(Name + ".", StringComparison.Ordinal)) name = name.Substring(Name.Length + 1);
            return Schema.TryGetField(name, out var f) ? f : null;
        }

        /// <summary>Same value family as the field, so both engines compare the same way.</summary>
        private static bool Fits(Field f, LiteralExpr lit)
            => f.Type.Kind == DataTypeKind.Float64 ? lit.Type.IsNumeric
             : f.Type.Kind == DataTypeKind.String && lit.Type.IsText;

        private static object Operand(Field f, LiteralExpr lit)
            => f.Type.Kind == DataTypeKind.Float64 ? (object)TypeRules.ToDouble(lit.Value) : lit.Value;
    }
}
