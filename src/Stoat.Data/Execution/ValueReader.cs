using System.Globalization;
using Npgsql.PostgresTypes;
using Stoat.Core.Execution;

namespace Stoat.Data.Execution;

/// <summary>
/// Turns result values into the CLR values <see cref="ResultValueKind"/> describes. The executor asks the server for
/// every column in PostgreSQL's text format (<c>AllResultTypesAreUnknown</c>), so this parses text: one column of a
/// type Npgsql cannot read can never fail the query, arrays, json, timetz and intervals with months arrive exactly as
/// PostgreSQL prints them, and a numeric too large for <see cref="decimal"/> keeps its exact text. Any value that does
/// not parse (infinity, BC dates, years past 9999, <c>24:00:00</c>, a non-default DateStyle or IntervalStyle) is kept
/// as its text rather than failing. Pure, so every rule is unit tested.
/// </summary>
internal static class ValueReader
{
    private static readonly object BoxedTrue = true;
    private static readonly object BoxedFalse = false;

    internal enum ColumnParser
    {
        Text,
        Int64,
        Numeric,
        Float64,
        Boolean,
        Uuid,
        TimestampTz,
        Timestamp,
        Date,
        Time,
        Interval,
        Bytea,
    }

    private static readonly string[] TimestampFormats =
    [
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.FFFFFF",
    ];

    private static readonly string[] TimestampTzFormats =
    [
        "yyyy-MM-dd HH:mm:sszz",
        "yyyy-MM-dd HH:mm:ss.FFFFFFzz",
        "yyyy-MM-dd HH:mm:sszzz",
        "yyyy-MM-dd HH:mm:ss.FFFFFFzzz",
    ];

    private static readonly string[] TimeFormats = ["HH:mm:ss", "HH:mm:ss.FFFFFF"];

    /// <summary>The value kind for a column's type, as Npgsql resolved it (domains already reduced to their base).</summary>
    public static ResultValueKind KindOf(PostgresType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type is PostgresArrayType
            ? ResultValueKind.Array
            : type.Namespace == "pg_catalog" ? KindOf(type.InternalName) : ResultValueKind.Text;
    }

    /// <summary>The value kind for a <c>pg_catalog</c> type by internal name (<c>int4</c>, <c>_int4</c>, <c>timestamptz</c>).</summary>
    public static ResultValueKind KindOf(string internalName) => internalName switch
    {
        ['_', ..] => ResultValueKind.Array,
        "int2" or "int4" or "int8" or "oid" or "numeric" or "float4" or "float8" => ResultValueKind.Number,
        "bool" => ResultValueKind.Boolean,
        "timestamp" or "timestamptz" => ResultValueKind.Timestamp,
        "date" => ResultValueKind.Date,
        "time" or "timetz" => ResultValueKind.Time,
        "interval" => ResultValueKind.Interval,
        "uuid" => ResultValueKind.Uuid,
        "json" or "jsonb" => ResultValueKind.Json,
        "bytea" => ResultValueKind.Binary,
        _ => ResultValueKind.Text,
    };

    public static ColumnParser ParserOf(string internalName) => internalName switch
    {
        "int2" or "int4" or "int8" or "oid" => ColumnParser.Int64,
        "numeric" => ColumnParser.Numeric,
        "float4" or "float8" => ColumnParser.Float64,
        "bool" => ColumnParser.Boolean,
        "uuid" => ColumnParser.Uuid,
        "timestamptz" => ColumnParser.TimestampTz,
        "timestamp" => ColumnParser.Timestamp,
        "date" => ColumnParser.Date,
        "time" => ColumnParser.Time,
        "interval" => ColumnParser.Interval,
        "bytea" => ColumnParser.Bytea,
        _ => ColumnParser.Text,
    };

    /// <summary>
    /// Parses one non-null value in PostgreSQL text format. <paramref name="internalName"/> is the type's internal name;
    /// pass an empty string for anything not in <c>pg_catalog</c> (returned as text).
    /// </summary>
    public static object Parse(string internalName, string text)
    {
        ArgumentNullException.ThrowIfNull(internalName);
        ArgumentNullException.ThrowIfNull(text);
        return Parse(ParserOf(internalName), text);
    }

    public static object Parse(ColumnParser parser, string text) => parser switch
    {
        ColumnParser.Int64 =>
            long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l : text,
        ColumnParser.Numeric => ParseNumeric(text),
        ColumnParser.Float64 =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : text,
        ColumnParser.Boolean => text switch
        {
            "t" or "true" => BoxedTrue,
            "f" or "false" => BoxedFalse,
            _ => text,
        },
        ColumnParser.Uuid => Guid.TryParse(text, out var g) ? g : text,
        ColumnParser.TimestampTz =>
            DateTimeOffset.TryParseExact(text, TimestampTzFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
                ? dto.ToUniversalTime()
                : text,
        ColumnParser.Timestamp =>
            DateTime.TryParseExact(text, TimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : text,
        ColumnParser.Date => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : text,
        // TimeOnly reads PostgreSQL's 24:00:00 (end of day) as midnight; keep it as text.
        ColumnParser.Time when text.StartsWith("24:", StringComparison.Ordinal) => text,
        ColumnParser.Time => TimeOnly.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : text,
        ColumnParser.Interval => TryParseInterval(text, out var span) ? span : text,
        ColumnParser.Bytea => ParseBytea(text) is { } bytes ? bytes : text,
        _ => text,
    };

    /// <summary>
    /// A numeric as <see cref="decimal"/> when that is exact (the decimal prints back to the same text, so scale and
    /// trailing zeros survive); otherwise the text, e.g. for more than 28 significant digits, NaN or Infinity.
    /// </summary>
    public static object ParseNumeric(string text)
    {
        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            return text;
        }

        Span<char> formatted = stackalloc char[64];
        return value.TryFormat(formatted, out var written, default, CultureInfo.InvariantCulture)
            && formatted[..written].SequenceEqual(text)
            ? value
            : text;
    }

    /// <summary>
    /// Parses an interval in the default <c>postgres</c> IntervalStyle (<c>3 days 04:05:06.5</c>, <c>-1 days +02:00:00</c>,
    /// <c>00:00:01</c>). False when it has years or months (no fixed length), uses another style, or overflows.
    /// </summary>
    public static bool TryParseInterval(string text, out TimeSpan value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        long ticks = 0;
        var i = 0;
        try
        {
            while (i < parts.Length)
            {
                var part = parts[i];
                if (part.Contains(':', StringComparison.Ordinal))
                {
                    if (i != parts.Length - 1 || !TryParseClock(part, out var clock))
                    {
                        return false;
                    }

                    ticks = checked(ticks + clock);
                    i++;
                    continue;
                }

                if (i + 1 >= parts.Length || !long.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var amount))
                {
                    return false;
                }

                switch (parts[i + 1])
                {
                    case "day" or "days":
                        ticks = checked(ticks + (amount * TimeSpan.TicksPerDay));
                        break;
                    default:
                        // year(s), mon(s) or anything else: not a fixed length, or not the postgres style.
                        return false;
                }

                i += 2;
            }
        }
        catch (OverflowException)
        {
            return false;
        }

        value = new TimeSpan(ticks);
        return true;
    }

    /// <summary>Decodes bytea in hex (<c>\x0a0b</c>, the default) or escape format; null if neither.</summary>
    public static byte[]? ParseBytea(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.StartsWith("\\x", StringComparison.Ordinal))
        {
            var hex = text.AsSpan(2);
            if (hex.Length % 2 != 0)
            {
                return null;
            }

            try
            {
                return Convert.FromHexString(hex);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        var bytes = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\\')
            {
                if (c > 0x7f)
                {
                    return null;
                }

                bytes.Add((byte)c);
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '\\')
            {
                bytes.Add((byte)'\\');
                i++;
                continue;
            }

            if (i + 3 < text.Length && text[i + 1] is >= '0' and <= '3' && IsOctal(text[i + 2]) && IsOctal(text[i + 3]))
            {
                bytes.Add((byte)(((text[i + 1] - '0') << 6) | ((text[i + 2] - '0') << 3) | (text[i + 3] - '0')));
                i += 3;
                continue;
            }

            return null;
        }

        return [.. bytes];
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    // [+|-]H+:MM:SS[.ffffff], hours unbounded.
    private static bool TryParseClock(string text, out long ticks)
    {
        ticks = 0;
        var negative = text.StartsWith('-');
        var body = text.Length > 0 && text[0] is '+' or '-' ? text[1..] : text;
        var fields = body.Split(':');
        if (fields.Length != 3
            || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 59)
        {
            return false;
        }

        var secondParts = fields[2].Split('.');
        if (secondParts.Length > 2
            || !int.TryParse(secondParts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > 59)
        {
            return false;
        }

        long fractionTicks = 0;
        if (secondParts.Length == 2)
        {
            var fraction = secondParts[1];
            if (fraction.Length is 0 or > 7 || !long.TryParse(fraction, NumberStyles.None, CultureInfo.InvariantCulture, out var f))
            {
                return false;
            }

            fractionTicks = f * (long)Math.Pow(10, 7 - fraction.Length);
        }

        ticks = checked((hours * TimeSpan.TicksPerHour) + (minutes * TimeSpan.TicksPerMinute) + (seconds * TimeSpan.TicksPerSecond) + fractionTicks);
        if (negative)
        {
            ticks = -ticks;
        }

        return true;
    }
}
