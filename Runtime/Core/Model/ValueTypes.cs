using System;
using System.Globalization;

namespace AroAro.DataCore.Model
{
    /// <summary>A calendar date with no time of day and no time zone.</summary>
    public readonly struct DcDate : IEquatable<DcDate>, IComparable<DcDate>
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        /// <summary>Days since 1970-01-01.</summary>
        public int DaysSinceEpoch { get; }

        public DcDate(int daysSinceEpoch) { DaysSinceEpoch = daysSinceEpoch; }

        public DcDate(int year, int month, int day) : this((int)(new DateTime(year, month, day) - Epoch).TotalDays) { }

        public static DcDate FromDateTime(DateTime value) => new DcDate((int)(value.Date - Epoch).TotalDays);

        public DateTime ToDateTime() => Epoch.AddDays(DaysSinceEpoch);

        public int Year => ToDateTime().Year;
        public int Month => ToDateTime().Month;
        public int Day => ToDateTime().Day;

        public static bool TryParse(string text, out DcDate value)
        {
            if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                value = FromDateTime(d);
                return true;
            }
            value = default;
            return false;
        }

        public bool Equals(DcDate other) => DaysSinceEpoch == other.DaysSinceEpoch;
        public override bool Equals(object obj) => obj is DcDate d && Equals(d);
        public override int GetHashCode() => DaysSinceEpoch;
        public int CompareTo(DcDate other) => DaysSinceEpoch.CompareTo(other.DaysSinceEpoch);
        public override string ToString() => ToDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        public static bool operator ==(DcDate a, DcDate b) => a.Equals(b);
        public static bool operator !=(DcDate a, DcDate b) => !a.Equals(b);
    }

    /// <summary>A time of day (00:00:00 to 23:59:59.9999999) with no date and no zone.</summary>
    public readonly struct DcTime : IEquatable<DcTime>, IComparable<DcTime>
    {
        /// <summary>Ticks (100 ns) since midnight.</summary>
        public long Ticks { get; }

        public DcTime(long ticks)
        {
            if (ticks < 0 || ticks >= TimeSpan.TicksPerDay)
                throw new ArgumentOutOfRangeException(nameof(ticks), "A time of day must be within one day.");
            Ticks = ticks;
        }

        public DcTime(int hour, int minute, int second = 0, int millisecond = 0)
            : this(new TimeSpan(0, hour, minute, second, millisecond).Ticks) { }

        public TimeSpan ToTimeSpan() => new TimeSpan(Ticks);

        public static bool TryParse(string text, out DcTime value)
        {
            if (TimeSpan.TryParseExact(text, new[] { @"hh\:mm", @"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF" }, CultureInfo.InvariantCulture, out var ts)
                && ts.Ticks >= 0 && ts.Ticks < TimeSpan.TicksPerDay)
            {
                value = new DcTime(ts.Ticks);
                return true;
            }
            value = default;
            return false;
        }

        public bool Equals(DcTime other) => Ticks == other.Ticks;
        public override bool Equals(object obj) => obj is DcTime t && Equals(t);
        public override int GetHashCode() => Ticks.GetHashCode();
        public int CompareTo(DcTime other) => Ticks.CompareTo(other.Ticks);
        public override string ToString() => ToTimeSpan().ToString(@"hh\:mm\:ss\.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.');
        public static bool operator ==(DcTime a, DcTime b) => a.Equals(b);
        public static bool operator !=(DcTime a, DcTime b) => !a.Equals(b);
    }

    /// <summary>
    /// Stable identity of a real-world entity. Unlike a plain string column value, an EntityId
    /// is an explicit claim of identity; two entity ids are the same entity only if their
    /// namespace and key are equal (SPEC §5.4: identity is never inferred from equal strings).
    /// </summary>
    public readonly struct EntityId : IEquatable<EntityId>, IComparable<EntityId>
    {
        public EntityId(string ns, string key)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("An entity id needs a key.", nameof(key));
            if (ns != null && ns.IndexOf(':') >= 0) throw new ArgumentException("An entity namespace cannot contain ':'.", nameof(ns));
            Namespace = ns ?? "";
            Key = key;
        }

        /// <summary>Entity type or authority, e.g. <c>machine</c>. Empty when unscoped.</summary>
        public string Namespace { get; }

        public string Key { get; }

        /// <summary>Parses <c>namespace:key</c> (or a bare key).</summary>
        public static EntityId Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) throw new FormatException("Empty entity id.");
            int i = text.IndexOf(':');
            return i < 0 ? new EntityId("", text) : new EntityId(text.Substring(0, i), text.Substring(i + 1));
        }

        public bool Equals(EntityId other) => string.Equals(Namespace, other.Namespace, StringComparison.Ordinal) && string.Equals(Key, other.Key, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is EntityId e && Equals(e);
        public override int GetHashCode() => HashCode.Combine(Namespace, Key);

        public int CompareTo(EntityId other)
        {
            int c = string.CompareOrdinal(Namespace, other.Namespace);
            return c != 0 ? c : string.CompareOrdinal(Key, other.Key);
        }

        public override string ToString() => Namespace.Length == 0 ? Key : Namespace + ":" + Key;
        public static bool operator ==(EntityId a, EntityId b) => a.Equals(b);
        public static bool operator !=(EntityId a, EntityId b) => !a.Equals(b);
    }

    /// <summary>A reference to binary content stored elsewhere (file, object store, asset).</summary>
    public sealed class BlobRef : IEquatable<BlobRef>
    {
        public BlobRef(string uri, string contentType = null, long? length = null)
        {
            Uri = string.IsNullOrEmpty(uri) ? throw new ArgumentException("A blob reference needs a URI.", nameof(uri)) : uri;
            ContentType = contentType;
            Length = length;
        }

        public string Uri { get; }
        public string ContentType { get; }
        public long? Length { get; }

        public bool Equals(BlobRef other) => other != null && Uri == other.Uri && ContentType == other.ContentType && Length == other.Length;
        public override bool Equals(object obj) => obj is BlobRef b && Equals(b);
        public override int GetHashCode() => HashCode.Combine(Uri, ContentType, Length);
        public override string ToString() => Uri;
    }
}
