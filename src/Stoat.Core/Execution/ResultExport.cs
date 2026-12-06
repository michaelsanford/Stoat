using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Stoat.Core.Execution;

/// <summary>A file format results can be saved or copied as.</summary>
public enum ExportFormat
{
    /// <summary>RFC 4180 comma-separated values.</summary>
    Csv,

    /// <summary>A JSON array of objects keyed by column name.</summary>
    Json,

    /// <summary>A GitHub-flavoured Markdown table.</summary>
    Markdown,
}

/// <summary>
/// Writes a result set as CSV, JSON or Markdown. Values keep full fidelity (never the grid's cut display text):
/// timestamps in ISO 8601, JSON as received, bytea as complete <c>\x</c> hex, numbers in the invariant culture. Rows
/// are streamed to the writer one at a time; nothing beyond the current row is buffered.
/// </summary>
public static class ResultExport
{
    /// <summary>Markdown cells longer than this are cut with an ellipsis so the table stays readable.</summary>
    public const int MaxMarkdownCellChars = 1_000;

    /// <summary>The file extension for a format, without the dot: <c>csv</c>, <c>json</c> or <c>md</c>.</summary>
    public static string FileExtension(ExportFormat format) => format switch
    {
        ExportFormat.Csv => "csv",
        ExportFormat.Json => "json",
        ExportFormat.Markdown => "md",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format."),
    };

    /// <summary>Writes the columns and rows to <paramref name="writer"/> in <paramref name="format"/>.</summary>
    /// <remarks>
    /// <para>
    /// CSV follows RFC 4180: a header row of column names, <c>\r\n</c> line endings, and a field quoted (with quotes
    /// doubled) when it holds a comma, a quote, a CR or LF, or starts or ends with a space. NULL is an empty field;
    /// an empty string is written as <c>""</c> so the two stay distinguishable.
    /// </para>
    /// <para>
    /// CSV values are never altered to defend against spreadsheet formula injection (a field starting with
    /// <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, tab or CR). Stoat is a developer's tool and the export must round-trip
    /// the data exactly; prefixing an apostrophe would corrupt negative numbers and real text. Open untrusted exports
    /// in a spreadsheet with care.
    /// </para>
    /// <para>
    /// JSON is an array of objects indented by two spaces. Duplicate column names get suffixes (<c>id</c>,
    /// <c>id_2</c>, <c>id_3</c>). Numbers are JSON numbers (decimals exact; NaN and infinities as strings), booleans
    /// and null are JSON literals, json and jsonb columns are embedded as JSON (as a string when the text is not valid
    /// JSON), and everything else is a string.
    /// </para>
    /// <para>
    /// Markdown is a GitHub table: numeric columns are right-aligned, <c>|</c> is escaped, line breaks become
    /// <c>&lt;br&gt;</c>, NULL is <c>*NULL*</c>, and cells longer than <see cref="MaxMarkdownCellChars"/> are cut.
    /// </para>
    /// </remarks>
    public static void Write(TextWriter writer, ExportFormat format, IReadOnlyList<ResultColumn> columns, IEnumerable<object?[]> rows)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        switch (format)
        {
            case ExportFormat.Csv:
                WriteCsv(writer, columns, rows);
                break;
            case ExportFormat.Json:
                WriteJson(writer, columns, rows);
                break;
            case ExportFormat.Markdown:
                WriteMarkdown(writer, columns, rows);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format.");
        }
    }

    /// <summary>The export as a string, for the clipboard.</summary>
    public static string ToText(ExportFormat format, IReadOnlyList<ResultColumn> columns, IEnumerable<object?[]> rows)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Write(writer, format, columns, rows);
        return writer.ToString();
    }

    private static object? Cell(object?[] row, int index) => index < row.Length ? row[index] : null;

    // CSV

    private static void WriteCsv(TextWriter writer, IReadOnlyList<ResultColumn> columns, IEnumerable<object?[]> rows)
    {
        for (var c = 0; c < columns.Count; c++)
        {
            if (c > 0)
            {
                writer.Write(',');
            }

            WriteCsvField(writer, columns[c].Name);
        }

        writer.Write("\r\n");
        foreach (var row in rows)
        {
            for (var c = 0; c < columns.Count; c++)
            {
                if (c > 0)
                {
                    writer.Write(',');
                }

                if (ResultValueFormatter.ExportText(Cell(row, c), columns[c].Kind) is { } text)
                {
                    WriteCsvField(writer, text);
                }
            }

            writer.Write("\r\n");
        }
    }

    private static void WriteCsvField(TextWriter writer, string text)
    {
        var quote = text.Length == 0
            || text.AsSpan().IndexOfAny(",\"\r\n") >= 0
            || text[0] == ' '
            || text[^1] == ' ';
        if (!quote)
        {
            writer.Write(text);
            return;
        }

        writer.Write('"');
        writer.Write(text.Replace("\"", "\"\"", StringComparison.Ordinal));
        writer.Write('"');
    }

    // JSON

    private static void WriteJson(TextWriter writer, IReadOnlyList<ResultColumn> columns, IEnumerable<object?[]> rows)
    {
        var names = UniqueNames(columns);
        var buffer = new ArrayBufferWriter<byte>(4096);
        using var json = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            IndentSize = 2,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        json.WriteStartArray();
        foreach (var row in rows)
        {
            json.WriteStartObject();
            for (var c = 0; c < columns.Count; c++)
            {
                json.WritePropertyName(names[c]);
                WriteJsonValue(json, Cell(row, c), columns[c].Kind);
            }

            json.WriteEndObject();
            Drain(json, buffer, writer);
        }

        json.WriteEndArray();
        Drain(json, buffer, writer);
        writer.Write('\n');
    }

    /// <summary>Moves what the JSON writer has produced so far to the text writer, so memory stays one row deep.</summary>
    private static void Drain(Utf8JsonWriter json, ArrayBufferWriter<byte> buffer, TextWriter writer)
    {
        json.Flush();
        if (buffer.WrittenCount == 0)
        {
            return;
        }

        writer.Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
        buffer.ResetWrittenCount();
    }

    private static void WriteJsonValue(Utf8JsonWriter json, object? value, ResultValueKind kind)
    {
        switch (value)
        {
            case null:
                json.WriteNullValue();
                return;
            case bool b:
                json.WriteBooleanValue(b);
                return;
            case long or int or short or sbyte or byte or ushort or uint:
                json.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                return;
            case ulong u:
                json.WriteNumberValue(u);
                return;
            case decimal m:
                json.WriteNumberValue(m);
                return;
            case double d when double.IsFinite(d):
                json.WriteNumberValue(d);
                return;
            case float f when float.IsFinite(f):
                json.WriteNumberValue(f);
                return;
            case string s when kind == ResultValueKind.Number && IsJsonNumber(s):
                json.WriteRawValue(s, skipInputValidation: true);
                return;
            case string s when kind == ResultValueKind.Json:
                WriteEmbeddedJson(json, s);
                return;
            default:
                json.WriteStringValue(ResultValueFormatter.ExportText(value, kind));
                return;
        }
    }

    private static void WriteEmbeddedJson(Utf8JsonWriter json, string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            json.WriteStringValue(text);
            return;
        }

        using (document)
        {
            document.RootElement.WriteTo(json);
        }
    }

    /// <summary>The JSON number grammar: <c>-?(0|[1-9]\d*)(\.\d+)?([eE][+-]?\d+)?</c>.</summary>
    internal static bool IsJsonNumber(string s)
    {
        var i = 0;
        if (i < s.Length && s[i] == '-')
        {
            i++;
        }

        if (i >= s.Length || !char.IsAsciiDigit(s[i]))
        {
            return false;
        }

        if (s[i] == '0')
        {
            i++;
        }
        else
        {
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            var digits = i;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }

            if (i == digits)
            {
                return false;
            }
        }

        if (i < s.Length && s[i] is 'e' or 'E')
        {
            i++;
            if (i < s.Length && s[i] is '+' or '-')
            {
                i++;
            }

            var digits = i;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }

            if (i == digits)
            {
                return false;
            }
        }

        return i == s.Length;
    }

    /// <summary>Column names with repeats suffixed <c>_2</c>, <c>_3</c>, …, skipping suffixes already taken.</summary>
    internal static string[] UniqueNames(IReadOnlyList<ResultColumn> columns)
    {
        var taken = new HashSet<string>(columns.Select(c => c.Name), StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var names = new string[columns.Count];
        for (var c = 0; c < columns.Count; c++)
        {
            var name = columns[c].Name;
            if (used.Add(name))
            {
                names[c] = name;
                continue;
            }

            for (var n = 2; ; n++)
            {
                var candidate = string.Create(CultureInfo.InvariantCulture, $"{name}_{n}");
                if (!taken.Contains(candidate) && used.Add(candidate))
                {
                    names[c] = candidate;
                    break;
                }
            }
        }

        return names;
    }

    // Markdown

    private static void WriteMarkdown(TextWriter writer, IReadOnlyList<ResultColumn> columns, IEnumerable<object?[]> rows)
    {
        if (columns.Count == 0)
        {
            return;
        }

        writer.Write('|');
        foreach (var column in columns)
        {
            writer.Write(' ');
            writer.Write(MarkdownCell(column.Name));
            writer.Write(" |");
        }

        writer.Write("\n|");
        foreach (var column in columns)
        {
            writer.Write(column.Kind == ResultValueKind.Number ? " ---: |" : " --- |");
        }

        writer.Write('\n');
        foreach (var row in rows)
        {
            writer.Write('|');
            for (var c = 0; c < columns.Count; c++)
            {
                writer.Write(' ');
                writer.Write(ResultValueFormatter.ExportText(Cell(row, c), columns[c].Kind) is { } text ? MarkdownCell(text) : "*NULL*");
                writer.Write(" |");
            }

            writer.Write('\n');
        }
    }

    private static string MarkdownCell(string text)
    {
        var cut = ResultValueFormatter.Cut(text, MaxMarkdownCellChars);
        if (cut.AsSpan().IndexOfAny("|\r\n") < 0)
        {
            return cut;
        }

        return cut
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", "<br>", StringComparison.Ordinal)
            .Replace("\r", "<br>", StringComparison.Ordinal)
            .Replace("\n", "<br>", StringComparison.Ordinal);
    }
}
