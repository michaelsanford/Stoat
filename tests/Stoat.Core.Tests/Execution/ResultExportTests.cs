using System.Text.Json;
using Stoat.Core.Execution;

namespace Stoat.Core.Tests.Execution;

public sealed class ResultExportTests
{
    private static readonly ResultColumn Id = new("id", "bigint", ResultValueKind.Number);
    private static readonly ResultColumn Name = new("name", "text", ResultValueKind.Text);
    private static readonly ResultColumn Total = new("total", "numeric(12,2)", ResultValueKind.Number);
    private static readonly ResultColumn Placed = new("placed_at", "timestamp with time zone", ResultValueKind.Timestamp);
    private static readonly ResultColumn Doc = new("doc", "jsonb", ResultValueKind.Json);
    private static readonly ResultColumn Blob = new("blob", "bytea", ResultValueKind.Binary);

    private static readonly DateTimeOffset PlacedAt = new DateTimeOffset(2026, 11, 26, 2, 17, 1, TimeSpan.Zero).AddTicks(4_820_000);

    [Theory]
    [InlineData(ExportFormat.Csv, "csv")]
    [InlineData(ExportFormat.Json, "json")]
    [InlineData(ExportFormat.Markdown, "md")]
    public void File_extensions(ExportFormat format, string extension) =>
        Assert.Equal(extension, ResultExport.FileExtension(format));

    [Fact]
    public void Csv_header_rows_and_crlf()
    {
        var text = ResultExport.ToText(ExportFormat.Csv, [Id, Name], [[1L, "acme-one"], [2L, "acme-two"]]);
        Assert.Equal("id,name\r\n1,acme-one\r\n2,acme-two\r\n", text);
    }

    [Fact]
    public void Csv_quotes_only_where_needed()
    {
        object?[][] rows =
        [
            ["a,b"],
            ["say \"hi\""],
            ["line\nbreak"],
            ["cr\rhere"],
            [" lead"],
            ["trail "],
            ["plain"],
            [""],
            [null],
        ];
        var text = ResultExport.ToText(ExportFormat.Csv, [Name], rows);
        Assert.Equal(
            "name\r\n\"a,b\"\r\n\"say \"\"hi\"\"\"\r\n\"line\nbreak\"\r\n\"cr\rhere\"\r\n\" lead\"\r\n\"trail \"\r\nplain\r\n\"\"\r\n\r\n",
            text);
    }

    [Fact]
    public void Csv_quotes_header_names()
    {
        var text = ResultExport.ToText(ExportFormat.Csv, [new ResultColumn("a,b", "text", ResultValueKind.Text)], []);
        Assert.Equal("\"a,b\"\r\n", text);
    }

    [Fact]
    public void Csv_keeps_full_fidelity()
    {
        var longText = new string('x', 2_000);
        var text = ResultExport.ToText(
            ExportFormat.Csv,
            [Total, Placed, Doc, Blob, Name],
            [[261.70m, PlacedAt, "{\"a\": 1}", new byte[] { 0xCA, 0xFE }, longText]]);
        Assert.Equal(
            "total,placed_at,doc,blob,name\r\n261.70,2026-11-26T02:17:01.4820000+00:00,\"{\"\"a\"\": 1}\",\\xcafe," + longText + "\r\n",
            text);
    }

    [Fact]
    public void Csv_does_not_alter_formula_like_text()
    {
        var text = ResultExport.ToText(ExportFormat.Csv, [Name], [["=1+1"], ["-5"], ["@acme"]]);
        Assert.Equal("name\r\n=1+1\r\n-5\r\n@acme\r\n", text);
    }

    [Fact]
    public void Csv_short_rows_write_empty_fields()
    {
        var text = ResultExport.ToText(ExportFormat.Csv, [Id, Name], [[1L]]);
        Assert.Equal("id,name\r\n1,\r\n", text);
    }

    [Fact]
    public void Json_types_values()
    {
        var columns = new[]
        {
            Id, Name, Total,
            new ResultColumn("ratio", "double precision", ResultValueKind.Number),
            new ResultColumn("active", "boolean", ResultValueKind.Boolean),
            Placed, Doc,
            new ResultColumn("ref", "uuid", ResultValueKind.Uuid),
            Blob,
            new ResultColumn("big", "numeric", ResultValueKind.Number),
        };
        object?[] row =
        [
            7L, "acme", 261.70m, 0.25, true, PlacedAt, "{\"k\": [1, 2]}", Guid.Parse("8f14e45f-ceea-4e7a-9a3b-1c2d3e4f5a6b"),
            new byte[] { 1 }, "123456789012345678901234567890.5",
        ];
        var text = ResultExport.ToText(ExportFormat.Json, columns, [row]);

        using var parsed = JsonDocument.Parse(text);
        var obj = parsed.RootElement[0];
        Assert.Equal(JsonValueKind.Number, obj.GetProperty("id").ValueKind);
        Assert.Equal(7, obj.GetProperty("id").GetInt64());
        Assert.Equal("acme", obj.GetProperty("name").GetString());
        Assert.Equal("261.70", obj.GetProperty("total").GetRawText());
        Assert.Equal(0.25, obj.GetProperty("ratio").GetDouble());
        Assert.True(obj.GetProperty("active").GetBoolean());
        Assert.Equal("2026-11-26T02:17:01.4820000+00:00", obj.GetProperty("placed_at").GetString());
        Assert.Equal(JsonValueKind.Object, obj.GetProperty("doc").ValueKind);
        Assert.Equal(2, obj.GetProperty("doc").GetProperty("k")[1].GetInt32());
        Assert.Equal("8f14e45f-ceea-4e7a-9a3b-1c2d3e4f5a6b", obj.GetProperty("ref").GetString());
        Assert.Equal("\\x01", obj.GetProperty("blob").GetString());
        Assert.Equal("123456789012345678901234567890.5", obj.GetProperty("big").GetRawText());
    }

    [Fact]
    public void Json_is_indented_by_two_spaces()
    {
        var text = ResultExport.ToText(ExportFormat.Json, [Id, Name], [[1L, null]]);
        Assert.Equal("[\n  {\n    \"id\": 1,\n    \"name\": null\n  }\n]\n", text);
    }

    [Fact]
    public void Json_with_no_rows_is_an_empty_array()
    {
        Assert.Equal("[]\n", ResultExport.ToText(ExportFormat.Json, [Id], []));
    }

    [Fact]
    public void Json_suffixes_duplicate_names()
    {
        var columns = new[] { Id, Id, new ResultColumn("id_2", "bigint", ResultValueKind.Number), Id };
        var text = ResultExport.ToText(ExportFormat.Json, columns, [[1L, 2L, 3L, 4L]]);
        using var parsed = JsonDocument.Parse(text);
        var names = parsed.RootElement[0].EnumerateObject().Select(p => (p.Name, p.Value.GetInt64())).ToList();
        Assert.Equal([("id", 1L), ("id_3", 2L), ("id_2", 3L), ("id_4", 4L)], names);
    }

    [Fact]
    public void Json_invalid_json_column_is_a_string()
    {
        var text = ResultExport.ToText(ExportFormat.Json, [Doc], [["{oops"]]);
        using var parsed = JsonDocument.Parse(text);
        Assert.Equal("{oops", parsed.RootElement[0].GetProperty("doc").GetString());
    }

    [Fact]
    public void Json_non_finite_numbers_are_strings()
    {
        var ratio = new ResultColumn("ratio", "double precision", ResultValueKind.Number);
        var text = ResultExport.ToText(ExportFormat.Json, [ratio], [[double.NaN], [double.PositiveInfinity], [double.NegativeInfinity], ["NaN"]]);
        using var parsed = JsonDocument.Parse(text);
        Assert.Equal(["NaN", "Infinity", "-Infinity", "NaN"], parsed.RootElement.EnumerateArray().Select(e => e.GetProperty("ratio").GetString()));
    }

    [Fact]
    public void Json_keeps_non_ascii_text_readable()
    {
        var text = ResultExport.ToText(ExportFormat.Json, [Name], [["Montréal \"quoted\""]]);
        Assert.Contains("\"Montréal \\\"quoted\\\"\"", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("-12.50", true)]
    [InlineData("1e10", true)]
    [InlineData("1.5E-3", true)]
    [InlineData("", false)]
    [InlineData("-", false)]
    [InlineData("01", false)]
    [InlineData("1.", false)]
    [InlineData(".5", false)]
    [InlineData("NaN", false)]
    [InlineData("1e", false)]
    public void Json_number_grammar(string text, bool expected) => Assert.Equal(expected, ResultExport.IsJsonNumber(text));

    [Fact]
    public void Markdown_table_with_right_aligned_numbers()
    {
        var text = ResultExport.ToText(ExportFormat.Markdown, [Id, Name], [[1L, "acme"], [2L, null]]);
        Assert.Equal("| id | name |\n| ---: | --- |\n| 1 | acme |\n| 2 | *NULL* |\n", text);
    }

    [Fact]
    public void Markdown_escapes_pipes_and_line_breaks()
    {
        var text = ResultExport.ToText(ExportFormat.Markdown, [new ResultColumn("a|b", "text", ResultValueKind.Text)], [["x|y\r\nz\nw"]]);
        Assert.Equal("| a\\|b |\n| --- |\n| x\\|y<br>z<br>w |\n", text);

        var escapedPipe = ResultExport.ToText(ExportFormat.Markdown, [Name], [["foo\\|bar"]]);
        Assert.Equal("| name |\n| --- |\n| foo\\\\\\|bar |\n", escapedPipe);
    }

    [Fact]
    public void Markdown_cuts_very_long_cells()
    {
        var text = ResultExport.ToText(ExportFormat.Markdown, [Name], [[new string('x', 5_000)]]);
        var cell = text.Split('\n')[2];
        Assert.Equal("| " + new string('x', ResultExport.MaxMarkdownCellChars - 1) + "… |", cell);
    }

    [Fact]
    public void Markdown_without_columns_is_empty()
    {
        Assert.Equal("", ResultExport.ToText(ExportFormat.Markdown, [], [[]]));
    }

    [Fact]
    public void Write_streams_rows_lazily()
    {
        var produced = 0;
        IEnumerable<object?[]> Rows()
        {
            for (var i = 0; i < 3; i++)
            {
                produced++;
                yield return [(long)i];
            }
        }

        using var writer = new StringWriter();
        ResultExport.Write(writer, ExportFormat.Json, [Id], Rows());
        Assert.Equal(3, produced);
        using var parsed = JsonDocument.Parse(writer.ToString());
        Assert.Equal(3, parsed.RootElement.GetArrayLength());
    }

    [Fact]
    public void Large_json_export_round_trips()
    {
        var rows = Enumerable.Range(0, 5_000).Select(i => new object?[] { (long)i, $"row {i}" });
        var text = ResultExport.ToText(ExportFormat.Json, [Id, Name], rows);
        using var parsed = JsonDocument.Parse(text);
        Assert.Equal(5_000, parsed.RootElement.GetArrayLength());
        Assert.Equal("row 4999", parsed.RootElement[4_999].GetProperty("name").GetString());
    }
}
