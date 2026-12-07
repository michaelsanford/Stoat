using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stoat.Core.Execution;

/// <summary>How the grid styles a cell.</summary>
public enum CellStyle
{
    /// <summary>SQL NULL, shown as a muted <c>NULL</c>.</summary>
    Null,

    /// <summary>Text, and dates, times, intervals, UUIDs and arrays.</summary>
    Text,

    /// <summary>A number, right-aligned.</summary>
    Number,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary>A timestamp; its offset is in <see cref="CellText.Suffix"/>.</summary>
    Timestamp,

    /// <summary>A one-line JSON preview.</summary>
    Json,

    /// <summary>bytea as <c>\x</c> and hex.</summary>
    Binary,
}

/// <summary>A cell's display text split so the grid can mute part of it (a timestamp's offset).</summary>
/// <param name="Main">The text shown in the cell's normal colour.</param>
/// <param name="Suffix">Text shown muted after <paramref name="Main"/>, such as <c>+00</c>; empty when none.</param>
/// <param name="Style">How the cell is styled.</param>
public readonly record struct CellText(string Main, string Suffix, CellStyle Style)
{
    /// <summary><see cref="Main"/> followed by <see cref="Suffix"/>.</summary>
    public override string ToString() => Main + Suffix;
}

/// <summary>
/// Turns result values (typed as <see cref="ResultValueKind"/> describes) into text for the grid, the clipboard and
/// exports, and orders them for sorting. Everything uses the invariant culture and PostgreSQL's spellings, so a value
/// reads the same whatever the machine's locale.
/// </summary>
public static class ResultValueFormatter
{
    /// <summary>Display text longer than this is cut to <c>MaxCellChars - 1</c> characters and an ellipsis.</summary>
    public const int MaxCellChars = 500;

    private const string Ellipsis = "…";
    private const string DisplayTimestamp = "yyyy-MM-dd HH:mm:ss.fff";
    private const string DisplayTimestampMicros = "yyyy-MM-dd HH:mm:ss.ffffff";
    private const string IsoTimestamp = "yyyy-MM-ddTHH:mm:ss.FFFFFFF";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private enum Mode
    {
        /// <summary>The grid: cut, one line.</summary>
        Display,

        /// <summary>Copying a cell: PostgreSQL-style text, whole and unchanged.</summary>
        Copy,

        /// <summary>CSV, JSON and Markdown exports: whole, with ISO 8601 timestamps.</summary>
        Export,
    }

    /// <summary>
    /// The grid's text for a value: NULL as <c>NULL</c>, numbers and booleans as PostgreSQL prints them, timestamps
    /// as <c>2026-11-26 02:17:01.482</c> with the offset (<c>+00</c>) in the suffix, JSON on one line, bytea as
    /// <c>\x</c> hex, and text with line breaks shown as <c>↵</c> and tabs as <c>→</c>. Anything longer than
    /// <see cref="MaxCellChars"/> is cut with an ellipsis.
    /// </summary>
    /// <param name="value">The value: null for SQL NULL, otherwise of the CLR type <paramref name="kind"/> documents.</param>
    /// <param name="kind">The column's kind. A value whose type does not match is shown as plain text.</param>
    public static CellText Format(object? value, ResultValueKind kind)
    {
        if (value is null)
        {
            return new CellText("NULL", string.Empty, CellStyle.Null);
        }

        var (main, suffix, style) = Render(value, kind, Mode.Display);
        return new CellText(Cut(main, MaxCellChars), suffix, style);
    }

    /// <summary>
    /// The text copied for a cell: like <see cref="Format"/> but whole (never cut), with text, JSON and bytea exactly
    /// as received and the timestamp's offset included. SQL NULL copies as an empty string.
    /// </summary>
    public static string Plain(object? value, ResultValueKind kind)
    {
        if (value is null)
        {
            return string.Empty;
        }

        var (main, suffix, _) = Render(value, kind, Mode.Copy);
        return main + suffix;
    }

    /// <summary>
    /// Full-fidelity text for exports: like <see cref="Plain"/>, but timestamps in ISO 8601
    /// (<c>2026-11-26T02:17:01.4820000+00:00</c> with an offset, <c>2026-11-26T02:17:01.482</c> without). Null for SQL NULL.
    /// </summary>
    internal static string? ExportText(object? value, ResultValueKind kind)
    {
        if (value is null)
        {
            return null;
        }

        var (main, suffix, _) = Render(value, kind, Mode.Export);
        return main + suffix;
    }

    /// <summary>The JSON indented by two spaces for the inspector, or null when it does not parse.</summary>
    public static string? PrettyJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
            {
                Indented = true,
                IndentSize = 2,
                NewLine = "\n",
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }))
            {
                document.RootElement.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Orders two values of a column for sorting. NULL sorts after every value (the caller keeps NULLs last when the
    /// direction is reversed). Numbers compare numerically across <see cref="long"/>, <see cref="decimal"/>,
    /// <see cref="double"/> and numeric text, with NaN after every other number as in PostgreSQL; timestamps
    /// chronologically (a <see cref="DateTime"/> without a zone is taken as UTC); dates, times and intervals by value;
    /// UUIDs by their text; <c>false</c> before <c>true</c>; bytea by length then bytes; anything else by
    /// <see cref="Plain"/> text, case-insensitively and then ordinally.
    /// </summary>
    public static int Compare(object? a, object? b, ResultValueKind kind)
    {
        if (a is null || b is null)
        {
            return a is null ? (b is null ? 0 : 1) : -1;
        }

        if (kind == ResultValueKind.Number && CompareNumbers(a, b) is { } byNumber)
        {
            return byNumber;
        }

        switch (a, b)
        {
            case (DateTimeOffset or DateTime, DateTimeOffset or DateTime):
                return UtcTicks(a).CompareTo(UtcTicks(b));
            case (DateOnly x, DateOnly y):
                return x.CompareTo(y);
            case (TimeOnly x, TimeOnly y):
                return x.CompareTo(y);
            case (TimeSpan x, TimeSpan y):
                return x.CompareTo(y);
            case (Guid x, Guid y):
                Span<char> leftGuid = stackalloc char[36];
                Span<char> rightGuid = stackalloc char[36];
                x.TryFormat(leftGuid, out _, "D");
                y.TryFormat(rightGuid, out _, "D");
                return leftGuid.SequenceCompareTo(rightGuid);
            case (bool x, bool y):
                return x.CompareTo(y);
            case (byte[] x, byte[] y):
                return x.Length != y.Length ? x.Length.CompareTo(y.Length) : x.AsSpan().SequenceCompareTo(y);
            default:
                break;
        }

        var left = Plain(a, kind);
        var right = Plain(b, kind);
        var ignoringCase = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        return ignoringCase != 0 ? ignoringCase : string.CompareOrdinal(left, right);
    }

    private static (string Main, string Suffix, CellStyle Style) Render(object value, ResultValueKind kind, Mode mode)
    {
        var rendered = kind switch
        {
            ResultValueKind.Number => Number(value),
            ResultValueKind.Boolean when value is bool b => (b ? "true" : "false", string.Empty, CellStyle.Boolean),
            ResultValueKind.Timestamp => Timestamp(value, mode),
            ResultValueKind.Date when value is DateOnly d => (Date(d), string.Empty, CellStyle.Text),
            ResultValueKind.Time when value is TimeOnly t => (Time(t), string.Empty, CellStyle.Text),
            ResultValueKind.Time when value is string s => (s, string.Empty, CellStyle.Text),
            ResultValueKind.Interval when value is TimeSpan span => (Interval(span), string.Empty, CellStyle.Text),
            ResultValueKind.Interval when value is string s => (s, string.Empty, CellStyle.Text),
            ResultValueKind.Uuid when value is Guid g => (g.ToString("D"), string.Empty, CellStyle.Text),
            ResultValueKind.Json when value is string s => (mode == Mode.Display ? OneLineJson(s) : s, string.Empty, CellStyle.Json),
            ResultValueKind.Binary when value is byte[] bytes => (Hex(bytes, mode == Mode.Display ? MaxCellChars : int.MaxValue), string.Empty, CellStyle.Binary),
            ResultValueKind.Text or ResultValueKind.Array when value is string s => (mode == Mode.Display ? OneLine(s) : s, string.Empty, CellStyle.Text),
            _ => null,
        };

        return rendered ?? (Convert.ToString(value, Invariant) ?? string.Empty, string.Empty, CellStyle.Text);
    }

    private static (string, string, CellStyle)? Number(object value) => value switch
    {
        long or int or short or sbyte or byte or ushort or uint or ulong =>
            (Convert.ToString(value, Invariant)!, string.Empty, CellStyle.Number),
        decimal m => (m.ToString(Invariant), string.Empty, CellStyle.Number),
        double d => (Double(d), string.Empty, CellStyle.Number),
        float f => (Double(f, single: true), string.Empty, CellStyle.Number),
        string s => (s, string.Empty, CellStyle.Number),
        _ => null,
    };

    private static string Double(double d, bool single = false) => d switch
    {
        double.NaN => "NaN",
        double.PositiveInfinity => "Infinity",
        double.NegativeInfinity => "-Infinity",
        _ => single ? ((float)d).ToString("R", Invariant) : d.ToString("R", Invariant),
    };

    private static (string, string, CellStyle)? Timestamp(object value, Mode mode)
    {
        switch (value)
        {
            case DateTimeOffset dto when dto.UtcTicks == DateTime.MaxValue.Ticks || dto == DateTimeOffset.MaxValue:
                return ("infinity", string.Empty, CellStyle.Timestamp);
            case DateTimeOffset dto when dto.UtcTicks == DateTime.MinValue.Ticks || dto == DateTimeOffset.MinValue:
                return ("-infinity", string.Empty, CellStyle.Timestamp);
            case DateTimeOffset dto when mode == Mode.Export:
                return (dto.ToString("O", Invariant), string.Empty, CellStyle.Timestamp);
            case DateTimeOffset dto:
                return (DisplayDateTime(dto.DateTime), Offset(dto.Offset), CellStyle.Timestamp);
            case DateTime dt when dt == DateTime.MaxValue:
                return ("infinity", string.Empty, CellStyle.Timestamp);
            case DateTime dt when dt == DateTime.MinValue:
                return ("-infinity", string.Empty, CellStyle.Timestamp);
            case DateTime dt when mode == Mode.Export:
                return (dt.ToString(IsoTimestamp, Invariant), string.Empty, CellStyle.Timestamp);
            case DateTime dt:
                return (DisplayDateTime(dt), string.Empty, CellStyle.Timestamp);
            default:
                return null;
        }
    }

    /// <summary>Always milliseconds; microseconds when there is anything below the millisecond.</summary>
    private static string DisplayDateTime(DateTime dt) =>
        dt.ToString(dt.Ticks % TimeSpan.TicksPerMillisecond == 0 ? DisplayTimestamp : DisplayTimestampMicros, Invariant);

    /// <summary>The offset as PostgreSQL prints it: <c>+00</c>, <c>-05</c>, <c>+05:30</c>.</summary>
    private static string Offset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return abs.Minutes == 0
            ? string.Create(Invariant, $"{sign}{abs.Hours:00}")
            : string.Create(Invariant, $"{sign}{abs.Hours:00}:{abs.Minutes:00}");
    }

    private static string Date(DateOnly d) =>
        d == DateOnly.MaxValue ? "infinity" : d == DateOnly.MinValue ? "-infinity" : d.ToString("yyyy-MM-dd", Invariant);

    /// <summary><c>HH:mm:ss</c>, with fractional seconds (trailing zeros dropped) when there are any.</summary>
    private static string Time(TimeOnly t) => t.ToString("HH:mm:ss.FFFFFF", Invariant);

    /// <summary>
    /// <c>[-]D day[s] [-]HH:MM:SS[.ffffff]</c> as PostgreSQL's default style prints a day-time interval: the days are
    /// left out when zero, the fraction when zero (trailing zeros dropped), and a negative interval carries the sign on
    /// both parts (<c>-3 days -04:00:00</c>).
    /// </summary>
    internal static string Interval(TimeSpan span)
    {
        var negative = span.Ticks < 0;
        var magnitude = negative ? (ulong)(-(span.Ticks + 1)) + 1 : (ulong)span.Ticks;
        var days = magnitude / TimeSpan.TicksPerDay;
        var rest = magnitude % TimeSpan.TicksPerDay;
        var hours = rest / TimeSpan.TicksPerHour;
        rest %= TimeSpan.TicksPerHour;
        var minutes = rest / TimeSpan.TicksPerMinute;
        rest %= TimeSpan.TicksPerMinute;
        var seconds = rest / TimeSpan.TicksPerSecond;
        var fraction = rest % TimeSpan.TicksPerSecond;

        var sign = negative ? "-" : string.Empty;
        var builder = new StringBuilder();
        if (days > 0)
        {
            builder.Append(Invariant, $"{sign}{days} {(days == 1 ? "day" : "days")} ");
        }

        builder.Append(Invariant, $"{sign}{hours:00}:{minutes:00}:{seconds:00}");
        if (fraction > 0)
        {
            // Ticks are 100 ns; PostgreSQL keeps microseconds.
            var micros = fraction / 10;
            if (micros > 0)
            {
                builder.Append('.').Append(micros.ToString("000000", Invariant).TrimEnd('0'));
            }
        }

        return builder.ToString();
    }

    /// <summary>Whitespace outside strings removed when the JSON parses; otherwise runs of whitespace collapsed.</summary>
    private static string OneLineJson(string json)
    {
        // Validate small JSON values without allocating a JsonDocument DOM; large server json/jsonb values are
        // compacted directly over the visible prefix to avoid scanning megabytes on the UI thread.
        if (json.Length <= 16_384 && !IsValidJson(json))
        {
            return CollapseWhitespace(json);
        }

        var builder = new StringBuilder(Math.Min(json.Length, MaxCellChars + 1));
        var inString = false;
        for (var i = 0; i < json.Length && builder.Length <= MaxCellChars; i++)
        {
            var c = json[i];
            if (inString)
            {
                builder.Append(c);
                if (c == '\\' && i + 1 < json.Length)
                {
                    builder.Append(json[++i]);
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
                builder.Append(c);
            }
            else if (!char.IsWhiteSpace(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static bool IsValidJson(string json)
    {
        try
        {
            var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
            var rented = maxBytes > 1024 ? System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes) : null;
            try
            {
                var buffer = rented is not null ? rented.AsSpan() : stackalloc byte[maxBytes];
                var count = Encoding.UTF8.GetBytes(json, buffer);
                var reader = new Utf8JsonReader(buffer[..count]);
                while (reader.Read())
                {
                    // Consume every token to validate the entire JSON payload.
                }

                return true;
            }
            finally
            {
                if (rented is not null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string CollapseWhitespace(string s)
    {
        var builder = new StringBuilder(Math.Min(s.Length, MaxCellChars + 1));
        var lastWasSpace = false;
        for (var i = 0; i < s.Length && builder.Length <= MaxCellChars; i++)
        {
            if (char.IsWhiteSpace(s[i]))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                }

                lastWasSpace = true;
            }
            else
            {
                builder.Append(s[i]);
                lastWasSpace = false;
            }
        }

        return builder.ToString();
    }

    /// <summary>Line feeds as <c>↵</c>, tabs as <c>→</c>, carriage returns dropped; stops once past the cut.</summary>
    private static string OneLine(string s)
    {
        if (s.AsSpan().IndexOfAny('\n', '\t', '\r') < 0)
        {
            return s;
        }

        var builder = new StringBuilder(Math.Min(s.Length, MaxCellChars + 1));
        for (var i = 0; i < s.Length && builder.Length <= MaxCellChars; i++)
        {
            switch (s[i])
            {
                case '\n':
                    builder.Append('↵');
                    break;
                case '\t':
                    builder.Append('→');
                    break;
                case '\r':
                    break;
                default:
                    builder.Append(s[i]);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary><c>\x</c> and lower-case hex, converting only the bytes needed to pass <paramref name="limit"/> characters.</summary>
    private static string Hex(byte[] bytes, int limit)
    {
        var count = limit == int.MaxValue ? bytes.Length : Math.Min(bytes.Length, (limit / 2) + 1);
        return "\\x" + Convert.ToHexStringLower(bytes, 0, count);
    }

    /// <summary>Cuts to <c>max - 1</c> characters and an ellipsis when longer than <paramref name="max"/>, never splitting a surrogate pair.</summary>
    internal static string Cut(string s, int max)
    {
        if (s.Length <= max)
        {
            return s;
        }

        var cut = Math.Max(0, max - 1);
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1]))
        {
            cut--;
        }

        return string.Concat(s.AsSpan(0, cut), Ellipsis);
    }

    private static long UtcTicks(object value) => value switch
    {
        DateTimeOffset dto => dto.UtcTicks,
        DateTime dt => dt.Ticks,
        _ => 0,
    };

    private static int? CompareNumbers(object a, object b)
    {
        if (!TryNumber(a, out var da, out var fa) || !TryNumber(b, out var db, out var fb))
        {
            return null;
        }

        if (da is { } x && db is { } y)
        {
            return x.CompareTo(y);
        }

        var left = da is { } dl ? (double)dl : fa;
        var right = db is { } dr ? (double)dr : fb;
        return (double.IsNaN(left), double.IsNaN(right)) switch
        {
            (true, true) => 0,
            (true, false) => 1,
            (false, true) => -1,
            _ => left.CompareTo(right),
        };
    }

    /// <summary>The value as an exact decimal when it fits, otherwise as a double; false when it is not a number.</summary>
    private static bool TryNumber(object value, out decimal? exact, out double approximate)
    {
        exact = null;
        approximate = 0;
        switch (value)
        {
            case long or int or short or sbyte or byte or ushort or uint or ulong:
                exact = Convert.ToDecimal(value, Invariant);
                return true;
            case decimal m:
                exact = m;
                return true;
            case double d:
                approximate = d;
                return true;
            case float f:
                approximate = f;
                return true;
            case string s when decimal.TryParse(s, NumberStyles.Float, Invariant, out var parsed):
                exact = parsed;
                return true;
            case string s when s.Equals("NaN", StringComparison.OrdinalIgnoreCase):
                approximate = double.NaN;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, Invariant, out var big):
                approximate = big;
                return true;
            default:
                return false;
        }
    }
}
