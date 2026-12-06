#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;

namespace AroAro.DataCore
{
    /// <summary>
    /// DataCore 的统一缺失值策略（package-wide null / missing-value policy）。
    /// </summary>
    /// <remarks>
    /// <para><b>The policy, in one sentence:</b> a missing numeric cell is stored as
    /// <see cref="double.NaN"/>, and <i>every</i> aggregate silently skips non-finite
    /// values (NaN and ±Infinity) instead of propagating them.</para>
    /// <para>Details:</para>
    /// <list type="bullet">
    /// <item><description><b>Storage.</b> A blank or unparseable numeric CSV cell is imported as
    /// <see cref="double.NaN"/> by every backend (LiteDB and in-memory alike). A missing string cell
    /// is stored as <c>null</c>. No sentinel such as <c>0</c> or <c>-1</c> is ever substituted,
    /// because that would silently corrupt sums and averages.</description></item>
    /// <item><description><b>Aggregation.</b> <c>Sum</c>, <c>Mean</c>/<c>Average</c>, <c>Min</c>,
    /// <c>Max</c> and <c>Std</c> operate on the finite subset of a column. A column that contains a
    /// single blank cell therefore still reports a usable mean instead of <c>NaN</c>. When every
    /// value is non-finite the aggregate returns <c>0</c> (matching the empty-column behaviour).
    /// </description></item>
    /// <item><description><b>Reporting.</b> The number of excluded cells is never hidden: use
    /// <see cref="ITabularDataset.CountMissing"/> for a whole column, or the <c>excludedCount</c>
    /// out-parameter on the helpers below. Algorithms that consume numeric columns report the count
    /// in their metrics (see <c>MinMaxNormalize</c>'s <c>missingValues</c> metric).</description></item>
    /// <item><description><b>Filtering.</b> <c>WhereIsNull</c> / <c>QueryOp.IsNull</c> match both a
    /// stored <c>null</c> and a non-finite number, so "give me the rows with no measurement" works
    /// regardless of the column's type.</description></item>
    /// </list>
    /// <para>±Infinity is treated as missing rather than as a value because it is almost always the
    /// product of a division by zero upstream, and — exactly like NaN — it destroys every aggregate
    /// it takes part in.</para>
    /// </remarks>
    public static class MissingValue
    {
        /// <summary>
        /// 数值列中表示"缺失"的哨兵值 — <see cref="double.NaN"/>。
        /// </summary>
        public static double Numeric => double.NaN;

        /// <summary>
        /// 判断一个 double 是否为缺失值（NaN 或 ±Infinity）。
        /// </summary>
        public static bool IsMissing(double value) => double.IsNaN(value) || double.IsInfinity(value);

        /// <summary>
        /// 判断一个装箱值是否为缺失值。<c>null</c> 为缺失；非有限数值为缺失；其他值均视为有效。
        /// </summary>
        /// <remarks>Empty strings are <b>not</b> treated as missing — an empty string is a value.</remarks>
        public static bool IsMissing(object value)
        {
            if (value == null) return true;
            if (value is double d) return IsMissing(d);
            if (value is float f) return IsMissing((double)f);
            return false;
        }

        /// <summary>
        /// 统计序列中缺失（非有限）值的数量。
        /// </summary>
        public static int Count(IEnumerable<double> values)
        {
            if (values == null) return 0;
            int count = 0;
            foreach (var v in values)
            {
                if (IsMissing(v)) count++;
            }
            return count;
        }

        /// <summary>
        /// 过滤出所有有限值（惰性求值）。
        /// </summary>
        public static IEnumerable<double> Finite(IEnumerable<double> values)
        {
            if (values == null) yield break;
            foreach (var v in values)
            {
                if (!IsMissing(v)) yield return v;
            }
        }

        /// <summary>
        /// 跳过缺失值求和。全部缺失时返回 0。
        /// </summary>
        public static double Sum(IEnumerable<double> values) => Sum(values, out _);

        /// <summary>
        /// 跳过缺失值求和，并报告被排除的数量。
        /// </summary>
        public static double Sum(IEnumerable<double> values, out int excludedCount)
        {
            excludedCount = 0;
            double sum = 0.0;
            if (values == null) return 0.0;
            foreach (var v in values)
            {
                if (IsMissing(v)) { excludedCount++; continue; }
                sum += v;
            }
            return sum;
        }

        /// <summary>
        /// 跳过缺失值求平均。无有限值时返回 0。
        /// </summary>
        public static double Mean(IEnumerable<double> values) => Mean(values, out _);

        /// <summary>
        /// 跳过缺失值求平均，并报告被排除的数量。无有限值时返回 0。
        /// </summary>
        public static double Mean(IEnumerable<double> values, out int excludedCount)
        {
            excludedCount = 0;
            if (values == null) return 0.0;
            double sum = 0.0;
            int count = 0;
            foreach (var v in values)
            {
                if (IsMissing(v)) { excludedCount++; continue; }
                sum += v;
                count++;
            }
            return count == 0 ? 0.0 : sum / count;
        }

        /// <summary>
        /// 跳过缺失值取最小值。无有限值时返回 0。
        /// </summary>
        public static double Min(IEnumerable<double> values) => Min(values, out _);

        /// <summary>
        /// 跳过缺失值取最小值，并报告被排除的数量。无有限值时返回 0。
        /// </summary>
        public static double Min(IEnumerable<double> values, out int excludedCount)
        {
            excludedCount = 0;
            if (values == null) return 0.0;
            double min = 0.0;
            bool found = false;
            foreach (var v in values)
            {
                if (IsMissing(v)) { excludedCount++; continue; }
                if (!found || v < min) { min = v; found = true; }
            }
            return found ? min : 0.0;
        }

        /// <summary>
        /// 跳过缺失值取最大值。无有限值时返回 0。
        /// </summary>
        public static double Max(IEnumerable<double> values) => Max(values, out _);

        /// <summary>
        /// 跳过缺失值取最大值，并报告被排除的数量。无有限值时返回 0。
        /// </summary>
        public static double Max(IEnumerable<double> values, out int excludedCount)
        {
            excludedCount = 0;
            if (values == null) return 0.0;
            double max = 0.0;
            bool found = false;
            foreach (var v in values)
            {
                if (IsMissing(v)) { excludedCount++; continue; }
                if (!found || v > max) { max = v; found = true; }
            }
            return found ? max : 0.0;
        }

        /// <summary>
        /// 跳过缺失值求样本标准差（Bessel 校正）。有限值少于 2 个时返回 0。
        /// </summary>
        public static double Std(IEnumerable<double> values) => Std(values, out _);

        /// <summary>
        /// 跳过缺失值求样本标准差（Bessel 校正），并报告被排除的数量。
        /// </summary>
        public static double Std(IEnumerable<double> values, out int excludedCount)
        {
            excludedCount = 0;
            if (values == null) return 0.0;

            var finite = new List<double>();
            foreach (var v in values)
            {
                if (IsMissing(v)) { excludedCount++; continue; }
                finite.Add(v);
            }

            if (finite.Count < 2) return 0.0;

            double mean = 0.0;
            for (int i = 0; i < finite.Count; i++) mean += finite[i];
            mean /= finite.Count;

            double sumSquares = 0.0;
            for (int i = 0; i < finite.Count; i++)
            {
                var diff = finite[i] - mean;
                sumSquares += diff * diff;
            }

            return Math.Sqrt(sumSquares / (finite.Count - 1)); // Bessel correction
        }

        /// <summary>
        /// 同时计算最小值与最大值（单次遍历），并报告被排除的数量。
        /// </summary>
        /// <returns><c>true</c> 表示至少存在一个有限值。</returns>
        public static bool TryMinMax(IEnumerable<double> values, out double min, out double max, out int excludedCount)
        {
            min = 0.0;
            max = 0.0;
            excludedCount = 0;
            if (values == null) return false;

            bool found = false;
            foreach (var v in values)
            {
                if (IsMissing(v)) { excludedCount++; continue; }
                if (!found) { min = v; max = v; found = true; continue; }
                if (v < min) min = v;
                if (v > max) max = v;
            }
            return found;
        }
    }
}
