using Stoat.Core.Aws;

namespace Stoat.Core.Tests.Aws;

public sealed class AwsIniReaderTests
{
    private static IniSection Single(IniDocument doc) => Assert.Single(doc.Sections);

    private static string Value(IniSection section, string key) => section.Properties[key].Value;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Empty_or_missing_text_yields_empty_document(string? text)
    {
        var doc = AwsIniReader.Read(text);

        Assert.Empty(doc.Sections);
        Assert.Empty(doc.Issues);
    }

    [Fact]
    public void Reads_sections_and_properties_in_order()
    {
        var doc = AwsIniReader.Read("""
            [default]
            region = us-east-1

            [profile dev]
            region = ca-central-1
            output = json
            """);

        Assert.Equal(["default", "profile dev"], doc.Sections.Select(s => s.Header));
        Assert.Equal("us-east-1", Value(doc.Sections[0], "region"));
        Assert.Equal("ca-central-1", Value(doc.Sections[1], "region"));
        Assert.Equal("json", Value(doc.Sections[1], "output"));
        Assert.Empty(doc.Issues);
    }

    [Fact]
    public void Header_whitespace_inside_brackets_is_trimmed()
    {
        var doc = AwsIniReader.Read("  [  profile dev  ]  \nregion=x");

        Assert.Equal("profile dev", Single(doc).Header);
    }

    [Fact]
    public void Whitespace_around_equals_is_optional_and_trimmed()
    {
        var section = Single(AwsIniReader.Read("[default]\na=1\nb = 2\nc\t=\t3   \nd =\n"));

        Assert.Equal("1", Value(section, "a"));
        Assert.Equal("2", Value(section, "b"));
        Assert.Equal("3", Value(section, "c"));
        Assert.Equal(string.Empty, Value(section, "d"));
    }

    [Fact]
    public void Value_keeps_everything_after_the_first_equals()
    {
        var section = Single(AwsIniReader.Read("[default]\ncredential_process = tool --arg=a=b"));

        Assert.Equal("tool --arg=a=b", Value(section, "credential_process"));
    }

    [Fact]
    public void Keys_are_case_insensitive_and_lower_cased()
    {
        var section = Single(AwsIniReader.Read("[default]\nRegion = a\nREGION = b"));

        Assert.Equal("b", Value(section, "region"));
        Assert.Single(section.Properties);
    }

    [Fact]
    public void Section_names_are_case_sensitive()
    {
        var doc = AwsIniReader.Read("[profile Dev]\nregion = a\n[profile dev]\nregion = b");

        Assert.Equal(2, doc.Sections.Count);
    }

    [Theory]
    [InlineData("# full line comment")]
    [InlineData("; full line comment")]
    [InlineData("   # indented comment")]
    [InlineData("\t; tab comment")]
    public void Full_line_comments_are_ignored(string comment)
    {
        var doc = AwsIniReader.Read($"[default]\n{comment}\nregion = a\n{comment}");

        Assert.Equal("a", Value(Single(doc), "region"));
        Assert.Single(Single(doc).Properties);
        Assert.Empty(doc.Issues);
    }

    [Theory]
    [InlineData("region = us-west-2 # comment", "us-west-2")]
    [InlineData("region = us-west-2 ; comment", "us-west-2")]
    [InlineData("region = us-west-2\t# comment", "us-west-2")]
    [InlineData("region = us-west-2#not-a-comment", "us-west-2#not-a-comment")]
    [InlineData("region = us-west-2;not-a-comment", "us-west-2;not-a-comment")]
    [InlineData("region = # only a comment", "")]
    public void Inline_comments_need_preceding_whitespace(string line, string expected)
    {
        var section = Single(AwsIniReader.Read($"[default]\n{line}"));

        Assert.Equal(expected, Value(section, "region"));
    }

    [Fact]
    public void Comment_after_section_header_is_allowed()
    {
        var doc = AwsIniReader.Read("[default] # main\n[profile b];x\nregion = a");

        Assert.Equal(["default", "profile b"], doc.Sections.Select(s => s.Header));
        Assert.Empty(doc.Issues);
    }

    [Fact]
    public void Nested_sub_properties_are_skipped()
    {
        var section = Single(AwsIniReader.Read("""
            [default]
            region = us-east-1
            s3 =
              max_concurrent_requests = 10
              max_queue_size = 1000
            output = json
            """));

        Assert.Equal("us-east-1", Value(section, "region"));
        Assert.Equal(string.Empty, Value(section, "s3"));
        Assert.Equal("json", Value(section, "output"));
        Assert.False(section.Properties.ContainsKey("max_concurrent_requests"));
        Assert.False(section.Properties.ContainsKey("max_queue_size"));
    }

    [Fact]
    public void Continuation_lines_do_not_change_the_value()
    {
        var doc = AwsIniReader.Read("[default]\nregion = a\n    continued text\n\tmore\nb = 2");

        Assert.Equal("a", Value(Single(doc), "region"));
        Assert.Equal("2", Value(Single(doc), "b"));
        Assert.Empty(doc.Issues);
    }

    [Fact]
    public void Sub_property_block_ends_at_next_section()
    {
        var doc = AwsIniReader.Read("[default]\ns3 =\n  x = 1\n[profile b]\n  region = c");

        Assert.Equal("c", Value(doc.Sections[1], "region"));
    }

    [Fact]
    public void Duplicate_sections_merge_with_later_keys_winning()
    {
        var doc = AwsIniReader.Read("""
            [profile a]
            region = one
            output = json
            [profile b]
            region = b
            [profile a]
            region = two
            """);

        Assert.Equal(["profile a", "profile b"], doc.Sections.Select(s => s.Header));
        var a = doc.Sections[0];
        Assert.Equal("two", Value(a, "region"));
        Assert.Equal("json", Value(a, "output"));
        Assert.Equal(1, a.Line);
        Assert.Equal(7, a.Properties["region"].Line);
    }

    [Fact]
    public void Bom_and_crlf_are_tolerated()
    {
        var doc = AwsIniReader.Read("﻿[default]\r\nregion = us-east-1\r\n\r\n[profile x]\r\noutput = text\r\n");

        Assert.Equal(["default", "profile x"], doc.Sections.Select(s => s.Header));
        Assert.Equal("us-east-1", Value(doc.Sections[0], "region"));
        Assert.Equal("text", Value(doc.Sections[1], "output"));
        Assert.Equal(5, doc.Sections[1].Properties["output"].Line);
        Assert.Empty(doc.Issues);
    }

    [Fact]
    public void Line_numbers_are_one_based_and_count_comments_and_blanks()
    {
        var doc = AwsIniReader.Read("# top\n\n[default]\n; c\nregion = a\n");

        Assert.Equal(3, Single(doc).Line);
        Assert.Equal(5, Single(doc).Properties["region"].Line);
    }

    [Fact]
    public void Malformed_lines_are_reported_with_line_numbers_and_skipped()
    {
        var doc = AwsIniReader.Read("""
            [default]
            region = a
            this line is junk
            = no key
            [unterminated
            output = json
            [profile ok]
            output = text
            """);

        Assert.Equal(
            [3, 4, 5],
            doc.Issues.Select(i => i.Line));
        Assert.Equal("a", Value(doc.Sections[0], "region"));
        Assert.False(doc.Sections[0].Properties.ContainsKey("output"));
        Assert.Equal("text", Value(doc.Sections[1], "output"));
    }

    [Fact]
    public void Issues_never_echo_line_text()
    {
        var doc = AwsIniReader.Read("[default]\nSECRETJUNK\n[SECRETHEADER x] SECRETTAIL");

        Assert.Equal(2, doc.Issues.Count);
        Assert.All(doc.Issues, i => Assert.DoesNotContain("SECRET", i.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void Text_after_section_header_invalidates_the_section()
    {
        var doc = AwsIniReader.Read("[default] junk\nregion = a");

        Assert.Empty(doc.Sections);
        var issue = Assert.Single(doc.Issues);
        Assert.Equal(1, issue.Line);
    }

    [Fact]
    public void Empty_section_header_is_reported()
    {
        var doc = AwsIniReader.Read("[ ]\nregion = a");

        Assert.Empty(doc.Sections);
        Assert.Equal(1, Assert.Single(doc.Issues).Line);
    }

    [Fact]
    public void Properties_before_any_section_are_reported_once()
    {
        var doc = AwsIniReader.Read("region = a\noutput = b\n[default]\nregion = c");

        Assert.Equal(1, Assert.Single(doc.Issues).Line);
        Assert.Equal("c", Value(Single(doc), "region"));
    }

    [Fact]
    public void Redacted_keys_never_store_their_value()
    {
        var redact = new HashSet<string>(StringComparer.Ordinal) { "aws_secret_access_key", "empty_secret" };
        var section = Single(AwsIniReader.Read(
            "[default]\nAWS_Secret_Access_Key = hunter2 # c\nempty_secret =\nregion = a",
            redact));

        Assert.Equal(AwsIniReader.RedactedValue, Value(section, "aws_secret_access_key"));
        Assert.Equal(string.Empty, Value(section, "empty_secret"));
        Assert.Equal("a", Value(section, "region"));
    }

    [Fact]
    public void Indented_properties_in_a_section_are_all_read()
    {
        var section = Single(AwsIniReader.Read("""
            [profile dev]
              region = us-east-1
              sso_session = my-sso
              sso_account_id = 123456789012
              s3 =
                max_concurrent_requests = 10
              output = json
            """));

        Assert.Equal("us-east-1", Value(section, "region"));
        Assert.Equal("my-sso", Value(section, "sso_session"));
        Assert.Equal("123456789012", Value(section, "sso_account_id"));
        Assert.Equal("json", Value(section, "output"));
        Assert.False(section.Properties.ContainsKey("max_concurrent_requests"));
    }
}
