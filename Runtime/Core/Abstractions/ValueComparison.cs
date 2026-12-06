using System;
using System.Collections.Generic;
using System.Globalization;

namespace AroAro.DataCore
{
    /// <summary>
    /// 后端无关的值比较规则 — 所有 <see cref="ITabularQuery"/> / <see cref="IGraphQuery"/> 实现共用，
    /// 保证内存后端与 LiteDB 后端对同一份数据给出完全相同的答案。
    /// </summary>
    /// <remarks>
    /// <para><b>Equality rules, in priority order:</b></para>
    /// <list type="number">
    /// <item><description>Two <c>null</c>s are equal; <c>null</c> equals nothing else.</description></item>
    /// <item><description>If <b>both</b> sides are numeric (any of <c>byte…decimal</c>), both are coerced to
    /// <see cref="double"/> and compared <b>exactly</b>. A stored <c>30.0</c> therefore matches the
    /// query value <c>30</c> (int), and <c>1000</c> does <b>not</b> match <c>1000.00005</c>.
    /// Two NaNs are considered equal so that "find the rows with no measurement" works
    /// (see <see cref="MissingValue"/>).</description></item>
    /// <item><description>Tolerant numeric matching is <b>opt-in</b>: pass a positive
    /// <c>epsilon</c>, or use <c>TabularQueryExtensions.WhereApproxEquals</c>.</description></item>
    /// <item><description><see cref="bool"/>, <see cref="DateTime"/> and <see cref="string"/> pairs are
    /// compared by value (strings ordinal, dates by exact instant).</description></item>
    /// <item><description>Anything else falls back to <see cref="object.Equals(object)"/> and finally to an
    /// ordinal, <b>culture-invariant</b> string comparison — never a locale-dependent one, so a Quest
    /// build in a German locale answers exactly like the editor.</description></item>
    /// </list>
    /// </remarks>
    public static class ValueComparison
    {
        /// <summary>
        /// 判断装箱值是否为数值类型（不含 <see cref="bool"/> / <see cref="char"/> / <see cref="string"/>）。
        /// </summary>
        public static bool IsNumeric(object value)
        {
            switch (value)
            {
                case byte _:
                case sbyte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                case ulong _:
                case float _:
                case double _:
                case decimal _:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 尝试把装箱值转换为 <see cref="double"/>。仅对真正的数值类型成功，
        /// 字符串 <b>不会</b> 被解析（避免 "1e3" 之类的意外匹配）。
        /// </summary>
        public static bool TryToDouble(object value, out double result)
        {
            switch (value)
            {
                case double d: result = d; return true;
                case float f: result = f; return true;
                case int i: result = i; return true;
                case long l: result = l; return true;
                case short s: result = s; return true;
                case ushort us: result = us; return true;
                case byte b: result = b; return true;
                case sbyte sb: result = sb; return true;
                case uint ui: result = ui; return true;
                case ulong ul: result = ul; return true;
                case decimal dec: result = (double)dec; return true;
                default: result = 0.0; return false;
            }
        }

        /// <summary>
        /// 统一的相等判断。数值两侧均强制转为 <see cref="double"/> 后 <b>精确</b> 比较；
        /// 容差比较需显式传入正的 <paramref name="epsilon"/>。
        /// </summary>
        /// <param name="left">存储侧的值</param>
        /// <param name="right">查询侧的值</param>
        /// <param name="epsilon">
        /// 数值容差。默认 <c>0</c> = 精确比较。传入正值时按 <c>|left - right| &lt;= epsilon</c> 判断。
        /// </param>
        public static bool AreEqual(object left, object right, double epsilon = 0.0)
        {
            if (left == null) return right == null;
            if (right == null) return false;

            if (TryToDouble(left, out var dl) && TryToDouble(right, out var dr))
            {
                // NaN is DataCore's "missing" marker; treat two markers as equal so that
                // WhereEquals(col, double.NaN) can find rows with no measurement.
                if (double.IsNaN(dl) || double.IsNaN(dr))
                    return double.IsNaN(dl) && double.IsNaN(dr);

                return epsilon > 0.0 ? Math.Abs(dl - dr) <= epsilon : dl == dr;
            }

            if (left is bool bl && right is bool br) return bl == br;
            if (left is DateTime dtl && right is DateTime dtr) return NormalizeInstant(dtl) == NormalizeInstant(dtr);
            if (left is string sl && right is string sr) return string.Equals(sl, sr, StringComparison.Ordinal);

            if (left.Equals(right)) return true;

            return string.Equals(ToInvariantString(left), ToInvariantString(right), StringComparison.Ordinal);
        }

        /// <summary>
        /// 统一的排序比较。数值 &lt; 数值按数值序；日期按时间序；其余按序数字符串序。
        /// <c>null</c> 排在最前。
        /// </summary>
        public static int Compare(object left, object right)
        {
            if (left == null) return right == null ? 0 : -1;
            if (right == null) return 1;

            if (TryToDouble(left, out var dl) && TryToDouble(right, out var dr))
                return dl.CompareTo(dr);

            if (left is DateTime dtl && right is DateTime dtr)
                return NormalizeInstant(dtl).CompareTo(NormalizeInstant(dtr));
            if (left is bool bl && right is bool br) return bl.CompareTo(br);

            return string.CompareOrdinal(ToInvariantString(left), ToInvariantString(right));
        }

        /// <summary>
        /// 把带 Kind 的 <see cref="DateTime"/> 归一到 UTC，使"同一时刻"的两个值相等。
        /// </summary>
        /// <remarks>
        /// 必要性：LiteDB 以 UTC 落盘、以 Local 读回。若按原始 ticks 比较，
        /// <c>WhereEquals("at", utcValue)</c> 在非 UTC 时区上永远查不到刚写进去的那一行。
        /// <see cref="DateTimeKind.Unspecified"/> 不做偏移（无从判断它属于哪个时区）。
        /// </remarks>
        private static DateTime NormalizeInstant(DateTime value)
            => value.Kind == DateTimeKind.Unspecified ? value : value.ToUniversalTime();

        /// <summary>
        /// 文化无关的字符串表示 — 保证 Editor / Quest / 不同 locale 下结果一致。
        /// </summary>
        public static string ToInvariantString(object value)
        {
            if (value == null) return null;
            if (value is string s) return s;
            if (value is IFormattable formattable) return formattable.ToString(null, CultureInfo.InvariantCulture);
            return value.ToString();
        }

        /// <summary>
        /// <see cref="Compare"/> 的 <see cref="IComparer{T}"/> 包装（供 LINQ OrderBy 使用）。
        /// </summary>
        /// <summary>
        /// Applies a <see cref="QueryOp"/> to a cell value.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The single authority on what a comparison means in this package. The in-memory tabular
        /// query, the graph query and the predicate evaluator all route through here, so a filter
        /// cannot mean one thing on one backend and something else on another.
        /// </para>
        /// <para>
        /// Missing-value tests are answered first, because they are the only operators for which a
        /// missing left-hand side is a meaningful answer rather than a non-match. Every other
        /// operator returns false when either side is missing — SQL's three-valued logic collapsed
        /// to two, which is what callers of a charting data layer expect.
        /// </para>
        /// </remarks>
        public static bool Matches(object cell, QueryOp op, object operand)
        {
            if (op == QueryOp.IsNull)
            {
                return MissingValue.IsMissing(cell);
            }

            if (op == QueryOp.IsNotNull)
            {
                return !MissingValue.IsMissing(cell);
            }

            if (MissingValue.IsMissing(cell) || operand == null)
            {
                return false;
            }

            switch (op)
            {
                case QueryOp.Eq:
                    return AreEqual(cell, operand);

                case QueryOp.Ne:
                    return !AreEqual(cell, operand);

                case QueryOp.Gt:
                    return Compare(cell, operand) > 0;

                case QueryOp.Ge:
                    return Compare(cell, operand) >= 0;

                case QueryOp.Lt:
                    return Compare(cell, operand) < 0;

                case QueryOp.Le:
                    return Compare(cell, operand) <= 0;

                case QueryOp.Contains:
                    return ToInvariantString(cell).Contains(ToInvariantString(operand));

                case QueryOp.StartsWith:
                    return ToInvariantString(cell).StartsWith(ToInvariantString(operand), StringComparison.Ordinal);

                case QueryOp.EndsWith:
                    return ToInvariantString(cell).EndsWith(ToInvariantString(operand), StringComparison.Ordinal);

                default:
                    throw new NotSupportedException($"QueryOp.{op} has no comparison rule.");
            }
        }

        public static IComparer<object> Comparer { get; } = new ValueComparerImpl();

        private sealed class ValueComparerImpl : IComparer<object>
        {
            public int Compare(object x, object y) => ValueComparison.Compare(x, y);
        }
    }

    /// <summary>
    /// <c>WhereIn</c> 的候选值集合 — 使用 <see cref="ValueComparison"/> 的规则，
    /// 因此装箱的 <c>int 30</c> 能匹配存储的 <c>double 30.0</c>（<see cref="HashSet{T}"/> 做不到这点）。
    /// </summary>
    internal sealed class ValueMatchSet
    {
        private readonly HashSet<double> _numbers = new HashSet<double>();
        private readonly HashSet<string> _strings = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<object> _others = new List<object>();
        private readonly List<double> _epsilonNumbers;
        private readonly double _epsilon;
        private bool _hasNull;
        private bool _hasMissingNumber;

        public ValueMatchSet(IEnumerable<object> values, double epsilon = 0.0)
        {
            _epsilon = epsilon > 0.0 ? epsilon : 0.0;
            _epsilonNumbers = _epsilon > 0.0 ? new List<double>() : null;

            if (values == null) return;

            foreach (var value in values)
            {
                if (value == null) { _hasNull = true; continue; }

                if (ValueComparison.TryToDouble(value, out var d))
                {
                    if (double.IsNaN(d)) { _hasMissingNumber = true; continue; }
                    _numbers.Add(d);
                    _epsilonNumbers?.Add(d);
                    continue;
                }

                if (value is string s) { _strings.Add(s); continue; }

                _others.Add(value);
            }
        }

        public bool Contains(object candidate)
        {
            if (candidate == null) return _hasNull;

            if (ValueComparison.TryToDouble(candidate, out var d))
            {
                if (double.IsNaN(d)) return _hasMissingNumber;
                if (_numbers.Contains(d)) return true;
                if (_epsilonNumbers != null)
                {
                    for (int i = 0; i < _epsilonNumbers.Count; i++)
                    {
                        if (Math.Abs(_epsilonNumbers[i] - d) <= _epsilon) return true;
                    }
                }
            }
            else if (candidate is string s && _strings.Contains(s))
            {
                return true;
            }

            for (int i = 0; i < _others.Count; i++)
            {
                if (ValueComparison.AreEqual(candidate, _others[i], _epsilon)) return true;
            }

            // Last resort: allow the documented lenient cross-type match (e.g. stored "30" vs queried 30).
            if (_strings.Count > 0 && !(candidate is string))
            {
                var text = ValueComparison.ToInvariantString(candidate);
                if (text != null && _strings.Contains(text)) return true;
            }

            return false;
        }
    }
}
