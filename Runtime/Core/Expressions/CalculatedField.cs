#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;

namespace AroAro.DataCore.Expressions
{
    /// <summary>
    /// A named formula over a dataset's columns.
    /// </summary>
    /// <remarks>
    /// Holds the source text as well as the parsed tree, because the text is what the user wrote and
    /// what they must see again when they reopen it. Round-tripping through <see cref="Expr.ToString"/>
    /// would return something equivalent but not identical — every optional paren normalised away —
    /// and a field that silently rewrites what someone typed erodes trust in it.
    /// </remarks>
    public sealed class CalculatedField
    {
        /// <summary>The column name this field produces.</summary>
        public string Name { get; }

        /// <summary>The formula exactly as written.</summary>
        public string Formula { get; }

        /// <summary>The parsed formula.</summary>
        public Expr Expression { get; }

        /// <summary>What the formula produces.</summary>
        public ExprType ResultType { get; }

        /// <summary>The storage type a materialised column needs.</summary>
        public ColumnType StorageType => ResultType switch
        {
            ExprType.Number => ColumnType.Numeric,
            ExprType.Boolean => ColumnType.Boolean,
            ExprType.Date => ColumnType.DateTime,
            _ => ColumnType.String
        };

        /// <summary>The columns the formula reads.</summary>
        public IReadOnlyList<string> Dependencies { get; }

        CalculatedField(
            string name, string formula, Expr expression, ExprType resultType,
            IReadOnlyList<string> dependencies)
        {
            Name = name;
            Formula = formula;
            Expression = expression;
            ResultType = resultType;
            Dependencies = dependencies;
        }

        /// <summary>
        /// Parses and validates a formula against a dataset.
        /// </summary>
        /// <remarks>
        /// Validation happens here, before a single row is touched — the property that a grammar has
        /// and generated code does not. A misspelled column or a type mismatch is reported while the
        /// user is still looking at the formula, rather than part-way through a long evaluation.
        /// </remarks>
        public static bool TryCreate(
            ITabularDataset dataset, string name, string formula,
            out CalculatedField field, out string error)
        {
            field = null;

            if (dataset == null) throw new ArgumentNullException(nameof(dataset));

            if (string.IsNullOrWhiteSpace(name))
            {
                error = "The field needs a name.";
                return false;
            }

            name = name.Trim();

            if (dataset.HasColumn(name))
            {
                error = $"'{name}' already exists in this dataset. Choose another name.";
                return false;
            }

            var schema = new Dictionary<string, ColumnType>(StringComparer.Ordinal);
            foreach (string column in dataset.ColumnNames)
            {
                schema[column] = dataset.GetColumnType(column);
            }

            if (!ExprParser.TryParse(formula, schema, out Expr expr, out ExprType type, out error))
            {
                return false;
            }

            var dependencies = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var collected = new List<string>();
            expr.CollectColumns(collected);
            foreach (string c in collected)
            {
                if (seen.Add(c))
                {
                    dependencies.Add(c);
                }
            }

            // A formula that reads nothing is a constant. Allowed — a target line of 100 is a
            // legitimate thing to want — but worth being deliberate about rather than an accident.
            field = new CalculatedField(name, formula, expr, type, dependencies);
            error = null;
            return true;
        }

        /// <summary>
        /// Evaluates the formula for one row's worth of values.
        /// </summary>
        public ExprValue Evaluate(IRowContext row) => Expression.Evaluate(row);

        public override string ToString() => $"{Name} = {Formula}";
    }

    /// <summary>
    /// Adds calculated fields to a dataset.
    /// </summary>
    public static class CalculatedFieldExtensions
    {
        /// <summary>
        /// Computes a formula over every row and stores the result as a new column.
        /// </summary>
        /// <param name="dataset">The dataset to extend.</param>
        /// <param name="name">The new column's name.</param>
        /// <param name="formula">The formula.</param>
        /// <param name="error">Why it could not be added.</param>
        /// <param name="missingCount">
        /// How many rows produced no value. Reported rather than hidden: a formula that yields
        /// nothing for a third of the table is usually a mistake in the formula, and the user can
        /// only see that if they are told.
        /// </param>
        /// <remarks>
        /// Materialised rather than computed on read. A stored column can be filtered, grouped,
        /// aggregated and pushed down by every existing code path with no special handling, whereas
        /// a virtual column would have to be understood by each of them separately. The cost is that
        /// it does not track later edits to its inputs — which is why <see cref="CalculatedField.Dependencies"/>
        /// is exposed, so a caller that cares can tell when a recompute is due.
        /// </remarks>
        public static bool TryAddCalculatedColumn(
            this ITabularDataset dataset, string name, string formula,
            out string error, out int missingCount)
        {
            missingCount = 0;

            if (!CalculatedField.TryCreate(dataset, name, formula, out CalculatedField field, out error))
            {
                return false;
            }

            int rowCount = dataset.RowCount;
            if (rowCount > DataCoreLimitsBridge.MaxImportRows)
            {
                error = $"This dataset has {rowCount:N0} rows, more than the "
                      + $"{DataCoreLimitsBridge.MaxImportRows:N0} a calculated column will process.";
                return false;
            }

            var context = new DatasetRowContext(dataset);
            var values = new List<ExprValue>(rowCount);

            int index = 0;
            foreach (Dictionary<string, object> row in dataset.GetRows(0, rowCount))
            {
                context.SetRow(row);
                ExprValue v = field.Evaluate(context);
                if (v.IsMissing)
                {
                    missingCount++;
                }

                values.Add(v);
                index++;
            }

            // Pad if the enumeration returned fewer rows than advertised, so the column's length
            // always matches the table's rather than silently shifting every later row up.
            while (values.Count < rowCount)
            {
                values.Add(ExprValue.Missing);
                missingCount++;
            }

            return TryStore(dataset, field, values, out error);
        }

        static bool TryStore(
            ITabularDataset dataset, CalculatedField field, List<ExprValue> values, out string error)
        {
            error = null;

            try
            {
                if (field.StorageType == ColumnType.Numeric)
                {
                    var numbers = new double[values.Count];
                    for (int i = 0; i < values.Count; i++)
                    {
                        numbers[i] = values[i].IsMissing
                            ? MissingValue.Numeric
                            : values[i].AsNumber;
                    }

                    dataset.AddNumericColumn(field.Name, numbers);
                    return true;
                }

                // A computed date must be stored *as* a date, or it silently loses temporal
                // grouping, date predicates and time axes — the very things someone writing
                // datetrunc() is reaching for. Same for a boolean and its filter toggle.
                if (field.StorageType != ColumnType.String && dataset is ITypedColumnWriter typed)
                {
                    var cells = new object[values.Count];
                    for (int i = 0; i < values.Count; i++)
                    {
                        cells[i] = values[i].ToCell();
                    }

                    if (typed.TryAddTypedColumn(field.Name, field.StorageType, cells))
                    {
                        return true;
                    }
                }

                // Fallback for a backend without typed writing. Values round-trip through their
                // invariant rendering, and dates keep ISO order so sorting still behaves.
                var text = new string[values.Count];
                for (int i = 0; i < values.Count; i++)
                {
                    text[i] = values[i].IsMissing ? string.Empty : values[i].ToString();
                }

                dataset.AddStringColumn(field.Name, text);
                return true;
            }
            catch (Exception ex)
            {
                // Surfaced rather than swallowed: a failure here leaves the dataset without the
                // column, and the caller has to know that rather than assume it worked.
                error = $"Could not store '{field.Name}': {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// Presents a dataset row to the evaluator.
    /// </summary>
    /// <remarks>
    /// Reused across rows rather than allocated per row. A per-row instance would be a few million
    /// short-lived objects on a large table, which on a headset is a visible collection pause rather
    /// than a rounding error.
    /// </remarks>
    sealed class DatasetRowContext : IRowContext
    {
        readonly Dictionary<string, ColumnType> _types = new(StringComparer.Ordinal);
        Dictionary<string, object> _row;

        public DatasetRowContext(ITabularDataset dataset)
        {
            foreach (string column in dataset.ColumnNames)
            {
                _types[column] = dataset.GetColumnType(column);
            }
        }

        public void SetRow(Dictionary<string, object> row) => _row = row;

        public ExprValue Get(string column)
        {
            if (_row == null || !_row.TryGetValue(column, out object cell))
            {
                return ExprValue.Missing;
            }

            return ExprValue.FromCell(
                cell,
                _types.TryGetValue(column, out ColumnType t) ? t : ColumnType.String);
        }
    }

    /// <summary>
    /// Reaches the row limits without making this namespace depend on the query one.
    /// </summary>
    static class DataCoreLimitsBridge
    {
        internal const int MaxImportRows = Query.DataCoreLimits.MaxImportRows;
    }
}
