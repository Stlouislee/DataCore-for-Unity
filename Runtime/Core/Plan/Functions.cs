using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    /// <summary>A scalar function callable from query expressions.</summary>
    public interface IScalarFunction
    {
        string Name { get; }

        /// <summary>False for functions like <c>now()</c>; such queries are marked non-reproducible.</summary>
        bool IsDeterministic { get; }

        /// <summary>Result type for the argument types, or an error explaining why they are not accepted.</summary>
        bool TryResolve(IReadOnlyList<DataType> argTypes, out DataType result, out string error);

        /// <summary>Computes the result. Arguments are normalized values (possibly null).</summary>
        object Invoke(IReadOnlyList<object> args);
    }

    /// <summary>Accumulates one aggregate's state for one group.</summary>
    public interface IAccumulator
    {
        void Add(object value);
        object Result();
    }

    /// <summary>
    /// Built-in accumulators that take unboxed numbers from column chunks. Each method does exactly what
    /// <see cref="IAccumulator.Add"/> does for a boxed <c>long</c> or <c>double</c>.
    /// </summary>
    internal interface ITypedAccumulator
    {
        void AddLong(long value);
        void AddDouble(double value);

        /// <summary>Keeps an input value as its result (min, max), so it must only be fed the column's own CLR type.</summary>
        bool KeepsValue { get; }
    }

    /// <summary>An accumulator that keeps every value it is given (median), so its memory grows with its input.</summary>
    internal interface IGrowingAccumulator { }

    /// <summary>An aggregate function (SPEC §7.1 聚合, including custom aggregates).</summary>
    public interface IAggregateFunction
    {
        string Name { get; }

        /// <summary>Result type for the argument type (<c>null</c> argument type: no argument, as in <c>count()</c>).</summary>
        bool TryResolve(DataType argType, out DataType result, out string error);

        IAccumulator CreateAccumulator(DataType argType);
    }

    /// <summary>Scalar and aggregate functions available to queries in one context.</summary>
    public sealed class FunctionRegistry
    {
        private readonly ConcurrentDictionary<string, IScalarFunction> _scalars = new ConcurrentDictionary<string, IScalarFunction>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IAggregateFunction> _aggregates = new ConcurrentDictionary<string, IAggregateFunction>(StringComparer.OrdinalIgnoreCase);

        public FunctionRegistry()
        {
            BuiltInFunctions.Register(this);
        }

        public void Register(IScalarFunction function)
        {
            if (!_scalars.TryAdd(function.Name, function)) throw new InvalidOperationException($"A scalar function '{function.Name}' is already registered.");
        }

        public void Register(IAggregateFunction function)
        {
            if (!_aggregates.TryAdd(function.Name, function)) throw new InvalidOperationException($"An aggregate function '{function.Name}' is already registered.");
        }

        public bool TryGetScalar(string name, out IScalarFunction f) => _scalars.TryGetValue(name ?? "", out f);
        public bool TryGetAggregate(string name, out IAggregateFunction f) => _aggregates.TryGetValue(name ?? "", out f);
        public IEnumerable<string> ScalarNames => _scalars.Keys.OrderBy(n => n, StringComparer.Ordinal);
        public IEnumerable<string> AggregateNames => _aggregates.Keys.OrderBy(n => n, StringComparer.Ordinal);
    }

    /// <summary>Type rules shared by operators and functions.</summary>
    public static class TypeRules
    {
        /// <summary>
        /// Result type of arithmetic on two numeric types: float64 if either is floating point,
        /// decimal if either is decimal, otherwise int64 (overflow is an error, not a wrap).
        /// </summary>
        public static DataType Arithmetic(DataType a, DataType b)
        {
            if (a.IsFloatingPoint || b.IsFloatingPoint) return DataType.Float64;
            if (a.Kind == DataTypeKind.Decimal || b.Kind == DataTypeKind.Decimal) return DataType.Decimal;
            return DataType.Int64;
        }

        /// <summary>Two types whose values can be compared with each other.</summary>
        public static bool Comparable(DataType a, DataType b)
        {
            if (a.Kind == DataTypeKind.Null || b.Kind == DataTypeKind.Null) return true;
            if (a.IsNumeric && b.IsNumeric) return true;
            if (a.IsText && b.IsText) return true;
            if (a.Kind == b.Kind) return a.IsOrderable || a.Kind == DataTypeKind.Binary || a.Kind == DataTypeKind.Coordinate || a.Kind == DataTypeKind.BlobRef;
            return false;
        }

        /// <summary>A type every value of both types fits, for CASE/COALESCE/UNION.</summary>
        public static bool TryCommon(DataType a, DataType b, out DataType common)
        {
            if (a.Kind == DataTypeKind.Null) { common = b; return true; }
            if (b.Kind == DataTypeKind.Null) { common = a; return true; }
            if (a.Equals(b)) { common = a; return true; }
            if (a.IsNumeric && b.IsNumeric) { common = Arithmetic(a, b); return true; }
            if (a.IsText && b.IsText) { common = DataType.String; return true; }
            if (a.Kind == DataTypeKind.Timestamp && b.Kind == DataTypeKind.Timestamp) { common = DataType.Timestamp; return true; }
            common = null;
            return false;
        }

        internal static decimal ToDecimal(object v) => v switch
        {
            decimal m => m,
            int i => i,
            long l => l,
            uint u => u,
            ulong ul => ul,
            double d => DataValues.TryNormalize(d, DataType.Decimal, out var x, out _) ? (decimal)x : (decimal)d,
            float f => (decimal)f,
            _ => throw new InvalidCastException($"{v?.GetType().Name} is not numeric.")
        };

        public static double ToDouble(object v) => v switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            int i => i,
            long l => l,
            uint u => u,
            ulong ul => ul,
            _ => throw new InvalidCastException($"{v?.GetType().Name} is not numeric.")
        };

        internal static long ToInt64(object v) => v switch
        {
            long l => l,
            int i => i,
            uint u => u,
            ulong ul => checked((long)ul),
            _ => throw new InvalidCastException($"{v?.GetType().Name} is not an integer.")
        };

        /// <summary>Applies an arithmetic operator with <see cref="Arithmetic"/> result typing.</summary>
        internal static object Apply(BinaryOperator op, object a, object b, DataType result)
        {
            if (a == null || b == null) return null;
            switch (result.Kind)
            {
                case DataTypeKind.Float64:
                    double x = ToDouble(a), y = ToDouble(b);
                    double r = op switch
                    {
                        BinaryOperator.Add => x + y,
                        BinaryOperator.Subtract => x - y,
                        BinaryOperator.Multiply => x * y,
                        BinaryOperator.Divide => y == 0 ? double.NaN : x / y,
                        BinaryOperator.Modulo => y == 0 ? double.NaN : x % y,
                        _ => throw new InvalidOperationException(op.ToString())
                    };
                    return double.IsNaN(r) || double.IsInfinity(r) ? null : (object)r;
                case DataTypeKind.Decimal:
                    decimal m = ToDecimal(a), n = ToDecimal(b);
                    if ((op == BinaryOperator.Divide || op == BinaryOperator.Modulo) && n == 0) return null;
                    try
                    {
                        return op switch
                        {
                            BinaryOperator.Add => m + n,
                            BinaryOperator.Subtract => m - n,
                            BinaryOperator.Multiply => m * n,
                            BinaryOperator.Divide => m / n,
                            BinaryOperator.Modulo => m % n,
                            _ => throw new InvalidOperationException(op.ToString())
                        };
                    }
                    catch (OverflowException) { throw new QueryExecutionException($"Decimal overflow in {op}."); }
                default:
                    long i = ToInt64(a), j = ToInt64(b);
                    if ((op == BinaryOperator.Divide || op == BinaryOperator.Modulo) && j == 0) return null;
                    try
                    {
                        return op switch
                        {
                            BinaryOperator.Add => checked(i + j),
                            BinaryOperator.Subtract => checked(i - j),
                            BinaryOperator.Multiply => checked(i * j),
                            BinaryOperator.Modulo => i % j,
                            _ => throw new InvalidOperationException(op.ToString())
                        };
                    }
                    catch (OverflowException) { throw new QueryExecutionException($"Integer overflow in {op} ({i}, {j})."); }
            }
        }
    }

    /// <summary>Built-in scalar and aggregate functions.</summary>
    internal static class BuiltInFunctions
    {
        public static void Register(FunctionRegistry r)
        {
            Streaming.TimeFunctions.Register(r);
            Models.ModelFunctions.Register(r);
            Models.TensorTypeProvider.RegisterFunctions(r);
            Models.AssetStore.RegisterFunctions(r);
            // Text
            r.Register(Fn("lower", Text1(DataType.String), a => ((string)a[0]).ToLowerInvariant()));
            r.Register(Fn("upper", Text1(DataType.String), a => ((string)a[0]).ToUpperInvariant()));
            r.Register(Fn("trim", Text1(DataType.String), a => ((string)a[0]).Trim()));
            r.Register(Fn("length", Text1(DataType.Int64), a => (long)((string)a[0]).Length));
            r.Register(Fn("substring", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = DataType.String;
                err = t.Count >= 2 && t.Count <= 3 && t[0].IsText && t.Skip(1).All(x => x.IsInteger) ? null : "substring(text, start[, length]) — start is 1-based";
                return err == null;
            }, a =>
            {
                var s = (string)a[0];
                int start = (int)Math.Max(1, TypeRules.ToInt64(a[1])) - 1;
                if (start >= s.Length) return "";
                int len = a.Count > 2 ? (int)Math.Max(0, Math.Min(TypeRules.ToInt64(a[2]), s.Length - start)) : s.Length - start;
                return s.Substring(start, len);
            }));
            r.Register(Fn("replace", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = DataType.String;
                err = t.Count == 3 && t.All(x => x.IsText) ? null : "replace(text, find, replacement)";
                return err == null;
            }, a => ((string)a[1]).Length == 0 ? (string)a[0] : ((string)a[0]).Replace((string)a[1], (string)a[2])));
            r.Register(new ConcatFunction());
            // SQL "||": missing in, missing out (unlike concat, which skips missing parts).
            r.Register(Fn("concat_strict", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = DataType.String; err = t.Count >= 1 ? null : "concat_strict needs arguments"; return err == null;
            }, a => string.Concat(a.Select(DataValues.ToCanonicalString))));

            // Math
            r.Register(Fn("abs", NumericSame(), a => a[0] switch
            {
                long l => (object)checked(Math.Abs(l)),
                int i => checked(Math.Abs(i)),
                decimal m => Math.Abs(m),
                double d => Math.Abs(d),
                float f => Math.Abs(f),
                object o => o
            }));
            r.Register(Fn("round", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = t.Count > 0 && t[0].Kind == DataTypeKind.Decimal ? DataType.Decimal : DataType.Float64;
                err = (t.Count == 1 || t.Count == 2 && t[1].IsInteger) && t[0].IsNumeric ? null : "round(number[, digits])";
                return err == null;
            }, a =>
            {
                int digits = a.Count > 1 ? (int)TypeRules.ToInt64(a[1]) : 0;
                if (a[0] is decimal m) return Math.Round(m, digits, MidpointRounding.AwayFromZero);
                return Math.Round(TypeRules.ToDouble(a[0]), digits, MidpointRounding.AwayFromZero);
            }));
            r.Register(Fn("floor", Numeric1(), a => a[0] is decimal m ? (object)Math.Floor(m) : Math.Floor(TypeRules.ToDouble(a[0]))));
            r.Register(Fn("ceil", Numeric1(), a => a[0] is decimal m ? (object)Math.Ceiling(m) : Math.Ceiling(TypeRules.ToDouble(a[0]))));
            r.Register(Fn("sqrt", NumericTo(DataType.Float64, 1), a => NaNToNull(Math.Sqrt(TypeRules.ToDouble(a[0])))));
            r.Register(Fn("ln", NumericTo(DataType.Float64, 1), a => NaNToNull(Math.Log(TypeRules.ToDouble(a[0])))));
            r.Register(Fn("log10", NumericTo(DataType.Float64, 1), a => NaNToNull(Math.Log10(TypeRules.ToDouble(a[0])))));
            r.Register(Fn("exp", NumericTo(DataType.Float64, 1), a => NaNToNull(Math.Exp(TypeRules.ToDouble(a[0])))));
            r.Register(Fn("power", NumericTo(DataType.Float64, 2), a => NaNToNull(Math.Pow(TypeRules.ToDouble(a[0]), TypeRules.ToDouble(a[1])))));

            // Null handling and choice
            r.Register(new CoalesceFunction());
            r.Register(new ExtremeFunction("greatest", +1));
            r.Register(new ExtremeFunction("least", -1));
            r.Register(Fn("nullif", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = t.Count == 2 ? t[0] : null;
                err = t.Count == 2 && TypeRules.Comparable(t[0], t[1]) ? null : "nullif(a, b) needs two comparable values";
                return err == null;
            }, a => DataValues.Compare(a[0], a[1]) == 0 ? null : a[0], nullIn: false));

            // Time
            r.Register(Fn("year", Temporal1(), a => (long)TimeParts(a[0]).Year));
            r.Register(Fn("month", Temporal1(), a => (long)TimeParts(a[0]).Month));
            r.Register(Fn("day", Temporal1(), a => (long)TimeParts(a[0]).Day));
            r.Register(Fn("hour", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = DataType.Int64; err = t.Count == 1 && t[0].Kind == DataTypeKind.Timestamp ? null : "hour(timestamp)"; return err == null;
            }, a => (long)((DateTimeOffset)a[0]).UtcDateTime.Hour));
            r.Register(Fn("date_trunc", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = t.Count == 2 ? t[1] : null;
                err = t.Count == 2 && t[0].IsText && (t[1].Kind == DataTypeKind.Timestamp || t[1].Kind == DataTypeKind.Date) ? null : "date_trunc(unit, timestamp|date) — unit: year, month, day, hour, minute";
                return err == null;
            }, a => TruncateTime((string)a[0], a[1])));
            r.Register(Fn("date_diff", (IReadOnlyList<DataType> t, out DataType res, out string err) =>
            {
                res = DataType.Int64;
                err = t.Count == 3 && t[0].IsText && t[1].Kind == DataTypeKind.Timestamp && t[2].Kind == DataTypeKind.Timestamp ? null : "date_diff(unit, from, to) — unit: day, hour, minute, second";
                return err == null;
            }, a => DateDiff((string)a[0], (DateTimeOffset)a[1], (DateTimeOffset)a[2])));
            r.Register(new NowFunction());

            // Aggregates
            r.Register(new SimpleAggregate("count", _ => DataType.Int64, true, () => new CountAcc()));
            r.Register(new SimpleAggregate("sum", t => t == null || !t.IsNumeric ? null : t.IsFloatingPoint ? DataType.Float64 : t.Kind == DataTypeKind.Decimal ? DataType.Decimal : DataType.Int64, false, () => new SumAcc()));
            r.Register(new SimpleAggregate("mean", t => t == null || !t.IsNumeric ? null : t.Kind == DataTypeKind.Decimal ? DataType.Decimal : DataType.Float64, false, () => new MeanAcc()));
            r.Register(new SimpleAggregate("avg", t => t == null || !t.IsNumeric ? null : t.Kind == DataTypeKind.Decimal ? DataType.Decimal : DataType.Float64, false, () => new MeanAcc()));
            r.Register(new SimpleAggregate("min", t => t != null && t.IsOrderable ? t : null, false, () => new ExtremeAcc(-1)));
            r.Register(new SimpleAggregate("max", t => t != null && t.IsOrderable ? t : null, false, () => new ExtremeAcc(+1)));
            r.Register(new SimpleAggregate("variance", t => t != null && t.IsNumeric ? DataType.Float64 : null, false, () => new VarianceAcc(false)));
            r.Register(new SimpleAggregate("stddev", t => t != null && t.IsNumeric ? DataType.Float64 : null, false, () => new VarianceAcc(true)));
            r.Register(new SimpleAggregate("median", t => t != null && t.IsNumeric ? DataType.Float64 : null, false, () => new MedianAcc()));
            r.Register(new SimpleAggregate("first", t => t, false, () => new PositionAcc(false)));
            r.Register(new SimpleAggregate("last", t => t, false, () => new PositionAcc(true)));
            r.Register(new SimpleAggregate("count_distinct", _ => DataType.Int64, false, () => new DistinctCountAcc()));
        }

        // ── Helpers for signatures ─────────────────────────────────

        internal delegate bool Resolver(IReadOnlyList<DataType> args, out DataType result, out string error);

        private static IScalarFunction Fn(string name, Resolver resolve, Func<IReadOnlyList<object>, object> invoke, bool nullIn = true)
            => new LambdaFunction(name, resolve, invoke, nullIn);

        private static Resolver Text1(DataType result) => (IReadOnlyList<DataType> t, out DataType res, out string err) =>
        {
            res = result; err = t.Count == 1 && t[0].IsText ? null : "expects one text argument"; return err == null;
        };

        private static Resolver Numeric1() => (IReadOnlyList<DataType> t, out DataType res, out string err) =>
        {
            res = t.Count == 1 && t[0].Kind == DataTypeKind.Decimal ? DataType.Decimal : DataType.Float64;
            err = t.Count == 1 && t[0].IsNumeric ? null : "expects one number"; return err == null;
        };

        private static Resolver NumericSame() => (IReadOnlyList<DataType> t, out DataType res, out string err) =>
        {
            res = t.Count == 1 ? (t[0].IsInteger ? DataType.Int64 : t[0]) : null;
            err = t.Count == 1 && t[0].IsNumeric ? null : "expects one number"; return err == null;
        };

        private static Resolver NumericTo(DataType result, int count) => (IReadOnlyList<DataType> t, out DataType res, out string err) =>
        {
            res = result; err = t.Count == count && t.All(x => x.IsNumeric) ? null : $"expects {count} number(s)"; return err == null;
        };

        private static Resolver Temporal1() => (IReadOnlyList<DataType> t, out DataType res, out string err) =>
        {
            res = DataType.Int64; err = t.Count == 1 && (t[0].Kind == DataTypeKind.Date || t[0].Kind == DataTypeKind.Timestamp) ? null : "expects a date or timestamp"; return err == null;
        };

        private static object NaNToNull(double d) => double.IsNaN(d) || double.IsInfinity(d) ? null : (object)d;

        private static DateTime TimeParts(object v) => v is DcDate d ? d.ToDateTime() : ((DateTimeOffset)v).UtcDateTime;

        private static object TruncateTime(string unit, object v)
        {
            if (v is DcDate date)
            {
                var dt = date.ToDateTime();
                return unit.ToLowerInvariant() switch
                {
                    "year" => new DcDate(dt.Year, 1, 1),
                    "month" => new DcDate(dt.Year, dt.Month, 1),
                    "day" => date,
                    _ => throw new QueryExecutionException($"date_trunc: unit '{unit}' is not valid for dates.")
                };
            }
            var u = ((DateTimeOffset)v).UtcDateTime;
            DateTime t = unit.ToLowerInvariant() switch
            {
                "year" => new DateTime(u.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                "month" => new DateTime(u.Year, u.Month, 1, 0, 0, 0, DateTimeKind.Utc),
                "day" => u.Date,
                "hour" => new DateTime(u.Year, u.Month, u.Day, u.Hour, 0, 0, DateTimeKind.Utc),
                "minute" => new DateTime(u.Year, u.Month, u.Day, u.Hour, u.Minute, 0, DateTimeKind.Utc),
                _ => throw new QueryExecutionException($"date_trunc: unknown unit '{unit}'.")
            };
            return new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc), TimeSpan.Zero);
        }

        private static object DateDiff(string unit, DateTimeOffset a, DateTimeOffset b)
        {
            var span = b - a;
            return unit.ToLowerInvariant() switch
            {
                "day" => (long)Math.Floor(span.TotalDays),
                "hour" => (long)Math.Floor(span.TotalHours),
                "minute" => (long)Math.Floor(span.TotalMinutes),
                "second" => (long)Math.Floor(span.TotalSeconds),
                _ => throw new QueryExecutionException($"date_diff: unknown unit '{unit}'.")
            };
        }

        private sealed class LambdaFunction : IScalarFunction
        {
            private readonly Resolver _resolve;
            private readonly Func<IReadOnlyList<object>, object> _invoke;
            private readonly bool _nullIn;

            public LambdaFunction(string name, Resolver resolve, Func<IReadOnlyList<object>, object> invoke, bool nullIn)
            {
                Name = name; _resolve = resolve; _invoke = invoke; _nullIn = nullIn;
            }

            public string Name { get; }
            public bool IsDeterministic => true;
            public bool TryResolve(IReadOnlyList<DataType> argTypes, out DataType result, out string error) => _resolve(argTypes, out result, out error);

            public object Invoke(IReadOnlyList<object> args)
            {
                // Null in, null out — unless the function handles missing values itself.
                if (_nullIn && args.Any(a => a == null)) return null;
                return _invoke(args);
            }
        }

        private sealed class ConcatFunction : IScalarFunction
        {
            public string Name => "concat";
            public bool IsDeterministic => true;
            public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error)
            {
                result = DataType.String;
                error = t.Count > 0 ? null : "concat needs at least one argument";
                return error == null;
            }
            /// <summary>Missing parts are skipped (unlike SQL, where one NULL makes the whole result NULL).</summary>
            public object Invoke(IReadOnlyList<object> args) => string.Concat(args.Where(a => a != null).Select(DataValues.ToCanonicalString));
        }

        private sealed class CoalesceFunction : IScalarFunction
        {
            public string Name => "coalesce";
            public bool IsDeterministic => true;
            public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error)
            {
                result = null; error = null;
                if (t.Count == 0) { error = "coalesce needs arguments"; return false; }
                result = t[0];
                for (int i = 1; i < t.Count; i++)
                    if (!TypeRules.TryCommon(result, t[i], out result)) { error = $"coalesce arguments {t[0]} and {t[i]} have no common type"; return false; }
                return true;
            }
            public object Invoke(IReadOnlyList<object> args) => args.FirstOrDefault(a => a != null);
        }

        private sealed class ExtremeFunction : IScalarFunction
        {
            private readonly int _sign;
            public ExtremeFunction(string name, int sign) { Name = name; _sign = sign; }
            public string Name { get; }
            public bool IsDeterministic => true;
            public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error) => new CoalesceFunction().TryResolve(t, out result, out error);
            public object Invoke(IReadOnlyList<object> args)
            {
                object best = null;
                foreach (var a in args.Where(x => x != null))
                    if (best == null || _sign * DataValues.Compare(a, best) > 0) best = a;
                return best;
            }
        }

        private sealed class NowFunction : IScalarFunction
        {
            public string Name => "now";
            public bool IsDeterministic => false;
            public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error)
            {
                result = DataType.Timestamp; error = t.Count == 0 ? null : "now() takes no arguments"; return error == null;
            }
            public object Invoke(IReadOnlyList<object> args) => DateTimeOffset.UtcNow;
        }

        // ── Aggregates ─────────────────────────────────────────────

        private sealed class SimpleAggregate : IAggregateFunction
        {
            private readonly Func<DataType, DataType> _result;
            private readonly bool _argOptional;
            private readonly Func<IAccumulator> _create;

            public SimpleAggregate(string name, Func<DataType, DataType> result, bool argOptional, Func<IAccumulator> create)
            {
                Name = name; _result = result; _argOptional = argOptional; _create = create;
            }

            public string Name { get; }

            public bool TryResolve(DataType argType, out DataType result, out string error)
            {
                error = null;
                if (argType == null && !_argOptional) { result = null; error = $"{Name} needs a value to aggregate"; return false; }
                result = _result(argType);
                if (result == null) error = $"{Name} cannot aggregate {argType}";
                return result != null;
            }

            public IAccumulator CreateAccumulator(DataType argType) => _create();
        }

        private sealed class CountAcc : IAccumulator, ITypedAccumulator
        {
            public bool KeepsValue => false;
            private long _n;
            public void Add(object v) { if (v != null || v == CountRows.Marker) _n++; }
            public void AddLong(long v) => _n++;
            public void AddDouble(double v) => _n++;
            public object Result() => _n;
        }

        private sealed class DistinctCountAcc : IAccumulator
        {
            private readonly HashSet<object> _seen = new HashSet<object>(ValueEqualityComparer.Instance);
            public void Add(object v) { if (v != null) _seen.Add(v); }
            public object Result() => (long)_seen.Count;
        }

        /// <summary>Exact sums: integers in checked int64, decimals in decimal, floats with Kahan–Neumaier compensation.</summary>
        private sealed class SumAcc : IAccumulator, ITypedAccumulator
        {
            public bool KeepsValue => false;
            public void AddDouble(double d) { AddFloat(d); _kind = 3; }
            public void AddLong(long v)
            {
                try { _int = checked(_int + v); }
                catch (OverflowException) { throw new QueryExecutionException("Integer overflow in sum; cast the values to decimal."); }
                _kind = Math.Max(_kind, 1);
            }
            private long _int; private decimal _dec; private double _sum, _comp;
            private int _kind; // 0 none, 1 int, 2 decimal, 3 float
            public void Add(object v)
            {
                switch (v)
                {
                    case null: return;
                    case double d: AddFloat(d); _kind = 3; break;
                    case float f: AddFloat(f); _kind = 3; break;
                    case decimal m: _dec += m; _kind = Math.Max(_kind, 2); break;
                    default:
                        try { _int = checked(_int + TypeRules.ToInt64(v)); }
                        catch (OverflowException) { throw new QueryExecutionException("Integer overflow in sum; cast the values to decimal."); }
                        _kind = Math.Max(_kind, 1); break;
                }
            }
            private void AddFloat(double x)
            {
                double t = _sum + x;
                _comp += Math.Abs(_sum) >= Math.Abs(x) ? (_sum - t) + x : (x - t) + _sum;
                _sum = t;
            }
            public object Result() => _kind switch
            {
                0 => null,
                1 => _int,
                2 => _dec + _int,
                _ => _sum + _comp + (double)_dec + _int
            };
        }

        private sealed class MeanAcc : IAccumulator, ITypedAccumulator
        {
            public bool KeepsValue => false;
            private readonly SumAcc _sum = new SumAcc();
            private long _n;
            private bool _decimal = true;
            public void AddLong(long v) { _decimal = false; _sum.AddLong(v); _n++; }
            public void AddDouble(double v) { _decimal = false; _sum.AddDouble(v); _n++; }
            public void Add(object v)
            {
                if (v == null) return;
                if (!(v is decimal)) _decimal = false;
                _sum.Add(v); _n++;
            }
            public object Result()
            {
                if (_n == 0) return null;
                var s = _sum.Result();
                return _decimal ? (object)((decimal)s / _n) : TypeRules.ToDouble(s) / _n;
            }
        }

        private sealed class ExtremeAcc : IAccumulator, ITypedAccumulator
        {
            public bool KeepsValue => true;
            private readonly int _sign; private object _best;
            public ExtremeAcc(int sign) { _sign = sign; }
            // Only fed from int64 / float64 columns, so the kept value has the column's CLR type.
            public void AddLong(long v) { if (_best == null || (_best is long b ? _sign * v.CompareTo(b) > 0 : _sign * DataValues.Compare(v, _best) > 0)) _best = v; }
            public void AddDouble(double v) { if (_best == null || (_best is double b ? _sign * v.CompareTo(b) > 0 : _sign * DataValues.Compare(v, _best) > 0)) _best = v; }
            public void Add(object v) { if (v != null && (_best == null || _sign * DataValues.Compare(v, _best) > 0)) _best = v; }
            public object Result() => _best;
        }

        /// <summary>Welford's algorithm, sample (n − 1) variance.</summary>
        private sealed class VarianceAcc : IAccumulator, ITypedAccumulator
        {
            public bool KeepsValue => false;
            private readonly bool _sqrt; private long _n; private double _mean, _m2;
            public VarianceAcc(bool sqrt) { _sqrt = sqrt; }
            public void AddLong(long v) => AddDouble(v);
            public void Add(object v)
            {
                if (v == null) return;
                AddDouble(TypeRules.ToDouble(v));
            }
            public void AddDouble(double x)
            {
                _n++;
                double d = x - _mean;
                _mean += d / _n;
                _m2 += d * (x - _mean);
            }
            public object Result() => _n < 2 ? null : _sqrt ? (object)Math.Sqrt(_m2 / (_n - 1)) : _m2 / (_n - 1);
        }

        private sealed class MedianAcc : IAccumulator, IGrowingAccumulator
        {
            private readonly List<double> _values = new List<double>();
            public void Add(object v) { if (v != null) _values.Add(TypeRules.ToDouble(v)); }
            public object Result()
            {
                if (_values.Count == 0) return null;
                _values.Sort();
                int m = _values.Count / 2;
                return _values.Count % 2 == 1 ? _values[m] : (_values[m - 1] + _values[m]) / 2;
            }
        }

        private sealed class PositionAcc : IAccumulator
        {
            private readonly bool _last; private object _value; private bool _set;
            public PositionAcc(bool last) { _last = last; }
            public void Add(object v)
            {
                if (v == null) return;
                if (!_set || _last) { _value = v; _set = true; }
            }
            public object Result() => _value;
        }
    }

    /// <summary>Marker value fed to <c>count()</c> (no argument) for every row.</summary>
    internal static class CountRows
    {
        public static readonly object Marker = new object();
    }
}
