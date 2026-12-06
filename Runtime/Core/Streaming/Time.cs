using System;
using System.Collections.Generic;
using System.Globalization;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;

namespace AroAro.DataCore.Streaming
{
    /// <summary>
    /// A time range for filters (SPEC §7.1 Time Range, §22 <c>TimeRange.LastHour</c>): absolute
    /// (<c>from/to</c>) or relative to now (<c>last PT1H</c>), which moves with time. Stored in
    /// parameters as text (ISO 8601), so it saves and travels like any value.
    /// </summary>
    public readonly struct TimeRange
    {
        private TimeRange(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? last) { From = from; To = to; Last = last; }

        public DateTimeOffset? From { get; }
        public DateTimeOffset? To { get; }

        /// <summary>For relative ranges: the length back from now.</summary>
        public TimeSpan? Last { get; }
        public bool IsRelative => Last.HasValue;

        public static TimeRange Between(DateTimeOffset from, DateTimeOffset to) => new TimeRange(from, to, null);
        public static TimeRange Since(DateTimeOffset from) => new TimeRange(from, null, null);
        public static TimeRange LastSpan(TimeSpan span) => new TimeRange(null, null, span);
        public static TimeRange LastHour => LastSpan(TimeSpan.FromHours(1));
        public static TimeRange LastDay => LastSpan(TimeSpan.FromDays(1));
        public static TimeRange LastWeek => LastSpan(TimeSpan.FromDays(7));

        /// <summary>The absolute bounds now (relative ranges end now).</summary>
        public (DateTimeOffset? From, DateTimeOffset? To) Resolve(DateTimeOffset now) => IsRelative ? (now - Last.Value, now) : (From, To);

        public bool Contains(DateTimeOffset t, DateTimeOffset now)
        {
            var (f, to) = Resolve(now);
            return (!f.HasValue || t >= f.Value) && (!to.HasValue || t < to.Value);   // [from, to) for both kinds
        }

        /// <summary><c>last PT1H</c>, <c>2024-01-01T00:00:00Z/2024-01-02T00:00:00Z</c>, <c>2024-01-01T00:00:00Z/</c>.</summary>
        public override string ToString()
            => IsRelative ? "last " + System.Xml.XmlConvert.ToString(Last.Value)
             : $"{From?.ToString("o", CultureInfo.InvariantCulture)}/{To?.ToString("o", CultureInfo.InvariantCulture)}";

        public static TimeRange Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("Empty time range.");
            text = text.Trim();
            if (text.StartsWith("last ", StringComparison.OrdinalIgnoreCase)) return LastSpan(System.Xml.XmlConvert.ToTimeSpan(text.Substring(5).Trim()));
            int slash = text.IndexOf('/');
            if (slash < 0) throw new FormatException($"'{text}' is not a time range (from/to or 'last <ISO duration>').");
            DateTimeOffset? P(string s) => s.Length == 0 ? (DateTimeOffset?)null : DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            return new TimeRange(P(text.Substring(0, slash)), P(text.Substring(slash + 1)), null);
        }

        public static implicit operator string(TimeRange r) => r.ToString();
    }

    internal static class TimeFunctions
    {
        public static void Register(FunctionRegistry r)
        {
            r.Register(new InTimeRange());
            r.Register(new TimeBucket());
        }

        /// <summary><c>in_time_range(ts, range)</c>: true when the timestamp is inside the range (relative ranges use now; not deterministic).</summary>
        private sealed class InTimeRange : IScalarFunction
        {
            public string Name => "in_time_range";
            public bool IsDeterministic => false;
            public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error)
            {
                result = DataType.Bool;
                error = t.Count == 2 && (t[0].Kind == DataTypeKind.Timestamp || t[0].Kind == DataTypeKind.Null) && (t[1].IsText || t[1].Kind == DataTypeKind.Null) ? null : "in_time_range(timestamp, range text)";
                return error == null;
            }
            public object Invoke(IReadOnlyList<object> a)
                => a[0] == null || a[1] == null ? null : (object)TimeRange.Parse((string)a[1]).Contains((DateTimeOffset)a[0], DateTimeOffset.UtcNow);
        }

        /// <summary><c>time_bucket(ts, seconds)</c>: the start of the fixed-size window the timestamp falls in (tumbling windows).</summary>
        private sealed class TimeBucket : IScalarFunction
        {
            public string Name => "time_bucket";
            public bool IsDeterministic => true;
            public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error)
            {
                result = DataType.Timestamp;
                error = t.Count == 2 && t[0].Kind == DataTypeKind.Timestamp && t[1].IsNumeric ? null : "time_bucket(timestamp, seconds)";
                return error == null;
            }
            public object Invoke(IReadOnlyList<object> a)
            {
                if (a[0] == null || a[1] == null) return null;
                long size = (long)(TypeRules.ToDouble(a[1]) * TimeSpan.TicksPerSecond);
                if (size <= 0) throw new QueryExecutionException("time_bucket needs a positive size.");
                // Buckets are aligned to the Unix epoch (like most time-series systems).
                long epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
                long rel = ((DateTimeOffset)a[0]).UtcTicks - epoch;
                long start = rel - ((rel % size) + size) % size;
                return new DateTimeOffset(epoch + start, TimeSpan.Zero);
            }
        }
    }
}

namespace AroAro.DataCore.Plan
{
    /// <summary>Query helpers for time (SPEC §22: <c>Query.From("traffic").WithinTimeRange(timeRange)</c>).</summary>
    public static class TimeQueryExtensions
    {
        /// <summary>Rows whose time is inside the range held by <paramref name="range"/> (the event_time field unless <paramref name="field"/> is given). Follows the parameter reactively.</summary>
        public static Query WithinTimeRange(this Query q, Reactive.DataParameter range, string field = null)
            => q.Where(new CallExpr("in_time_range", new ScalarExpr[] { new ColumnExpr(field ?? Scope.EventTime), new ParameterExpr(range.Name) }));

        public static Query WithinTimeRange(this Query q, Streaming.TimeRange range, string field = null)
            => q.Where(new CallExpr("in_time_range", new ScalarExpr[] { new ColumnExpr(field ?? Scope.EventTime), new LiteralExpr(range.ToString()) }));
    }
}
