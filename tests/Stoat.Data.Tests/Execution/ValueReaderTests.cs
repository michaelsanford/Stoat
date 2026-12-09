using Stoat.Core.Execution;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Execution;

public sealed class ValueReaderTests
{
    [Theory]
    [InlineData("int2", ResultValueKind.Number)]
    [InlineData("int4", ResultValueKind.Number)]
    [InlineData("int8", ResultValueKind.Number)]
    [InlineData("oid", ResultValueKind.Number)]
    [InlineData("numeric", ResultValueKind.Number)]
    [InlineData("float4", ResultValueKind.Number)]
    [InlineData("float8", ResultValueKind.Number)]
    [InlineData("bool", ResultValueKind.Boolean)]
    [InlineData("text", ResultValueKind.Text)]
    [InlineData("varchar", ResultValueKind.Text)]
    [InlineData("bpchar", ResultValueKind.Text)]
    [InlineData("name", ResultValueKind.Text)]
    [InlineData("char", ResultValueKind.Text)]
    [InlineData("uuid", ResultValueKind.Uuid)]
    [InlineData("timestamptz", ResultValueKind.Timestamp)]
    [InlineData("timestamp", ResultValueKind.Timestamp)]
    [InlineData("date", ResultValueKind.Date)]
    [InlineData("time", ResultValueKind.Time)]
    [InlineData("timetz", ResultValueKind.Time)]
    [InlineData("interval", ResultValueKind.Interval)]
    [InlineData("json", ResultValueKind.Json)]
    [InlineData("jsonb", ResultValueKind.Json)]
    [InlineData("bytea", ResultValueKind.Binary)]
    [InlineData("_int4", ResultValueKind.Array)]
    [InlineData("_text", ResultValueKind.Array)]
    [InlineData("inet", ResultValueKind.Text)]
    [InlineData("money", ResultValueKind.Text)]
    [InlineData("", ResultValueKind.Text)]
    public void MapsTypeNamesToKinds(string internalName, ResultValueKind expected) =>
        Assert.Equal(expected, ValueReader.KindOf(internalName));

    [Theory]
    [InlineData("int2", "-32768", -32768L)]
    [InlineData("int4", "42", 42L)]
    [InlineData("int8", "9223372036854775807", long.MaxValue)]
    [InlineData("oid", "4294967295", 4294967295L)]
    public void ParsesIntegersAsLong(string type, string text, long expected) =>
        Assert.Equal(expected, ValueReader.Parse(type, text));

    [Theory]
    [InlineData("1.50")]
    [InlineData("-0.001")]
    [InlineData("0")]
    [InlineData("12345678901234567890.12345678")]
    public void ParsesExactNumericsAsDecimalKeepingScale(string text)
    {
        var value = Assert.IsType<decimal>(ValueReader.Parse("numeric", text));
        Assert.Equal(text, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("123456789012345678901234567890123")]
    [InlineData("0.12345678901234567890123456789012")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void KeepsNumericsDecimalCannotHoldAsText(string text) =>
        Assert.Equal(text, ValueReader.Parse("numeric", text));

    [Theory]
    [InlineData("1.5", 1.5)]
    [InlineData("-2.25e-10", -2.25e-10)]
    [InlineData("Infinity", double.PositiveInfinity)]
    [InlineData("-Infinity", double.NegativeInfinity)]
    public void ParsesFloats(string text, double expected) =>
        Assert.Equal(expected, ValueReader.Parse("float8", text));

    [Fact]
    public void ParsesNaNFloat() => Assert.True(double.IsNaN((double)ValueReader.Parse("float4", "NaN")));

    [Theory]
    [InlineData("t", true)]
    [InlineData("f", false)]
    public void ParsesBooleans(string text, bool expected) => Assert.Equal(expected, ValueReader.Parse("bool", text));

    [Fact]
    public void ParsesUuid() =>
        Assert.Equal(Guid.Parse("6f1c2a52-7d0e-4d43-9a43-3f2b8d1c0a11"), ValueReader.Parse("uuid", "6f1c2a52-7d0e-4d43-9a43-3f2b8d1c0a11"));

    [Theory]
    [InlineData("2026-12-05 14:03:02.123456+00", "2026-12-05T14:03:02.1234560+00:00")]
    [InlineData("2026-12-05 14:03:02+00", "2026-12-05T14:03:02.0000000+00:00")]
    [InlineData("2026-12-05 09:33:02.5-04:30", "2026-12-05T14:03:02.5000000+00:00")]
    [InlineData("2026-12-05 19:03:02+05", "2026-12-05T14:03:02.0000000+00:00")]
    public void ParsesTimestamptzAsUtc(string text, string expectedRoundTrip)
    {
        var value = Assert.IsType<DateTimeOffset>(ValueReader.Parse("timestamptz", text));
        Assert.Equal(TimeSpan.Zero, value.Offset);
        Assert.Equal(expectedRoundTrip, value.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ParsesTimestampAsUnspecified()
    {
        var value = Assert.IsType<DateTime>(ValueReader.Parse("timestamp", "2026-12-05 14:03:02.25"));
        Assert.Equal(DateTimeKind.Unspecified, value.Kind);
        Assert.Equal(new DateTime(2026, 12, 5, 14, 3, 2, 250, DateTimeKind.Unspecified), value);
    }

    [Fact]
    public void ParsesDateAndTime()
    {
        Assert.Equal(new DateOnly(2026, 12, 5), ValueReader.Parse("date", "2026-12-05"));
        Assert.Equal(new TimeOnly(14, 3, 2, 500), ValueReader.Parse("time", "14:03:02.5"));
        Assert.Equal(new TimeOnly(0, 0), ValueReader.Parse("time", "00:00:00"));
    }

    [Theory]
    [InlineData("timestamptz", "infinity")]
    [InlineData("timestamptz", "0044-03-15 12:00:00+00 BC")]
    [InlineData("timestamp", "-infinity")]
    [InlineData("date", "infinity")]
    [InlineData("date", "10000-01-01")]
    [InlineData("time", "24:00:00")]
    [InlineData("timetz", "14:03:02+05:30")]
    [InlineData("json", "{\"a\": 1}")]
    [InlineData("jsonb", "{\"a\": 1}")]
    [InlineData("_int4", "{1,2,NULL}")]
    [InlineData("", "(1,acme)")]
    [InlineData("text", "  padded  ")]
    public void KeepsUnrepresentableOrTextualValuesAsText(string type, string text) =>
        Assert.Equal(text, ValueReader.Parse(type, text));

    [Theory]
    [InlineData("1 day", 1, 0, 0, 0, 0)]
    [InlineData("3 days 04:05:06", 3, 4, 5, 6, 0)]
    [InlineData("00:00:01.5", 0, 0, 0, 1, 500)]
    [InlineData("-1 days +02:00:00", -1, 2, 0, 0, 0)]
    [InlineData("-00:30:00", 0, 0, -30, 0, 0)]
    [InlineData("100:00:00", 0, 100, 0, 0, 0)]
    [InlineData("00:00:00", 0, 0, 0, 0, 0)]
    public void ParsesFixedLengthIntervals(string text, int days, int hours, int minutes, int seconds, int milliseconds)
    {
        var expected = TimeSpan.FromDays(days) + TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(milliseconds);
        Assert.Equal(expected, ValueReader.Parse("interval", text));
    }

    [Fact]
    public void ParsesMicrosecondIntervals() =>
        Assert.Equal(TimeSpan.FromTicks(10), ValueReader.Parse("interval", "00:00:00.000001"));

    [Theory]
    [InlineData("1 year 2 mons")]
    [InlineData("1 mon 3 days")]
    [InlineData("P1D")]
    [InlineData("@ 1 day")]
    [InlineData("99999999999 days")]
    [InlineData("1 day 00:61:00")]
    public void KeepsIntervalsWithoutFixedLengthAsText(string text) =>
        Assert.Equal(text, ValueReader.Parse("interval", text));

    [Fact]
    public void ParsesHexBytea() =>
        Assert.Equal(new byte[] { 0xde, 0xad, 0xbe, 0xef }, ValueReader.Parse("bytea", "\\xdeadbeef"));

    [Fact]
    public void ParsesEmptyHexBytea() => Assert.Equal(Array.Empty<byte>(), ValueReader.Parse("bytea", "\\x"));

    [Fact]
    public void ParsesEscapeBytea() =>
        Assert.Equal(new byte[] { (byte)'a', 0, (byte)'\\', 0xff }, ValueReader.ParseBytea("a\\000\\\\\\377"));

    [Fact]
    public void MalformedByteaStaysText() => Assert.Equal("\\xabc", ValueReader.Parse("bytea", "\\xabc"));

    [Fact]
    public void InvalidOctalByteaAndDoubleSignedIntervalStayText()
    {
        Assert.Null(ValueReader.ParseBytea("\\400"));
        Assert.Equal("--01:00:00", ValueReader.Parse("interval", "--01:00:00"));
    }

    [Theory]
    [InlineData("int8", "not-a-number")]
    [InlineData("float8", "not-a-float")]
    [InlineData("bool", "maybe")]
    [InlineData("uuid", "not-a-uuid")]
    [InlineData("date", "not-a-date")]
    [InlineData("time", "not-a-time")]
    [InlineData("timestamptz", "not-a-ts")]
    [InlineData("interval", "")]
    [InlineData("interval", "   ")]
    [InlineData("interval", "00:00:60")]
    [InlineData("interval", "00:00:01.12345678")]
    [InlineData("interval", "00:00:01.1.2")]
    [InlineData("interval", "9999999999999 days")]
    [InlineData("bytea", "\\xZZZZ")]
    [InlineData("bytea", "abc\u0080")]
    [InlineData("bytea", "\\12")]
    public void UnparseableTypedValuesFallBackToText(string type, string text) =>
        Assert.Equal(text, ValueReader.Parse(type, text));
}
