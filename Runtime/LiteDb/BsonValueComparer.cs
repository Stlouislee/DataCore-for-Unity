using System;
using LiteDB;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// Shared BsonValue comparison utilities for LiteDB queries.
    /// </summary>
    /// <remarks>
    /// Every comparison delegates to <see cref="ValueComparison"/> so that the LiteDB backend and the
    /// in-memory backend answer identically for the same data. In particular numeric equality is
    /// <b>exact</b> after coercing both sides to <see cref="double"/> — the old <c>&lt; 0.0001</c>
    /// tolerance made <c>WhereEquals("id", 1000)</c> match a stored <c>1000.00005</c>.
    /// Tolerant matching is opt-in via <c>TabularQueryExtensions.WhereApproxEquals</c>.
    /// </remarks>
    internal static class BsonValueComparer
    {
        public static bool Evaluate(BsonValue bsonValue, QueryOp op, object value)
        {
            switch (op)
            {
                case QueryOp.Eq:
                    return BsonValueEquals(bsonValue, value);

                case QueryOp.Ne:
                    return !BsonValueEquals(bsonValue, value);

                case QueryOp.Gt:
                    return TryCompare(bsonValue, value, out var gt) && gt > 0;

                case QueryOp.Ge:
                    return TryCompare(bsonValue, value, out var ge) && ge >= 0;

                case QueryOp.Lt:
                    return TryCompare(bsonValue, value, out var lt) && lt < 0;

                case QueryOp.Le:
                    return TryCompare(bsonValue, value, out var le) && le <= 0;

                case QueryOp.Contains:
                    if (!bsonValue.IsString || value == null) return false;
                    return bsonValue.AsString?.Contains(ValueComparison.ToInvariantString(value)) ?? false;

                case QueryOp.StartsWith:
                    if (!bsonValue.IsString || value == null) return false;
                    return bsonValue.AsString?.StartsWith(ValueComparison.ToInvariantString(value), StringComparison.Ordinal) ?? false;

                case QueryOp.EndsWith:
                    if (!bsonValue.IsString || value == null) return false;
                    return bsonValue.AsString?.EndsWith(ValueComparison.ToInvariantString(value), StringComparison.Ordinal) ?? false;

                case QueryOp.IsNull:
                    return IsMissing(bsonValue);

                case QueryOp.IsNotNull:
                    return !IsMissing(bsonValue);

                default:
                    // Never fall through silently: an unhandled operator used to behave as
                    // "no row matches", which is indistinguishable from a legitimately empty result.
                    throw new NotSupportedException($"QueryOp.{op} is not supported by the LiteDB tabular query.");
            }
        }

        /// <summary>
        /// 缺失判定 — BSON null，或非有限数值（NaN / ±Infinity）。见 <see cref="MissingValue"/>。
        /// </summary>
        public static bool IsMissing(BsonValue bsonValue)
        {
            if (bsonValue == null || bsonValue.IsNull) return true;
            return bsonValue.IsNumber && MissingValue.IsMissing(bsonValue.AsDouble);
        }

        /// <summary>
        /// 相等判定 — 与内存后端共用 <see cref="ValueComparison.AreEqual"/> 的规则。
        /// </summary>
        /// <param name="bsonValue">存储侧的值</param>
        /// <param name="value">查询侧的值</param>
        /// <param name="epsilon">数值容差；默认 0 = 精确比较</param>
        public static bool BsonValueEquals(BsonValue bsonValue, object value, double epsilon = 0.0)
        {
            if (value == null) return bsonValue == null || bsonValue.IsNull;
            if (bsonValue == null || bsonValue.IsNull) return false;

            // FromBsonValue gives DateTime / bool / string / numeric CLR values, so DateTime columns
            // no longer fall through to a string comparison.
            return ValueComparison.AreEqual(BsonValueConverter.FromBsonValue(bsonValue), value, epsilon);
        }

        private static bool TryCompare(BsonValue bsonValue, object value, out int result)
        {
            result = 0;
            if (bsonValue == null || bsonValue.IsNull || value == null) return false;

            if (bsonValue.IsNumber && ValueComparison.TryToDouble(value, out var target))
            {
                var stored = bsonValue.AsDouble;
                // A missing measurement is neither greater nor smaller than anything.
                if (MissingValue.IsMissing(stored) || MissingValue.IsMissing(target)) return false;
                result = stored.CompareTo(target);
                return true;
            }

            if (bsonValue.IsDateTime && value is DateTime dt)
            {
                result = bsonValue.AsDateTime.CompareTo(dt);
                return true;
            }

            if (bsonValue.IsString && value is string s)
            {
                result = string.CompareOrdinal(bsonValue.AsString, s);
                return true;
            }

            return false;
        }
    }
}
