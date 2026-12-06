using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Model;

/// <summary>CHECKLIST 5.2-01 … 5.2-17: the unified type system.</summary>
public class TypeSystemTests
{
    // ── Lossless implicit conversion (5.2-13, 5.2-14) ──────────────

    [Theory]
    [InlineData(3.0, true)]
    [InlineData(3.5, false)]
    [InlineData(3e10, false)]
    public void Doubles_Fit_Int32_Only_When_Exact(double value, bool fits)
        => Assert.Equal(fits, DataValues.TryNormalize(value, DataType.Int32, out _, out _));

    [Fact]
    public void Int64_Above_2_Pow_53_Does_Not_Silently_Become_Float64()
    {
        Assert.True(DataValues.TryNormalize(9007199254740992L, DataType.Float64, out _, out _));
        Assert.False(DataValues.TryNormalize(9007199254740993L, DataType.Float64, out _, out var error));
        Assert.Contains("without loss", error);
    }

    [Fact]
    public void Decimal_From_Double_Uses_The_Shortest_Round_Trip_Text()
    {
        Assert.Equal(0.1m, DataValues.Normalize(0.1, DataType.Decimal));
        Assert.Equal(100.5m, DataValues.Normalize(100.5, DataType.Decimal));
        // Financial values never pass through double:
        Assert.Equal(1234567890.123456789012m, DataValues.Normalize(1234567890.123456789012m, DataType.Decimal));
        Assert.False(DataValues.TryNormalize(1234567890.123456789012m, DataType.Float64, out _, out _));
    }

    [Fact]
    public void Strings_Are_Never_Parsed_Implicitly_But_Cast_Parses_Invariantly()
    {
        Assert.False(DataValues.TryNormalize("42", DataType.Int32, out _, out _));
        Assert.Equal(42, DataValues.Cast("42", DataType.Int32));
        Assert.Equal(1.5, DataValues.Cast("1.5", DataType.Float64)); // invariant decimal point
        Assert.Equal(new DcDate(2026, 12, 6), DataValues.Cast("2026-12-06", DataType.Date));
        Assert.Throws<DataTypeMismatchException>(() => DataValues.Cast("3.7", DataType.Int32)); // no silent rounding
        Assert.Equal("3.7", DataValues.Cast(3.7, DataType.String));
        Assert.Null(DataValues.Cast("", DataType.Int32)); // empty text is missing for non-text types
    }

    [Fact]
    public void Unsigned_And_Narrow_Ranges_Are_Checked()
    {
        Assert.False(DataValues.TryNormalize(-1, DataType.UInt32, out _, out _));
        Assert.Equal(uint.MaxValue, DataValues.Normalize((long)uint.MaxValue, DataType.UInt32));
        Assert.False(DataValues.TryNormalize(1L << 40, DataType.Int32, out _, out _));
        Assert.Equal(1.5f, DataValues.Normalize(1.5, DataType.Float32));
        Assert.False(DataValues.TryNormalize(0.1, DataType.Float32, out _, out _)); // 0.1 is not exactly a float
    }

    // ── Missing values (5.2-12) ────────────────────────────────────

    [Fact]
    public void Null_DBNull_NaN_And_Infinity_Are_Missing()
    {
        Assert.Null(DataValues.Normalize(null, DataType.Float64));
        Assert.Null(DataValues.Normalize(DBNull.Value, DataType.String));
        Assert.Null(DataValues.Normalize(double.NaN, DataType.Float64));
        Assert.Null(DataValues.Normalize(double.PositiveInfinity, DataType.Float64));
        Assert.Null(DataValues.Normalize(float.NaN, DataType.Float32));
        Assert.True(DataValues.Compare(null, -1e300) < 0); // missing sorts first
    }

    // ── Time zones (5.2-06, 5.2-15) ───────────────────────────────

    [Fact]
    public void Timestamps_Are_Utc_Instants_With_Explicit_Zone_Rules()
    {
        var utc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTimeOffset(utc), DataValues.Normalize(utc, DataType.Timestamp));

        var offset = new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.FromHours(2));
        var stored = (DateTimeOffset)DataValues.Normalize(offset, DataType.Timestamp);
        Assert.Equal(TimeSpan.Zero, stored.Offset);
        Assert.Equal(offset.UtcDateTime, stored.UtcDateTime);

        // Zone-less input is read in the field's zone (UTC unless declared).
        var unspecified = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Unspecified);
        Assert.Equal(new DateTimeOffset(utc), DataValues.Normalize(unspecified, DataType.Timestamp));

        // Text with an offset keeps it; text without uses the field zone.
        Assert.Equal(offset.UtcDateTime, ((DateTimeOffset)DataValues.Cast("2026-06-01T14:00:00+02:00", DataType.Timestamp)).UtcDateTime);
    }

    [Fact]
    public void A_Zone_The_Platform_Does_Not_Know_Is_Reported_Not_Guessed()
    {
        var t = DataType.TimestampIn("Not/A_Zone");
        Assert.False(DataValues.TryNormalize(new DateTime(2026, 1, 1), t, out _, out var error));
        Assert.Contains("Not/A_Zone", error);
    }

    [Fact]
    public void Dates_Are_Not_Strings()
    {
        Assert.False(DataValues.TryNormalize("2026-01-01", DataType.Date, out _, out _));
        Assert.Equal(new DcDate(2026, 1, 1), DataValues.Normalize(new DateTime(2026, 1, 1), DataType.Date));
        Assert.False(DataValues.TryNormalize(new DateTime(2026, 1, 1, 10, 0, 0), DataType.Date, out _, out _)); // time part would be lost
        Assert.True(DataValues.Compare(new DcDate(2025, 12, 31), new DcDate(2026, 1, 1)) < 0);
    }

    // ── Identity types (5.2-07, 5.2-17) ───────────────────────────

    [Fact]
    public void Entity_Ids_Compare_By_Namespace_And_Key()
    {
        Assert.Equal(new EntityId("machine", "M1"), EntityId.Parse("machine:M1"));
        Assert.NotEqual(new EntityId("machine", "M1"), new EntityId("sensor", "M1"));
        Assert.False(DataValues.TryNormalize("machine:M1", DataType.EntityId, out _, out _)); // never inferred from a string
    }

    // ── Structured types (5.2-08) ─────────────────────────────────

    [Fact]
    public void Structured_Values_Are_Validated_Deeply_And_Compared_By_Value()
    {
        var t = DataType.StructOf(new StructMember("name", DataType.String), new StructMember("tags", DataType.ListOf(DataType.String)));
        var a = DataValues.Normalize(new Dictionary<string, object> { ["name"] = "x", ["tags"] = new[] { "a", "b" } }, t);
        var b = DataValues.Normalize(new Dictionary<string, object> { ["name"] = "x", ["tags"] = new List<string> { "a", "b" } }, t);
        Assert.True(DataValues.Equals(a, b));
        Assert.Equal(DataValues.GetHashCode(a), DataValues.GetHashCode(b));
        Assert.False(DataValues.TryNormalize(new Dictionary<string, object> { ["name"] = 1 }, t, out _, out var err));
        Assert.Contains("name", err);
        Assert.False(DataValues.TryNormalize(new Dictionary<string, object> { ["other"] = "x" }, t, out _, out _));
    }

    // ── Serialization (5.2-16) ────────────────────────────────────

    public static IEnumerable<object[]> Samples() => new[]
    {
        new object[] { DataType.Bool, true },
        new object[] { DataType.Int64, long.MinValue },
        new object[] { DataType.UInt64, ulong.MaxValue },
        new object[] { DataType.Float64, 0.1 + 0.2 },
        new object[] { DataType.Float32, 3.4028235E+38f },
        new object[] { DataType.Decimal, 79228162514264337593543950335m },
        new object[] { DataType.String, "line\nbreak ☃ \"quoted\"" },
        new object[] { DataType.Date, new DcDate(1, 1, 1) },
        new object[] { DataType.Time, new DcTime(TimeSpan.TicksPerDay - 1) },
        new object[] { DataType.Timestamp, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(7) },
        new object[] { DataType.Duration, TimeSpan.FromDays(-3.25) },
        new object[] { DataType.Uuid, Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e") },
        new object[] { DataType.EntityId, new EntityId("site", "A:B") },
        new object[] { DataType.Binary, new byte[] { 1, 2, 3 } },
        new object[] { DataType.Coordinate, new Coordinate(1.5, -2.25) },
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void Values_Round_Trip_Through_Json_Text(DataType type, object value)
    {
        var normalized = DataValues.Normalize(value, type);
        string text = DataValues.ToJson(normalized, type).ToString();
        var back = DataValues.FromJson(JsonNode.Parse(text), type);
        Assert.True(DataValues.Equals(normalized, back), $"{type}: {text}");
    }

    [Fact]
    public void Types_Round_Trip_Through_Json()
    {
        var types = new[]
        {
            DataType.TimestampIn("Pacific/Auckland"), DataType.ListOf(DataType.MapOf(DataType.String, DataType.Decimal)),
            DataType.StructOf(new StructMember("a", DataType.Int32)), DataType.Extension("money")
        };
        foreach (var t in types) Assert.Equal(t, DataType.FromJson(JsonNode.Parse(t.ToJson().ToString())));
    }

    // ── Extension types (5.2-11) ──────────────────────────────────

    private sealed class Money
    {
        public decimal Amount; public string Currency;
        public override bool Equals(object o) => o is Money m && m.Amount == Amount && m.Currency == Currency;
        public override int GetHashCode() => HashCode.Combine(Amount, Currency);
    }

    private sealed class MoneyType : IDataTypeProvider
    {
        public string Name => "money";
        public string Version => "1.0";
        public bool TryNormalize(object value, out object result, out string error)
        {
            result = value as Money; error = result == null ? "not money" : null;
            return result != null;
        }
        public JsonNode ToJson(object v) => JsonNode.Object().Set("amount", JsonNode.From(((Money)v).Amount)).Set("currency", ((Money)v).Currency);
        public object FromJson(JsonNode n) => new Money { Amount = n["amount"].AsDecimal(), Currency = n["currency"].AsString() };
    }

    [Fact]
    public void Custom_Types_Are_Validated_Stored_And_Discoverable()
    {
        var options = new DataContextOptions();
        options.TypeProviders.Add(new MoneyType());
        using var ctx = DataContext.Create(options);
        var t = ctx.Datasets.CreateTable("prices", Schema.Builder().Key("sku", DataType.String).Add("price", DataType.Extension("money")).Build());
        t.Insert(new Dictionary<string, object> { ["sku"] = "A", ["price"] = new Money { Amount = 9.99m, Currency = "NZD" } });
        Assert.Throws<ConstraintViolationException>(() => t.Insert(new Dictionary<string, object> { ["sku"] = "B", ["price"] = 9.99 }));
        Assert.Equal(new Money { Amount = 9.99m, Currency = "NZD" }, t.Find("A")["price"]);
        Assert.Contains(ctx.Extensions.For(ExtensionPoints.DataType), e => e.Descriptor.Name == "money");

        using var other = DataContext.Create();
        Assert.Throws<ConstraintViolationException>(() =>
            other.Datasets.CreateTable("p", Schema.Builder().Key("sku", DataType.String).Add("price", DataType.Extension("money")).Build())
                .Insert(new Dictionary<string, object> { ["sku"] = "A", ["price"] = new Money() }));
    }

    // ── Regression tests from the P1 review ───────────────────────

    [Fact]
    public void Large_Integral_Doubles_Convert_Exactly()
    {
        Assert.Equal(9007199254740992L, DataValues.Normalize(9007199254740992.0, DataType.Int64));
        Assert.Equal(16777216, DataValues.Normalize(16777216f, DataType.Int32));
        Assert.Equal(123456789012345680L, DataValues.Normalize(1.23456789012345678e17, DataType.Int64));
        Assert.Equal(1152921504606846976m, DataValues.Normalize(1152921504606846976.0, DataType.Decimal));
    }

    [Fact]
    public void Numeric_Equality_Is_Exact()
    {
        Assert.True(DataValues.Equals(1L << 60, (double)(1L << 60)));
        Assert.False(DataValues.Equals(decimal.MinValue, decimal.MinValue + 1));
        Assert.False(DataValues.Equals(9007199254740993L, 9007199254740992.0));
        Assert.True(DataValues.Equals(0.1, 0.1m));
        Assert.Equal(DataValues.GetHashCode(1L << 60), DataValues.GetHashCode((double)(1L << 60)));
    }

    [Fact]
    public void Casts_Refuse_Overflow_And_Clock_Dependent_Results()
    {
        Assert.Throws<DataTypeMismatchException>(() => DataValues.Cast("1e39", DataType.Float32));
        Assert.Throws<DataTypeMismatchException>(() => DataValues.Cast("10:00", DataType.Timestamp));
    }

    [Fact]
    public void Daylight_Saving_Gaps_And_Overlaps_Are_Rejected_Not_Guessed()
    {
        var zone = DataType.TimestampIn("America/New_York");
        if (!DataValues.TryNormalize(new DateTime(2026, 1, 15, 12, 0, 0), zone, out _, out _)) return; // zone data not available here
        Assert.False(DataValues.TryNormalize(new DateTime(2026, 3, 8, 2, 30, 0), zone, out _, out var gap));
        Assert.Contains("does not exist", gap);
        Assert.False(DataValues.TryNormalize(new DateTime(2026, 11, 1, 1, 30, 0), zone, out _, out var overlap));
        Assert.Contains("twice", overlap);
    }

    [Fact]
    public void Collections_Have_A_Total_Order()
    {
        var a = DataValues.Normalize(new object[] { 1L, 2L }, DataType.ListOf(DataType.Int64));
        var b = DataValues.Normalize(new object[] { 1L, 3L }, DataType.ListOf(DataType.Int64));
        Assert.True(DataValues.Compare(a, b) < 0);
        Assert.True(DataValues.Compare(b, a) > 0);
        Assert.Equal(0, DataValues.Compare(a, DataValues.Normalize(new object[] { 1L, 2L }, DataType.ListOf(DataType.Int64))));
    }

    [Fact]
    public void Json_Rejects_Non_Ascii_Digits_And_Loose_Escapes()
    {
        Assert.Throws<FormatException>(() => JsonNode.Parse("1\u0663".Replace("\\u0663", "\u0663")));
        Assert.Throws<FormatException>(() => JsonNode.Parse("\"\\u 12a\""));
    }

    [Fact]
    public void The_Spec_Yaml_Schema_Parses()
    {
        var s = Schema.ParseYaml(@"
dataset: machines

fields:
  - name: machine_id
    type: string
    role: primary_key

  - name: temperature
    type: float64
    semantic_type: temperature
    unit: celsius

  - name: observed_at
    type: timestamp
    timezone: UTC
    role: event_time

  - name: location
    type: geometry
    crs: EPSG:4326
");
        Assert.Equal(new[] { "machine_id" }, s.PrimaryKey);
        Assert.Equal("celsius", s["temperature"].Unit);
        Assert.True(s["observed_at"].HasRole(FieldRoles.EventTime));
        Assert.Equal("EPSG:4326", s["location"].Crs);
        Assert.Throws<FormatException>(() => Yaml.Parse("a: &x 1\nb: *x".Replace("\\n", "\n")));
    }

    [Fact]
    public void Float_Equality_Matches_Hashing_And_Is_Transitive()
    {
        foreach (var (a, b) in new (object, object)[] { (0.1f, 0.1m), (0.1f, 0.1d), (0.1m, 0.1d), ((float)(1L << 60), 1L << 60), ((float)(1L << 60), (double)(1L << 60)) })
            if (DataValues.Equals(a, b)) Assert.Equal(DataValues.GetHashCode(a), DataValues.GetHashCode(b));
        Assert.False(DataValues.Equals(0.1f, 0.1m));   // 0.1f is 0.100000001490116…
        Assert.True(DataValues.Equals(0.1m, 0.1d));
        Assert.False(DataValues.Equals(0.1f, 0.1d));
        Assert.True(DataValues.Equals((float)(1L << 60), 1L << 60));
        Assert.True(DataValues.Equals((float)(1L << 60), (double)(1L << 60)));
    }

    [Fact]
    public void Yaml_Comments_Survive_Apostrophes_And_Escaped_Quotes()
    {
        var n = Yaml.Parse(string.Join(Environment.NewLine, "a: it's hot # note", "b: \"say \\\"hi\\\" # in quotes\" # real comment"));
        Assert.Equal("it's hot", n["a"].AsString());
        Assert.Equal("say \"hi\" # in quotes", n["b"].AsString());
    }
}
