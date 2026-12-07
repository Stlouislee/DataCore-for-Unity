using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>A value could not be converted to the requested type.</summary>
    public sealed class DataTypeMismatchException : Exception
    {
        public DataTypeMismatchException(string message) : base(message) { }
    }

    /// <summary>A 2-D or 3-D coordinate. Interpretation (CRS) comes from the field's metadata.</summary>
    public readonly struct Coordinate : IEquatable<Coordinate>
    {
        public Coordinate(double x, double y, double? z = null)
        {
            if (!IsFinite(x) || !IsFinite(y) || (z.HasValue && !IsFinite(z.Value)))
                throw new ArgumentException("Coordinates must be finite.");
            X = x; Y = y; Z = z;
        }

        public double X { get; }
        public double Y { get; }
        public double? Z { get; }

        private static bool IsFinite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);
        public bool Equals(Coordinate o) => X.Equals(o.X) && Y.Equals(o.Y) && Nullable.Equals(Z, o.Z);
        public override bool Equals(object obj) => obj is Coordinate c && Equals(c);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
        public override string ToString() => Z.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "({0}, {1}, {2})", X, Y, Z.Value)
            : string.Format(CultureInfo.InvariantCulture, "({0}, {1})", X, Y);
    }

    /// <summary>
    /// The one place that defines DataCore's value semantics: which CLR value represents each
    /// logical type, which conversions happen implicitly on write, what an explicit cast does,
    /// how values compare, and how they serialize.
    /// </summary>
    /// <remarks>
    /// <para><b>Missing values.</b> <c>null</c> is the only missing value. <see cref="DBNull"/>,
    /// and NaN or ±infinity written to a floating-point field, are normalized to <c>null</c> —
    /// matching <see cref="MissingValue"/>, under which aggregates already skip them.</para>
    /// <para><b>Implicit conversion is lossless.</b> Writing a value converts it only when no
    /// information is lost: <c>3.0</c> fits an int32 field, <c>3.5</c> does not; an int64 above
    /// 2^53 does not fit a float64 field; a double fits a decimal field when its shortest
    /// round-trip text parses to the same number (<c>0.1</c> becomes <c>0.1m</c>, never
    /// <c>0.1000000000000000055…m</c>). Strings are never parsed implicitly — that is
    /// <see cref="Cast"/>'s job.</para>
    /// <para><b>Time.</b> Timestamps are instants held as UTC <see cref="DateTimeOffset"/>.
    /// A <see cref="DateTime"/> of kind <c>Unspecified</c> is read in the field's time zone
    /// (UTC when none is declared); <c>Local</c> is converted from the machine's zone.</para>
    /// </remarks>
    public static class DataValues
    {
        private const double MaxExactDouble = 9007199254740992d; // 2^53

        // ── Normalization (implicit, lossless) ──────────────────────

        /// <summary>Converts <paramref name="value"/> to <paramref name="type"/>'s representation, losslessly.</summary>
        /// <exception cref="DataTypeMismatchException">The value does not fit without loss.</exception>
        public static object Normalize(object value, DataType type, TypeResolver resolver = null)
        {
            if (TryNormalize(value, type, out var result, out var error, resolver)) return result;
            throw new DataTypeMismatchException(error);
        }

        public static bool TryNormalize(object value, DataType type, out object result, out string error, TypeResolver resolver = null)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            result = null;
            error = null;
            if (value == null || value is DBNull) return true;

            switch (type.Kind)
            {
                case DataTypeKind.Bool:
                    if (value is bool) { result = value; return true; }
                    break;
                case DataTypeKind.Int32:
                    if (TryInteger(value, out decimal i32) && i32 >= int.MinValue && i32 <= int.MaxValue) { result = (int)i32; return true; }
                    break;
                case DataTypeKind.Int64:
                    if (TryInteger(value, out decimal i64) && i64 >= long.MinValue && i64 <= long.MaxValue) { result = (long)i64; return true; }
                    break;
                case DataTypeKind.UInt32:
                    if (TryInteger(value, out decimal u32) && u32 >= 0 && u32 <= uint.MaxValue) { result = (uint)u32; return true; }
                    break;
                case DataTypeKind.UInt64:
                    if (TryInteger(value, out decimal u64) && u64 >= 0 && u64 <= ulong.MaxValue) { result = (ulong)u64; return true; }
                    break;
                case DataTypeKind.Float64:
                    if (TryToDoubleExact(value, out double d))
                    {
                        result = double.IsNaN(d) || double.IsInfinity(d) ? null : (object)d;
                        return true;
                    }
                    break;
                case DataTypeKind.Float32:
                    if (TryToDoubleExact(value, out double f))
                    {
                        if (double.IsNaN(f) || double.IsInfinity(f)) return true; // missing
                        float ff = (float)f;
                        if (ff == f) { result = ff; return true; }
                    }
                    break;
                case DataTypeKind.Decimal:
                    if (TryToDecimalExact(value, out decimal m)) { result = m; return true; }
                    break;
                case DataTypeKind.String:
                case DataTypeKind.Categorical:
                    if (value is string s)
                    {
                        if (!IsWellFormed(s)) { error = "Text contains an unpaired surrogate (not valid Unicode)."; return false; }
                        result = s; return true;
                    }
                    if (value is char ch && !char.IsSurrogate(ch)) { result = ch.ToString(); return true; }
                    break;
                case DataTypeKind.Date:
                    if (value is DcDate) { result = value; return true; }
                    if (value is DateTime dt && dt.TimeOfDay == TimeSpan.Zero) { result = DcDate.FromDateTime(dt); return true; }
                    break;
                case DataTypeKind.Time:
                    if (value is DcTime) { result = value; return true; }
                    if (value is TimeSpan ts && ts.Ticks >= 0 && ts.Ticks < TimeSpan.TicksPerDay) { result = new DcTime(ts.Ticks); return true; }
                    break;
                case DataTypeKind.Timestamp:
                    if (value is DateTimeOffset dto) { result = dto.ToUniversalTime(); return true; }
                    if (value is DateTime dtt)
                    {
                        if (!TryToInstant(dtt, type.TimeZone, out var instant, out error)) return false;
                        result = instant;
                        return true;
                    }
                    break;
                case DataTypeKind.Duration:
                    if (value is TimeSpan) { result = value; return true; }
                    break;
                case DataTypeKind.Uuid:
                    if (value is Guid) { result = value; return true; }
                    break;
                case DataTypeKind.EntityId:
                    if (value is EntityId) { result = value; return true; }
                    break;
                case DataTypeKind.Coordinate:
                    if (value is Coordinate) { result = value; return true; }
                    break;
                case DataTypeKind.Binary:
                    if (value is byte[] bytes) { result = (byte[])bytes.Clone(); return true; }
                    break;
                case DataTypeKind.BlobRef:
                    if (value is BlobRef) { result = value; return true; }
                    break;
                case DataTypeKind.List:
                    if (value is IEnumerable list && !(value is string) && !(value is IDictionary))
                    {
                        var items = new List<object>();
                        foreach (var item in list)
                        {
                            if (!TryNormalize(item, type.Element, out var n, out error, resolver)) { error = "List element: " + error; return false; }
                            items.Add(n);
                        }
                        result = items.AsReadOnly();
                        return true;
                    }
                    break;
                case DataTypeKind.Struct:
                    if (TryReadMembers(value, out var members))
                    {
                        var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (var sm in type.Members)
                        {
                            members.TryGetValue(sm.Name, out var raw);
                            if (!TryNormalize(raw, sm.Type, out var n, out error, resolver)) { error = $"Struct member '{sm.Name}': {error}"; return false; }
                            dict[sm.Name] = n;
                        }
                        var extra = members.Keys.FirstOrDefault(k => type.Members.All(x => x.Name != k));
                        if (extra != null) { error = $"Struct has no member '{extra}'."; return false; }
                        result = new ReadOnlyStruct(dict);
                        return true;
                    }
                    break;
                case DataTypeKind.Map:
                    if (value is IDictionary map)
                    {
                        var dict = new Dictionary<object, object>(ValueEqualityComparer.Instance);
                        foreach (DictionaryEntry e in map)
                        {
                            if (!TryNormalize(e.Key, type.Key, out var k, out error, resolver) || k == null) { error = "Map key: " + (error ?? "null key"); return false; }
                            if (!TryNormalize(e.Value, type.Element, out var v, out error, resolver)) { error = "Map value: " + error; return false; }
                            dict[k] = v;
                        }
                        result = new ReadOnlyMap(dict);
                        return true;
                    }
                    break;
                case DataTypeKind.Geometry:
                case DataTypeKind.Extension:
                    var provider = TypeResolver.ResolveOrBuiltIn(resolver, type);
                    if (provider == null)
                    {
                        error = type.Kind == DataTypeKind.Geometry
                            ? "No geometry type provider is registered."
                            : $"No type provider is registered for '{type.ExtensionName}'.";
                        return false;
                    }
                    return provider.TryNormalize(value, out result, out error);
            }

            error ??= $"Value {Describe(value)} cannot be stored as {type} without loss.";
            return false;
        }

        internal static bool IsWellFormed(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i])) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
                else if (char.IsLowSurrogate(s[i])) return false;
            }
            return true;
        }

        private static bool TryReadMembers(object value, out Dictionary<string, object> members)
        {
            members = null;
            if (value is IReadOnlyDictionary<string, object> ro) { members = ro.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal); return true; }
            if (value is IDictionary<string, object> rw) { members = new Dictionary<string, object>(rw, StringComparer.Ordinal); return true; }
            return false;
        }

        private static bool TryInteger(object value, out decimal result)
        {
            result = 0;
            switch (value)
            {
                case int i: result = i; return true;
                case long l: result = l; return true;
                case short s: result = s; return true;
                case byte b: result = b; return true;
                case sbyte sb: result = sb; return true;
                case ushort us: result = us; return true;
                case uint ui: result = ui; return true;
                case ulong ul: result = ul; return true;
                case decimal m: result = m; return decimal.Truncate(m) == m;
                case double d:
                    return Math.Floor(d) == d && DoubleToDecimal(d, out result);
                case float f:
                    return Math.Floor(f) == f && DoubleToDecimal(f, out result);
                default: return false;
            }
        }

        private static bool TryToDoubleExact(object value, out double result)
        {
            result = 0;
            switch (value)
            {
                case double d: result = d; return true;
                case float f: result = f; return true;
                case int i: result = i; return true;
                case short s: result = s; return true;
                case byte b: result = b; return true;
                case sbyte sb: result = sb; return true;
                case ushort us: result = us; return true;
                case uint ui: result = ui; return true;
                case long l: result = l; return l != long.MinValue ? (long)result == l : true; // exact only if it converts back
                case ulong ul: result = ul; return ul <= (ulong)MaxExactDouble || (result < 18446744073709551615d && (ulong)result == ul);
                case decimal m:
                    result = (double)m;
                    return TryToDecimalExact(result, out var back) && back == m;
                default: return false;
            }
        }

        private static bool TryToDecimalExact(object value, out decimal result)
        {
            result = 0;
            switch (value)
            {
                case decimal m: result = m; return true;
                case int i: result = i; return true;
                case long l: result = l; return true;
                case short s: result = s; return true;
                case byte b: result = b; return true;
                case sbyte sb: result = sb; return true;
                case ushort us: result = us; return true;
                case uint ui: result = ui; return true;
                case ulong ul: result = ul; return true;
                case double d: return TryDoubleToDecimal(d, out result);
                case float f: return TryDoubleToDecimal(double.Parse(RoundTrip(f), CultureInfo.InvariantCulture), out result);
                default: return false;
            }
        }

        /// <summary>The decimal whose text is the double's shortest round-trip text.</summary>
        private static bool TryDoubleToDecimal(double d, out decimal result) => DoubleToDecimal(d, out result);

        /// <summary>
        /// The decimal a double stands for: its exact value when it is an integer (computed from
        /// its bits, so 2^60 stays 1152921504606846976), otherwise the number its shortest
        /// round-trip text names (0.1 → 0.1m). False when no decimal represents it.
        /// </summary>
        internal static bool DoubleToDecimal(double d, out decimal result)
        {
            result = 0;
            if (double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) >= 7.9e28) return false;
            if (Math.Floor(d) == d)
            {
                if (Math.Abs(d) < 9.2233720368547758E18) { result = (long)d; return true; }
                long bits = BitConverter.DoubleToInt64Bits(d);
                long mantissa = (bits & 0xFFFFFFFFFFFFFL) | 0x10000000000000L;
                int exponent = (int)((bits >> 52) & 0x7FF) - 1075;
                decimal m = mantissa;
                for (int i = 0; i < exponent; i++) m *= 2;
                result = d < 0 ? -m : m;
                return true;
            }
            if (!decimal.TryParse(RoundTrip(d), NumberStyles.Float, CultureInfo.InvariantCulture, out result)) return false;
            return (double)result == d;
        }

        /// <summary>Shortest text that parses back to the same double (guards against "R" round-trip bugs on some Mono builds).</summary>
        internal static string RoundTrip(double d)
        {
            string s = d.ToString("R", CultureInfo.InvariantCulture);
            return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture).Equals(d) ? s : d.ToString("G17", CultureInfo.InvariantCulture);
        }

        internal static string RoundTrip(float f)
        {
            string s = f.ToString("R", CultureInfo.InvariantCulture);
            return float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture).Equals(f) ? s : f.ToString("G9", CultureInfo.InvariantCulture);
        }

        private static bool TryToInstant(DateTime value, string zone, out DateTimeOffset instant, out string error)
        {
            error = null;
            instant = default;
            switch (value.Kind)
            {
                case DateTimeKind.Utc:
                    instant = new DateTimeOffset(value, TimeSpan.Zero);
                    return true;
                case DateTimeKind.Local:
                    instant = new DateTimeOffset(value).ToUniversalTime();
                    return true;
                default:
                    if (zone == null || DataType.IsUtc(zone))
                    {
                        instant = new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);
                        return true;
                    }
                    if (!TimeZones.TryFind(zone, out var tz))
                    {
                        error = $"Time zone '{zone}' is not known on this platform, so a zone-less time cannot be interpreted.";
                        return false;
                    }
                    if (tz.IsInvalidTime(value))
                    {
                        error = $"{value:yyyy-MM-dd HH:mm:ss} does not exist in '{zone}' (skipped by a daylight-saving change).";
                        return false;
                    }
                    if (tz.IsAmbiguousTime(value))
                    {
                        error = $"{value:yyyy-MM-dd HH:mm:ss} occurs twice in '{zone}' (daylight-saving change); give an explicit offset.";
                        return false;
                    }
                    var offset = tz.GetUtcOffset(value);
                    instant = new DateTimeOffset(value, offset).ToUniversalTime();
                    return true;
            }
        }

        // ── Explicit cast ───────────────────────────────────────────

        /// <summary>
        /// Converts a value to a type on request. Unlike <see cref="Normalize"/> this parses text
        /// (invariant culture) and formats values as text. It still never rounds silently:
        /// casting 3.7 to an integer type fails.
        /// </summary>
        public static object Cast(object value, DataType target, TypeResolver resolver = null)
        {
            if (TryCast(value, target, out var result, out var error, resolver)) return result;
            throw new DataTypeMismatchException(error);
        }

        public static bool TryCast(object value, DataType target, out object result, out string error, TypeResolver resolver = null)
        {
            if (value == null || value is DBNull) { result = null; error = null; return true; }
            if (target.IsText && !(value is string))
            {
                result = ToCanonicalString(value);
                error = null;
                return true;
            }
            if (value is string s) return TryParse(s, target, out result, out error, resolver);
            return TryNormalize(value, target, out result, out error, resolver);
        }

        private static bool TryParse(string s, DataType target, out object result, out string error, TypeResolver resolver)
        {
            result = null;
            error = null;
            string t = s.Trim();
            if (t.Length == 0 && !target.IsText) return true; // empty text is missing for non-text types
            var inv = CultureInfo.InvariantCulture;
            bool ok;
            switch (target.Kind)
            {
                case DataTypeKind.Bool:
                    ok = bool.TryParse(t, out bool b); result = b;
                    if (!ok && (t == "0" || t == "1")) { result = t == "1"; ok = true; }
                    break;
                case DataTypeKind.Int32: case DataTypeKind.Int64: case DataTypeKind.UInt32: case DataTypeKind.UInt64:
                    ok = decimal.TryParse(t, NumberStyles.Float, inv, out decimal di);
                    if (ok) return TryNormalize(di, target, out result, out error, resolver);
                    break;
                case DataTypeKind.Float32: case DataTypeKind.Float64:
                    ok = double.TryParse(t, NumberStyles.Float, inv, out double d);
                    if (ok)
                    {
                        if (target.Kind == DataTypeKind.Float32)
                        {
                            if (double.IsNaN(d) || double.IsInfinity(d)) { result = null; return true; }
                            if (float.IsInfinity((float)d)) { error = $"'{s}' is outside the float32 range."; return false; }
                            result = (float)d; return true;
                        }
                        result = double.IsNaN(d) || double.IsInfinity(d) ? null : (object)d; return true;
                    }
                    break;
                case DataTypeKind.Decimal:
                    ok = decimal.TryParse(t, NumberStyles.Float, inv, out decimal m); result = m;
                    break;
                case DataTypeKind.Date:
                    ok = DcDate.TryParse(t, out var date); result = date;
                    break;
                case DataTypeKind.Time:
                    ok = DcTime.TryParse(t, out var time); result = time;
                    break;
                case DataTypeKind.Timestamp:
                    if (DateTimeOffset.TryParse(t, inv, DateTimeStyles.None, out var dto) && HasExplicitOffset(t))
                    {
                        result = dto.ToUniversalTime(); return true;
                    }
                    // NoCurrentDateDefault: text with only a time would otherwise mean "today", making casts depend on the clock.
                    if (DateTime.TryParse(t, inv, DateTimeStyles.NoCurrentDateDefault, out var local) && local.Date != DateTime.MinValue.Date)
                        return TryNormalize(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), target, out result, out error, resolver);
                    ok = false;
                    break;
                case DataTypeKind.Duration:
                    ok = TimeSpan.TryParse(t, inv, out var span); result = span;
                    break;
                case DataTypeKind.Uuid:
                    ok = Guid.TryParse(t, out var g); result = g;
                    break;
                case DataTypeKind.EntityId:
                    try { result = EntityId.Parse(t); ok = true; } catch (Exception) { ok = false; }
                    break;
                case DataTypeKind.Binary:
                    try { result = Convert.FromBase64String(t); ok = true; } catch (FormatException) { ok = false; }
                    break;
                case DataTypeKind.BlobRef:
                    result = new BlobRef(t); ok = true;
                    break;
                default:
                    return TryNormalize(s, target, out result, out error, resolver);
            }
            if (!ok) { result = null; error = $"'{s}' is not a valid {target}."; }
            return ok;
        }

        private static bool HasExplicitOffset(string text)
        {
            // A trailing Z or ±hh:mm after the time part means the text names its own offset.
            if (text.EndsWith("Z", StringComparison.OrdinalIgnoreCase)) return true;
            int t = text.IndexOf('T');
            if (t < 0) t = text.IndexOf(' ');
            if (t < 0) return false;
            int sign = Math.Max(text.LastIndexOf('+'), text.LastIndexOf('-'));
            return sign > t;
        }

        // ── Canonical text ──────────────────────────────────────────

        /// <summary>Culture-independent text for a value; <c>null</c> for missing.</summary>
        public static string ToCanonicalString(object value)
        {
            var inv = CultureInfo.InvariantCulture;
            switch (value)
            {
                case null: return null;
                case string s: return s;
                case bool b: return b ? "true" : "false";
                case double d: return RoundTrip(d);
                case float f: return RoundTrip(f);
                case decimal m: return m.ToString(inv);
                case DateTimeOffset dto: return dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", inv);
                case DateTime dt: return dt.ToString("o", inv);
                case TimeSpan ts: return ts.ToString("c", inv);
                case Guid g: return g.ToString("D");
                case byte[] bytes: return Convert.ToBase64String(bytes);
                case IFormattable fmt: return fmt.ToString(null, inv);
                default: return value.ToString();
            }
        }

        private static string Describe(object value) => value is string s ? $"\"{s}\" (string)" : $"{ToCanonicalString(value)} ({value.GetType().Name})";

        // ── Comparison ──────────────────────────────────────────────

        /// <summary>
        /// Total order over normalized values of one type. Missing (<c>null</c>) sorts first.
        /// Strings compare ordinally (culture-independent, case-sensitive).
        /// </summary>
        public static int Compare(object a, object b)
        {
            if (a == null) return b == null ? 0 : -1;
            if (b == null) return 1;
            // Same-type fast paths: identical results to the general rules below.
            switch (a)
            {
                case long qla when b is long qlb: return qla.CompareTo(qlb);
                case int qia when b is int qib: return qia.CompareTo(qib);
                case double qda when b is double qdb: return qda.CompareTo(qdb);
                case string qsa when b is string qsb: return string.CompareOrdinal(qsa, qsb);
                case DateTimeOffset qta when b is DateTimeOffset qtb: return qta.UtcDateTime.CompareTo(qtb.UtcDateTime);
            }
            if (TryNumeric(a, out bool ea, out decimal da, out double xa) && TryNumeric(b, out bool eb, out decimal db, out double xb))
            {
                bool fa = a is double || a is float, fb = b is double || b is float;
                if (fa && fb) return xa.CompareTo(xb);           // two binary floats: compare as such
                if (ea && eb) return da.CompareTo(db);           // exact otherwise
                return xa.CompareTo(xb);
            }
            switch (a)
            {
                case string sa when b is string sb: return string.CompareOrdinal(sa, sb);
                case bool ba when b is bool bb: return ba.CompareTo(bb);
                case DateTimeOffset ta when b is DateTimeOffset tb: return ta.UtcDateTime.CompareTo(tb.UtcDateTime);
                case TimeSpan pa when b is TimeSpan pb: return pa.CompareTo(pb);
                case DcDate a1 when b is DcDate b1: return a1.CompareTo(b1);
                case DcTime a2 when b is DcTime b2: return a2.CompareTo(b2);
                case Guid ga when b is Guid gb: return string.CompareOrdinal(ga.ToString("N"), gb.ToString("N"));
                case EntityId ea2 when b is EntityId eb2: return ea2.CompareTo(eb2);
                case byte[] ba2 when b is byte[] bb2:
                    for (int i = 0; i < Math.Min(ba2.Length, bb2.Length); i++) if (ba2[i] != bb2[i]) return ba2[i].CompareTo(bb2[i]);
                    return ba2.Length.CompareTo(bb2.Length);
                case IReadOnlyList<object> la when b is IReadOnlyList<object> lb:
                    for (int i = 0; i < Math.Min(la.Count, lb.Count); i++) { int c = Compare(la[i], lb[i]); if (c != 0) return c; }
                    return la.Count.CompareTo(lb.Count);
                case IReadOnlyDictionary<string, object> sa2 when b is IReadOnlyDictionary<string, object> sb2:
                    return CompareEntries(sa2.Select(p => new KeyValuePair<object, object>(p.Key, p.Value)), sb2.Select(p => new KeyValuePair<object, object>(p.Key, p.Value)));
                case IReadOnlyDictionary<object, object> ma when b is IReadOnlyDictionary<object, object> mb:
                    return CompareEntries(ma, mb);
            }
            // Different families: order by family name so sorting stays total and deterministic.
            int family = string.CompareOrdinal(a.GetType().Name, b.GetType().Name);
            if (family != 0) return family;
            return string.CompareOrdinal(ToCanonicalString(a), ToCanonicalString(b));
        }

        /// <summary>Maps and structs compare as their entries sorted by key.</summary>
        private static int CompareEntries(IEnumerable<KeyValuePair<object, object>> a, IEnumerable<KeyValuePair<object, object>> b)
        {
            var x = a.OrderBy(p => p.Key, Comparer<object>.Create(Compare)).ToList();
            var y = b.OrderBy(p => p.Key, Comparer<object>.Create(Compare)).ToList();
            for (int i = 0; i < Math.Min(x.Count, y.Count); i++)
            {
                int c = Compare(x[i].Key, y[i].Key);
                if (c == 0) c = Compare(x[i].Value, y[i].Value);
                if (c != 0) return c;
            }
            return x.Count.CompareTo(y.Count);
        }

        /// <summary>Exact decimal form (when one exists) and double form of a number.</summary>
        private static bool TryNumeric(object v, out bool hasExact, out decimal exact, out double approx)
        {
            hasExact = true;
            exact = 0;
            approx = 0;
            switch (v)
            {
                case int i: exact = i; approx = i; return true;
                case long l: exact = l; approx = l; return true;
                case uint u: exact = u; approx = u; return true;
                case ulong ul: exact = ul; approx = ul; return true;
                case short s: exact = s; approx = s; return true;
                case byte b: exact = b; approx = b; return true;
                case decimal m: exact = m; approx = (double)m; return true;
                case double d: approx = d; hasExact = DoubleToDecimal(d, out exact); return true;
                // Equality uses the float's binary value (as its hash does), not its shortest text:
                // 0.1f is 0.100000001490116…, so it equals neither 0.1m nor 0.1d.
                case float f: approx = f; hasExact = DoubleToDecimal((double)f, out exact); return true;
                default: hasExact = false; return false;
            }
        }

        /// <summary>Value equality consistent with <see cref="Compare"/> and with deep equality for collections.</summary>
        public static new bool Equals(object a, object b) => ValueEqualityComparer.Instance.Equals(a, b);

        public static int GetHashCode(object value) => ValueEqualityComparer.Instance.GetHashCode(value);

        // ── JSON ────────────────────────────────────────────────────

        /// <summary>Serializes a normalized value of <paramref name="type"/>. Lossless.</summary>
        public static JsonNode ToJson(object value, DataType type, TypeResolver resolver = null)
        {
            if (value == null) return JsonNode.Null;
            switch (type.Kind)
            {
                case DataTypeKind.Bool: return JsonNode.From((bool)value);
                case DataTypeKind.Int32: return JsonNode.From((long)(int)value);
                case DataTypeKind.Int64: return JsonNode.From((long)value);
                case DataTypeKind.UInt32: return JsonNode.From((long)(uint)value);
                case DataTypeKind.UInt64: return JsonNode.From((ulong)value);
                case DataTypeKind.Float32: return JsonNode.Number(RoundTrip((float)value));
                case DataTypeKind.Float64: return JsonNode.From((double)value);
                case DataTypeKind.Decimal: return JsonNode.From((decimal)value);
                case DataTypeKind.List:
                    return JsonNode.Array(((IEnumerable<object>)value).Select(v => ToJson(v, type.Element, resolver)));
                case DataTypeKind.Struct:
                    var obj = JsonNode.Object();
                    var s = (IReadOnlyDictionary<string, object>)value;
                    foreach (var m in type.Members) obj.Set(m.Name, ToJson(s.TryGetValue(m.Name, out var mv) ? mv : null, m.Type, resolver));
                    return obj;
                case DataTypeKind.Map:
                    var arr = JsonNode.Array();
                    foreach (var kv in (IReadOnlyDictionary<object, object>)value)
                        arr.Add(JsonNode.Array(new[] { ToJson(kv.Key, type.Key, resolver), ToJson(kv.Value, type.Element, resolver) }));
                    return arr;
                case DataTypeKind.Coordinate:
                    var c = (Coordinate)value;
                    var coords = JsonNode.Array().Add(JsonNode.From(c.X)).Add(JsonNode.From(c.Y));
                    if (c.Z.HasValue) coords.Add(JsonNode.From(c.Z.Value));
                    return coords;
                case DataTypeKind.BlobRef:
                    var br = (BlobRef)value;
                    var bo = JsonNode.Object().Set("uri", br.Uri).SetIf("contentType", br.ContentType);
                    if (br.Length.HasValue) bo.Set("length", br.Length.Value);
                    return bo;
                case DataTypeKind.Geometry:
                case DataTypeKind.Extension:
                    var provider = TypeResolver.ResolveOrBuiltIn(resolver, type) ?? throw new DataTypeMismatchException($"No type provider for {type}.");
                    return provider.ToJson(value);
                default:
                    return JsonNode.From(ToCanonicalString(value));
            }
        }

        /// <summary>Reads a value written by <see cref="ToJson"/>.</summary>
        public static object FromJson(JsonNode node, DataType type, TypeResolver resolver = null)
        {
            if (node == null || node.IsNull) return null;
            switch (type.Kind)
            {
                case DataTypeKind.Bool: return node.AsBoolean();
                case DataTypeKind.Int32: return node.AsInt32();
                case DataTypeKind.Int64: return node.AsInt64();
                case DataTypeKind.UInt32: return (uint)node.AsUInt64();
                case DataTypeKind.UInt64: return node.AsUInt64();
                case DataTypeKind.Float32: return float.Parse(node.NumberText, NumberStyles.Float, CultureInfo.InvariantCulture);
                case DataTypeKind.Float64: return node.AsDouble();
                case DataTypeKind.Decimal: return node.AsDecimal();
                case DataTypeKind.List: return node.Items.Select(i => FromJson(i, type.Element, resolver)).ToList().AsReadOnly();
                case DataTypeKind.Struct:
                    var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var m in type.Members) dict[m.Name] = FromJson(node[m.Name], m.Type, resolver);
                    return new ReadOnlyStruct(dict);
                case DataTypeKind.Map:
                    var map = new Dictionary<object, object>(ValueEqualityComparer.Instance);
                    foreach (var pair in node.Items) map[FromJson(pair.Items[0], type.Key, resolver)] = FromJson(pair.Items[1], type.Element, resolver);
                    return new ReadOnlyMap(map);
                case DataTypeKind.Coordinate:
                    var it = node.Items;
                    return new Coordinate(it[0].AsDouble(), it[1].AsDouble(), it.Count > 2 ? it[2].AsDouble() : (double?)null);
                case DataTypeKind.BlobRef:
                    return new BlobRef(node.Required("uri").AsString(), node.GetString("contentType"), node.Has("length") ? node["length"].AsInt64() : (long?)null);
                case DataTypeKind.Geometry:
                case DataTypeKind.Extension:
                    var provider = TypeResolver.ResolveOrBuiltIn(resolver, type) ?? throw new DataTypeMismatchException($"No type provider for {type}.");
                    return provider.FromJson(node);
                case DataTypeKind.Binary:
                    return Convert.FromBase64String(node.AsString()); // not via Cast: "" is an empty array, not missing
                case DataTypeKind.Timestamp:
                    return DateTimeOffset.Parse(node.AsString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).ToUniversalTime();
                default:
                    return Cast(node.AsString(), type, resolver);
            }
        }
    }

    /// <summary>Equality that matches <see cref="DataValues.Compare"/> and compares collections deeply.</summary>
    public sealed class ValueEqualityComparer : IEqualityComparer<object>
    {
        public static readonly ValueEqualityComparer Instance = new ValueEqualityComparer();

        public new bool Equals(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            // Same-type fast paths (keys and fields are mostly one type): same answers as the general rule below.
            switch (a)
            {
                case long qla when b is long qlb: return qla == qlb;
                case int qia when b is int qib: return qia == qib;
                case string qsa when b is string qsb: return string.Equals(qsa, qsb, StringComparison.Ordinal);
                case double qda when b is double qdb: return qda.CompareTo(qdb) == 0;
                case bool qba when b is bool qbb: return qba == qbb;
                case DateTimeOffset qta when b is DateTimeOffset qtb: return qta.UtcDateTime == qtb.UtcDateTime;
            }
            if (a is byte[] ba && b is byte[] bb) return ba.SequenceEqual(bb);
            if (a is IReadOnlyDictionary<string, object> sa && b is IReadOnlyDictionary<string, object> sb)
                return sa.Count == sb.Count && sa.All(p => sb.TryGetValue(p.Key, out var v) && Equals(p.Value, v));
            if (a is IReadOnlyDictionary<object, object> ma && b is IReadOnlyDictionary<object, object> mb)
                return ma.Count == mb.Count && ma.All(p => mb.TryGetValue(p.Key, out var v) && Equals(p.Value, v));
            if (a is IReadOnlyList<object> la && b is IReadOnlyList<object> lb)
            {
                if (la.Count != lb.Count) return false;
                for (int i = 0; i < la.Count; i++) if (!Equals(la[i], lb[i])) return false;
                return true;
            }
            if (a is string || b is string) return a is string x && b is string y && string.Equals(x, y, StringComparison.Ordinal);
            return DataValues.Compare(a, b) == 0 && SameFamily(a, b);
        }

        private static bool SameFamily(object a, object b)
        {
            bool na = IsNumber(a), nb = IsNumber(b);
            return na || nb ? na && nb : a.GetType() == b.GetType();
        }

        private static bool IsNumber(object v) => v is int || v is long || v is uint || v is ulong || v is short || v is byte || v is decimal || v is double || v is float;

        public int GetHashCode(object value)
        {
            switch (value)
            {
                case null: return 0;
                case byte[] bytes:
                    unchecked { int h = 17; foreach (var b in bytes) h = h * 31 + b; return h; }
                case IReadOnlyDictionary<string, object> s:
                    unchecked { int h = 19; foreach (var p in s.OrderBy(p => p.Key, StringComparer.Ordinal)) h = h * 31 + p.Key.GetHashCode() ^ GetHashCode(p.Value); return h; }
                case IReadOnlyDictionary<object, object> m:
                    unchecked { int h = 23; foreach (var p in m) h += GetHashCode(p.Key) ^ GetHashCode(p.Value); return h; }
                case IReadOnlyList<object> l:
                    unchecked { int h = 29; foreach (var i in l) h = h * 31 + GetHashCode(i); return h; }
                case string str: return str.GetHashCode();
                // Numbers hash as their double (equal across representations); computed without Convert.
                case long l: { double d = l; return d == 0 ? 0 : d.GetHashCode(); }
                case int i: { double d = i; return d == 0 ? 0 : d.GetHashCode(); }
                case double dv: return dv == 0 ? 0 : dv.GetHashCode();
            }
            if (IsNumber(value))
            {
                // Numbers that compare equal must hash equal across representations: hash the double.
                double d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return d == 0 ? 0 : d.GetHashCode();
            }
            return value.GetHashCode();
        }
    }

    /// <summary>Immutable struct value.</summary>
    public sealed class ReadOnlyStruct : IReadOnlyDictionary<string, object>
    {
        private readonly Dictionary<string, object> _members;
        internal ReadOnlyStruct(Dictionary<string, object> members) { _members = members; }
        public object this[string key] => _members[key];
        public IEnumerable<string> Keys => _members.Keys;
        public IEnumerable<object> Values => _members.Values;
        public int Count => _members.Count;
        public bool ContainsKey(string key) => _members.ContainsKey(key);
        public bool TryGetValue(string key, out object value) => _members.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _members.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public override bool Equals(object obj) => ValueEqualityComparer.Instance.Equals(this, obj);
        public override int GetHashCode() => ValueEqualityComparer.Instance.GetHashCode(this);
    }

    /// <summary>Immutable map value.</summary>
    public sealed class ReadOnlyMap : IReadOnlyDictionary<object, object>
    {
        private readonly Dictionary<object, object> _entries;
        internal ReadOnlyMap(Dictionary<object, object> entries) { _entries = entries; }
        public object this[object key] => _entries[key];
        public IEnumerable<object> Keys => _entries.Keys;
        public IEnumerable<object> Values => _entries.Values;
        public int Count => _entries.Count;
        public bool ContainsKey(object key) => _entries.ContainsKey(key);
        public bool TryGetValue(object key, out object value) => _entries.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<object, object>> GetEnumerator() => _entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public override bool Equals(object obj) => ValueEqualityComparer.Instance.Equals(this, obj);
        public override int GetHashCode() => ValueEqualityComparer.Instance.GetHashCode(this);
    }
}
