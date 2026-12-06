#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Tabular;

namespace AroAro.DataCore.Algorithms.Tabular
{
    /// <summary>
    /// Min-Max normalization for numeric columns.
    /// Scales each selected numeric column to the range [min, max] (default [0, 1]).
    /// 
    /// Formula:  x_norm = (x - col_min) / (col_max - col_min) * (max - min) + min
    /// 
    /// Output: a new TabularData with normalized columns.
    /// Metrics: per-column original min/max values, columns processed, missing values excluded.
    ///
    /// Missing values (NaN / ±Infinity — see <see cref="MissingValue"/>) are excluded from the
    /// min/max scan and passed through to the output as NaN; they are never scaled and never
    /// influence the scaling of their neighbours. The count is reported in the
    /// <c>missingValues</c> metric (total) and in each column's <c>missingValues</c> detail.
    ///
    /// Parameters:
    ///   columns    (string[], default null) – columns to normalize; null = all numeric
    ///   rangeMin   (double, default 0.0)    – target range minimum
    ///   rangeMax   (double, default 1.0)    – target range maximum
    /// </summary>
    public class MinMaxNormalizeAlgorithm : TabularAlgorithmBase
    {
        public override string Name => "MinMaxNormalize";
        public override string Description => "Scales numeric columns to a target range using min-max normalization.";

        public override IReadOnlyList<AlgorithmParameterDescriptor> Parameters { get; } =
            new List<AlgorithmParameterDescriptor>
            {
                new("columns", "Column names to normalize (null = all numeric columns)", typeof(string[]), false, null),
                new("rangeMin", "Target range minimum", typeof(double), false, 0.0),
                new("rangeMax", "Target range maximum", typeof(double), false, 1.0),
            };

        public override IReadOnlyList<string> ValidateParameters(AlgorithmContext context)
        {
            var errors = new List<string>(base.ValidateParameters(context));

            double rangeMin = context.Get("rangeMin", 0.0);
            double rangeMax = context.Get("rangeMax", 1.0);

            if (rangeMin >= rangeMax)
                errors.Add($"rangeMin ({rangeMin}) must be less than rangeMax ({rangeMax}).");

            return errors;
        }

        protected override AlgorithmResult ExecuteTabular(ITabularDataset input, AlgorithmContext context)
        {
            double rangeMin = context.Get("rangeMin", 0.0);
            double rangeMax = context.Get("rangeMax", 1.0);
            double targetRange = rangeMax - rangeMin;

            // Determine which columns to normalize
            var requestedColumns = context.Get<string[]>("columns", null);
            var allColumns = input.ColumnNames.ToList();

            List<string> numericColumns;
            if (requestedColumns != null && requestedColumns.Length > 0)
            {
                // Validate requested columns exist and are numeric
                numericColumns = new List<string>();
                foreach (var col in requestedColumns)
                {
                    if (!input.HasColumn(col))
                        throw new ArgumentException($"Column '{col}' does not exist in dataset '{input.Name}'.");
                    if (input.GetColumnType(col) != ColumnType.Numeric)
                        throw new ArgumentException($"Column '{col}' is not numeric and cannot be normalized.");
                    numericColumns.Add(col);
                }
            }
            else
            {
                // All numeric columns
                numericColumns = allColumns
                    .Where(c => input.GetColumnType(c) == ColumnType.Numeric)
                    .ToList();
            }

            if (numericColumns.Count == 0)
            {
                throw new InvalidOperationException("No numeric columns found to normalize.");
            }

            // Build output dataset
            string outputName = ResolveOutputName(input, context, "Normalized");
            var output = new TabularData(outputName);

            var columnMetrics = new Dictionary<string, object>();
            int processed = 0;
            int totalMissing = 0;

            foreach (var colName in allColumns)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                var colType = input.GetColumnType(colName);

                if (colType == ColumnType.Numeric)
                {
                    // GetNumericColumnRaw hands back a snapshot the caller owns, so it is safe to
                    // hand straight to the output dataset (see ITabularDataset.GetNumericColumnRaw).
                    double[] values = input.GetNumericColumnRaw(colName);

                    if (numericColumns.Contains(colName))
                    {
                        // Missing cells (NaN / ±Infinity) must not take part in the min/max scan:
                        // `NaN < colMin` and `NaN > colMax` are both false, so a single blank cell
                        // used to leave colMin at double.MaxValue, drive colRange negative and send
                        // the whole column down the "all values identical" branch — silently
                        // flattening the measure to a constant.
                        bool hasFinite = MissingValue.TryMinMax(values, out var colMin, out var colMax, out var missingCount);
                        totalMissing += missingCount;

                        double colRange = hasFinite ? colMax - colMin : 0.0;
                        double[] normalized = new double[values.Length];

                        if (!hasFinite)
                        {
                            // Nothing to scale against — keep the column as all-missing rather than
                            // inventing values.
                            for (int i = 0; i < normalized.Length; i++)
                                normalized[i] = MissingValue.Numeric;
                        }
                        else if (colRange > 0)
                        {
                            for (int i = 0; i < values.Length; i++)
                            {
                                normalized[i] = MissingValue.IsMissing(values[i])
                                    ? MissingValue.Numeric
                                    : ((values[i] - colMin) / colRange) * targetRange + rangeMin;
                            }
                        }
                        else
                        {
                            // All finite values are the same → map to rangeMin, preserve missing cells
                            for (int i = 0; i < normalized.Length; i++)
                                normalized[i] = MissingValue.IsMissing(values[i]) ? MissingValue.Numeric : rangeMin;
                        }

                        output.AddNumericColumn(colName, normalized);

                        columnMetrics[colName] = new Dictionary<string, double>
                        {
                            ["originalMin"] = hasFinite ? colMin : MissingValue.Numeric,
                            ["originalMax"] = hasFinite ? colMax : MissingValue.Numeric,
                            ["originalRange"] = colRange,
                            ["missingValues"] = missingCount,
                        };

                        processed++;
                    }
                    else
                    {
                        // Copy unchanged
                        output.AddNumericColumn(colName, values);
                    }
                }
                else if (colType == ColumnType.String)
                {
                    // Copy string columns unchanged
                    string[] data = input.GetStringColumn(colName);
                    output.AddStringColumn(colName, data.ToArray());
                }

                context.ProgressCallback?.Invoke((float)(processed + 1) / allColumns.Count);
            }

            var metrics = new Dictionary<string, object>
            {
                ["columnsNormalized"] = processed,
                ["totalColumns"] = allColumns.Count,
                ["rangeMin"] = rangeMin,
                ["rangeMax"] = rangeMax,
                // Number of cells excluded from the min/max scan and left as NaN in the output.
                ["missingValues"] = totalMissing,
                ["columnDetails"] = columnMetrics,
            };

            return AlgorithmResult.Succeeded(Name, output, metrics);
        }
    }
}
