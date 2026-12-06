using Stoat.Core.Execution;

namespace Stoat.Core.Tests.Execution;

public sealed class ResultValueFormatterTests
{
    private static readonly DateTimeOffset Placed = new DateTimeOffset(2026, 11, 26, 2, 17, 1, TimeSpan.Zero).AddTicks(4_820_000);

    [Fact]
    public void Null_is_NULL()
    {
        Assert.Equal(new CellText("NULL", "", CellStyle.Null), ResultValueFormatter.Format(null, ResultValueKind.Text));
        Assert.Equal(new CellText("NULL", "", CellStyle.Null), ResultValueFormatter.Format(null, ResultValueKind.Number));
    }

    public static TheoryData<object, string> Numbers => new()
    {
        { 42L, "42" },
        { -7L, "-7" },
        { 5, "5" },
        { 261.70m, "261.70" },
        { 0.000m, "0.000" },
        { -12345678901234.5678m, "-12345678901234.5678" },
        { 0.1, "0.1" },
        { 1e300, "1E+300" },
        { 1.5f, "1.5" },
        { double.NaN, "NaN" },
        { double.PositiveInfinity, "Infinity" },
        { double.NegativeInfinity, "-Infinity" },
        { "123456789012345678901234567890.123", "123456789012345678901234567890.123" },
    };

    [Theory]
    [MemberData(nameof(Numbers))]
    public void Numbers_use_invariant_text(object value, string expected)
    {
        var cell = ResultValueFormatter.Format(value, ResultValueKind.Number);
        Assert.Equal(expected, cell.Main);
        Assert.Equal("", cell.Suffix);
        Assert.Equal(CellStyle.Number, cell.Style);
    }

    [Fact]
    public void Numbers_ignore_the_current_culture()
    {
        var saved = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("fr-CA");
            Assert.Equal("261.70", ResultValueFormatter.Format(261.70m, ResultValueKind.Number).Main);
            Assert.Equal("0.5", ResultValueFormatter.Format(0.5, ResultValueKind.Number).Main);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = saved;
        }
    }

    [Fact]
    public void Booleans()
    {
        Assert.Equal(new CellText("true", "", CellStyle.Boolean), ResultValueFormatter.Format(true, ResultValueKind.Boolean));
        Assert.Equal(new CellText("false", "", CellStyle.Boolean), ResultValueFormatter.Format(false, ResultValueKind.Boolean));
    }

    [Fact]
    public void Timestamptz_splits_the_offset()
    {
        var cell = ResultValueFormatter.Format(Placed, ResultValueKind.Timestamp);
        Assert.Equal(new CellText("2026-11-26 02:17:01.482", "+00", CellStyle.Timestamp), cell);
        Assert.Equal("2026-11-26 02:17:01.482+00", cell.ToString());
    }

    [Fact]
    public void Timestamps_always_show_milliseconds()
    {
        var whole = new DateTimeOffset(2026, 11, 26, 2, 17, 1, TimeSpan.Zero);
        Assert.Equal("2026-11-26 02:17:01.000", ResultValueFormatter.Format(whole, ResultValueKind.Timestamp).Main);
    }

    [Fact]
    public void Timestamps_show_microseconds_when_present()
    {
        var micro = Placed.AddTicks(1_170);
        Assert.Equal("2026-11-26 02:17:01.482117", ResultValueFormatter.Format(micro, ResultValueKind.Timestamp).Main);
    }

    [Theory]
    [InlineData(-5, 0, "-05")]
    [InlineData(5, 30, "+05:30")]
    [InlineData(-3, -30, "-03:30")]
    [InlineData(14, 0, "+14")]
    public void Offsets_as_PostgreSQL_prints_them(int hours, int minutes, string expected)
    {
        var value = new DateTimeOffset(2026, 1, 2, 3, 4, 5, new TimeSpan(hours, minutes, 0));
        var cell = ResultValueFormatter.Format(value, ResultValueKind.Timestamp);
        Assert.Equal("2026-01-02 03:04:05.000", cell.Main);
        Assert.Equal(expected, cell.Suffix);
    }

    [Fact]
    public void Timestamp_without_zone_has_no_suffix()
    {
        var cell = ResultValueFormatter.Format(new DateTime(2026, 11, 26, 2, 17, 1, 482), ResultValueKind.Timestamp);
        Assert.Equal(new CellText("2026-11-26 02:17:01.482", "", CellStyle.Timestamp), cell);
    }

    [Fact]
    public void Infinite_timestamps()
    {
        Assert.Equal("infinity", ResultValueFormatter.Format(DateTime.MaxValue, ResultValueKind.Timestamp).Main);
        Assert.Equal("-infinity", ResultValueFormatter.Format(DateTime.MinValue, ResultValueKind.Timestamp).Main);
        Assert.Equal("infinity", ResultValueFormatter.Format(DateTimeOffset.MaxValue, ResultValueKind.Timestamp).Main);
        Assert.Equal("-infinity", ResultValueFormatter.Format(DateTimeOffset.MinValue, ResultValueKind.Timestamp).Main);
        Assert.Equal("", ResultValueFormatter.Format(DateTimeOffset.MaxValue, ResultValueKind.Timestamp).Suffix);
    }

    [Fact]
    public void Dates_and_times()
    {
        Assert.Equal(new CellText("2026-12-05", "", CellStyle.Text), ResultValueFormatter.Format(new DateOnly(2026, 12, 5), ResultValueKind.Date));
        Assert.Equal("infinity", ResultValueFormatter.Format(DateOnly.MaxValue, ResultValueKind.Date).Main);
        Assert.Equal("14:03:09", ResultValueFormatter.Format(new TimeOnly(14, 3, 9), ResultValueKind.Time).Main);
        Assert.Equal("14:03:09.5", ResultValueFormatter.Format(new TimeOnly(14, 3, 9, 500), ResultValueKind.Time).Main);
        Assert.Equal("14:03:09.000123", ResultValueFormatter.Format(new TimeOnly(14, 3, 9).Add(TimeSpan.FromTicks(1_230)), ResultValueKind.Time).Main);
        Assert.Equal(new CellText("14:03:09+05:30", "", CellStyle.Text), ResultValueFormatter.Format("14:03:09+05:30", ResultValueKind.Time));
    }

    public static TheoryData<TimeSpan, string> Intervals => new()
    {
        { TimeSpan.Zero, "00:00:00" },
        { new TimeSpan(1, 2, 3, 4), "1 day 02:03:04" },
        { new TimeSpan(3, 0, 0, 0), "3 days 00:00:00" },
        { TimeSpan.FromSeconds(1.5), "00:00:01.5" },
        { TimeSpan.FromTicks(10), "00:00:00.000001" },
        { -new TimeSpan(3, 4, 0, 0), "-3 days -04:00:00" },
        { -TimeSpan.FromMinutes(90), "-01:30:00" },
        { new TimeSpan(0, 100, 0, 0), "4 days 04:00:00" },
    };

    [Theory]
    [MemberData(nameof(Intervals))]
    public void Intervals_in_PostgreSQL_style(TimeSpan value, string expected)
    {
        var cell = ResultValueFormatter.Format(value, ResultValueKind.Interval);
        Assert.Equal(expected, cell.Main);
        Assert.Equal(CellStyle.Text, cell.Style);
    }

    [Fact]
    public void Interval_extremes_do_not_throw()
    {
        Assert.StartsWith("-", ResultValueFormatter.Format(TimeSpan.MinValue, ResultValueKind.Interval).Main, StringComparison.Ordinal);
        Assert.Contains("days", ResultValueFormatter.Format(TimeSpan.MaxValue, ResultValueKind.Interval).Main, StringComparison.Ordinal);
    }

    [Fact]
    public void Interval_text_with_months_is_kept()
    {
        Assert.Equal("1 mon 2 days", ResultValueFormatter.Format("1 mon 2 days", ResultValueKind.Interval).Main);
    }

    [Fact]
    public void Uuid_is_lower_case()
    {
        var id = Guid.Parse("8F14E45F-CEEA-4E7A-9A3B-1C2D3E4F5A6B");
        Assert.Equal(new CellText("8f14e45f-ceea-4e7a-9a3b-1c2d3e4f5a6b", "", CellStyle.Text), ResultValueFormatter.Format(id, ResultValueKind.Uuid));
    }

    [Fact]
    public void Json_is_one_line()
    {
        const string Json = "{\n  \"a\": 1,\n  \"b\": [1, 2],\n  \"c\": \"x  y\\\" z\"\n}";
        var cell = ResultValueFormatter.Format(Json, ResultValueKind.Json);
        Assert.Equal("{\"a\":1,\"b\":[1,2],\"c\":\"x  y\\\" z\"}", cell.Main);
        Assert.Equal(CellStyle.Json, cell.Style);
    }

    [Fact]
    public void Invalid_json_collapses_whitespace()
    {
        Assert.Equal("{ not json }", ResultValueFormatter.Format("{  not\n\tjson }", ResultValueKind.Json).Main);
    }

    [Fact]
    public void Binary_is_hex()
    {
        var cell = ResultValueFormatter.Format(new byte[] { 0xDE, 0xAD, 0x01 }, ResultValueKind.Binary);
        Assert.Equal(new CellText("\\xdead01", "", CellStyle.Binary), cell);
        Assert.Equal("\\x", ResultValueFormatter.Format(Array.Empty<byte>(), ResultValueKind.Binary).Main);
    }

    [Fact]
    public void Long_binary_is_cut()
    {
        var cell = ResultValueFormatter.Format(new byte[10_000], ResultValueKind.Binary);
        Assert.Equal(ResultValueFormatter.MaxCellChars, cell.Main.Length);
        Assert.EndsWith("…", cell.Main, StringComparison.Ordinal);
        Assert.StartsWith("\\x0000", cell.Main, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_shows_control_characters()
    {
        var cell = ResultValueFormatter.Format("a\r\nb\tc\nd", ResultValueKind.Text);
        Assert.Equal(new CellText("a↵b→c↵d", "", CellStyle.Text), cell);
        Assert.Equal("{1,2,3}", ResultValueFormatter.Format("{1,2,3}", ResultValueKind.Array).Main);
    }

    [Theory]
    [InlineData(ResultValueFormatter.MaxCellChars, false)]
    [InlineData(ResultValueFormatter.MaxCellChars + 1, true)]
    [InlineData(100_000, true)]
    public void Long_text_is_cut_with_an_ellipsis(int length, bool cut)
    {
        var main = ResultValueFormatter.Format(new string('x', length), ResultValueKind.Text).Main;
        if (cut)
        {
            Assert.Equal(ResultValueFormatter.MaxCellChars, main.Length);
            Assert.Equal(new string('x', ResultValueFormatter.MaxCellChars - 1) + "…", main);
        }
        else
        {
            Assert.Equal(length, main.Length);
        }
    }

    [Fact]
    public void Long_text_with_line_breaks_is_cut_after_replacing_them()
    {
        var main = ResultValueFormatter.Format(string.Concat(Enumerable.Repeat("ab\n", 1_000)), ResultValueKind.Text).Main;
        Assert.Equal(ResultValueFormatter.MaxCellChars, main.Length);
        Assert.StartsWith("ab↵ab↵", main, StringComparison.Ordinal);
    }

    [Fact]
    public void Mismatched_types_fall_back_to_text()
    {
        Assert.Equal(new CellText("42", "", CellStyle.Text), ResultValueFormatter.Format(42L, ResultValueKind.Boolean));
        Assert.Equal(new CellText("abc", "", CellStyle.Text), ResultValueFormatter.Format("abc", ResultValueKind.Timestamp));
        Assert.Equal(new CellText("True", "", CellStyle.Text), ResultValueFormatter.Format(true, ResultValueKind.Number));
        Assert.Equal(new CellText("1.5", "", CellStyle.Text), ResultValueFormatter.Format(1.5m, ResultValueKind.Text));
    }

    [Fact]
    public void Plain_is_whole_and_unchanged()
    {
        Assert.Equal("", ResultValueFormatter.Plain(null, ResultValueKind.Text));
        Assert.Equal("a\r\nb", ResultValueFormatter.Plain("a\r\nb", ResultValueKind.Text));
        Assert.Equal(1_000, ResultValueFormatter.Plain(new string('x', 1_000), ResultValueKind.Text).Length);
        Assert.Equal("2026-11-26 02:17:01.482+00", ResultValueFormatter.Plain(Placed, ResultValueKind.Timestamp));
        Assert.Equal("{ \"a\": 1 }", ResultValueFormatter.Plain("{ \"a\": 1 }", ResultValueKind.Json));
        Assert.Equal(2 + 2_000, ResultValueFormatter.Plain(new byte[1_000], ResultValueKind.Binary).Length);
        Assert.Equal("261.70", ResultValueFormatter.Plain(261.70m, ResultValueKind.Number));
    }

    [Fact]
    public void Export_text_uses_ISO_timestamps()
    {
        Assert.Equal("2026-11-26T02:17:01.4820000+00:00", ResultValueFormatter.ExportText(Placed, ResultValueKind.Timestamp));
        Assert.Equal("2026-11-26T02:17:01.482", ResultValueFormatter.ExportText(new DateTime(2026, 11, 26, 2, 17, 1, 482), ResultValueKind.Timestamp));
        Assert.Equal("2026-11-26T02:17:01", ResultValueFormatter.ExportText(new DateTime(2026, 11, 26, 2, 17, 1), ResultValueKind.Timestamp));
        Assert.Null(ResultValueFormatter.ExportText(null, ResultValueKind.Timestamp));
    }

    [Fact]
    public void Pretty_json_indents_by_two_spaces()
    {
        Assert.Equal("{\n  \"a\": [\n    1,\n    \"é\"\n  ]\n}", ResultValueFormatter.PrettyJson("{\"a\":[1,\"é\"]}"));
        Assert.Equal("42", ResultValueFormatter.PrettyJson(" 42 "));
        Assert.Null(ResultValueFormatter.PrettyJson("{oops"));
        Assert.Null(ResultValueFormatter.PrettyJson(""));
    }

    [Fact]
    public void Nulls_sort_last()
    {
        Assert.True(ResultValueFormatter.Compare(null, 1L, ResultValueKind.Number) > 0);
        Assert.True(ResultValueFormatter.Compare(1L, null, ResultValueKind.Number) < 0);
        Assert.Equal(0, ResultValueFormatter.Compare(null, null, ResultValueKind.Text));
        Assert.True(ResultValueFormatter.Compare(null, "", ResultValueKind.Text) > 0);
    }

    [Fact]
    public void Numbers_compare_numerically_across_types()
    {
        Assert.True(ResultValueFormatter.Compare(9L, 10L, ResultValueKind.Number) < 0);
        Assert.True(ResultValueFormatter.Compare(9L, 10.5m, ResultValueKind.Number) < 0);
        Assert.True(ResultValueFormatter.Compare(2.5, 2L, ResultValueKind.Number) > 0);
        Assert.Equal(0, ResultValueFormatter.Compare(2.50m, "2.5", ResultValueKind.Number));
        Assert.Equal(0, ResultValueFormatter.Compare(2.00m, 2L, ResultValueKind.Number));
        Assert.True(ResultValueFormatter.Compare("99999999999999999999999999999999", 5L, ResultValueKind.Number) > 0);
        Assert.True(ResultValueFormatter.Compare("9", "10", ResultValueKind.Number) < 0);
        Assert.True(ResultValueFormatter.Compare(double.NaN, double.PositiveInfinity, ResultValueKind.Number) > 0);
        Assert.True(ResultValueFormatter.Compare(1e300, double.NaN, ResultValueKind.Number) < 0);
        Assert.True(ResultValueFormatter.Compare("NaN", 1m, ResultValueKind.Number) > 0);
        Assert.True(ResultValueFormatter.Compare(-1.5f, 0L, ResultValueKind.Number) < 0);
    }

    [Fact]
    public void Text_digits_compare_as_text_outside_number_columns()
    {
        Assert.True(ResultValueFormatter.Compare("9", "10", ResultValueKind.Text) > 0);
    }

    [Fact]
    public void Timestamps_compare_chronologically()
    {
        var earlier = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.FromHours(5)); // 07:00 UTC
        var later = new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);
        Assert.True(ResultValueFormatter.Compare(earlier, later, ResultValueKind.Timestamp) < 0);
        Assert.True(ResultValueFormatter.Compare(new DateTime(2026, 1, 1, 9, 0, 0), later, ResultValueKind.Timestamp) > 0);
        Assert.True(ResultValueFormatter.Compare(DateTime.MaxValue, later, ResultValueKind.Timestamp) > 0);
    }

    [Fact]
    public void Other_kinds_compare_by_value()
    {
        Assert.True(ResultValueFormatter.Compare(new DateOnly(2026, 2, 1), new DateOnly(2026, 10, 1), ResultValueKind.Date) < 0);
        Assert.True(ResultValueFormatter.Compare(new TimeOnly(9, 0), new TimeOnly(10, 0), ResultValueKind.Time) < 0);
        Assert.True(ResultValueFormatter.Compare(TimeSpan.FromHours(2), TimeSpan.FromDays(1), ResultValueKind.Interval) < 0);
        Assert.True(ResultValueFormatter.Compare(false, true, ResultValueKind.Boolean) < 0);
        Assert.True(ResultValueFormatter.Compare(new byte[] { 9 }, new byte[] { 1, 0 }, ResultValueKind.Binary) < 0);
        Assert.True(ResultValueFormatter.Compare(new byte[] { 1, 2 }, new byte[] { 1, 3 }, ResultValueKind.Binary) < 0);
        Assert.Equal(0, ResultValueFormatter.Compare(new byte[] { 1 }, new byte[] { 1 }, ResultValueKind.Binary));
    }

    [Fact]
    public void Guids_compare_by_text()
    {
        // Guid.CompareTo orders by its internal fields; the text order is what the user sees.
        var a = Guid.Parse("00000001-0000-0000-0000-0000000000ff");
        var b = Guid.Parse("00000000-ffff-0000-0000-000000000000");
        Assert.True(ResultValueFormatter.Compare(b, a, ResultValueKind.Uuid) < 0);
    }

    [Fact]
    public void Text_compares_ignoring_case_then_ordinally()
    {
        Assert.True(ResultValueFormatter.Compare("apple", "Banana", ResultValueKind.Text) < 0);
        Assert.True(ResultValueFormatter.Compare("A", "a", ResultValueKind.Text) < 0);
        Assert.Equal(0, ResultValueFormatter.Compare("same", "same", ResultValueKind.Text));
    }

    [Fact]
    public void Sorting_a_mixed_number_column()
    {
        object?[] values = [10L, null, 2.5, "NaN", -1m, 3L];
        var sorted = values.Order(Comparer<object?>.Create((x, y) => ResultValueFormatter.Compare(x, y, ResultValueKind.Number))).ToList();
        Assert.Equal([-1m, 2.5, 3L, 10L, "NaN", null], sorted);
    }

    [Fact]
    public void Cut_does_not_split_surrogate_pairs_and_large_json_compacts()
    {
        var emoji = new string('a', 9) + "\U0001F600!";
        var cut = ResultValueFormatter.Cut(emoji, 11);
        Assert.Equal("aaaaaaaaa…", cut);

        var largeJson = "{\n  \"key\": \"" + new string('x', 20_000) + "\"\n}";
        var cell = ResultValueFormatter.Format(largeJson, ResultValueKind.Json);
        Assert.StartsWith("{\"key\":\"xxxx", cell.Main, StringComparison.Ordinal);
        Assert.Equal(ResultValueFormatter.MaxCellChars, cell.Main.Length);
    }
}
