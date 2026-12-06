using System.Text;
using Stoat.Core.Diagnostics;

namespace Stoat.Core.Tests.Diagnostics;

public sealed class GitHubIssueLinkTests
{
    private static string BodyOf(Uri uri) => Uri.UnescapeDataString(uri.AbsoluteUri[(uri.AbsoluteUri.IndexOf("&body=", StringComparison.Ordinal) + 6)..]);

    private static string TitleOf(Uri uri)
    {
        var query = uri.AbsoluteUri;
        var start = query.IndexOf("?title=", StringComparison.Ordinal) + 7;
        return Uri.UnescapeDataString(query[start..query.IndexOf("&body=", StringComparison.Ordinal)]);
    }

    [Fact]
    public void Short_report_is_included_whole_and_encoded()
    {
        var uri = GitHubIssueLink.ForReport("System.InvalidOperationException in A.B", "Line 1 & 2 = #3?\r\nLine 2", "crash-1.txt");

        Assert.StartsWith(GitHubIssueLink.NewIssueUrl + "?title=Crash%3A%20System.InvalidOperationException%20in%20A.B&body=", uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("&2", uri.AbsoluteUri[uri.AbsoluteUri.IndexOf("&body=", StringComparison.Ordinal)..], StringComparison.Ordinal);
        var body = BodyOf(uri);
        Assert.Contains("```text\nLine 1 & 2 = #3?\nLine 2\n```", body, StringComparison.Ordinal);
        Assert.DoesNotContain("attach the full file", body, StringComparison.Ordinal);
        Assert.Equal("Crash: System.InvalidOperationException in A.B", TitleOf(uri));
    }

    [Fact]
    public void Long_report_is_cut_to_fit_with_a_note_and_a_closed_fence()
    {
        var report = new StringBuilder();
        for (var i = 0; i < 2000; i++)
        {
            report.Append("  at Stoat.Some.Method").Append(i).Append("() in File.cs:line ").Append(i).Append('\n');
        }

        var uri = GitHubIssueLink.ForReport("X", report.ToString(), "crash-20261205-140000.txt");

        Assert.True(uri.AbsoluteUri.Length <= GitHubIssueLink.DefaultMaxLength, $"Length {uri.AbsoluteUri.Length}");
        Assert.True(uri.AbsoluteUri.Length > GitHubIssueLink.DefaultMaxLength - 300, "Should use most of the budget.");
        var body = BodyOf(uri);
        Assert.Contains("Please attach the full file, crash-20261205-140000.txt", body, StringComparison.Ordinal);
        Assert.Contains("\n```\n", body, StringComparison.Ordinal);
        Assert.Contains("Method0()", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Method1999()", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Multibyte_text_counts_its_encoded_length_and_is_never_split()
    {
        var report = string.Concat(Enumerable.Repeat("\U0001F600é", 3000));

        var uri = GitHubIssueLink.ForReport("X", report, "crash.txt", maxLength: 2000);

        Assert.True(uri.AbsoluteUri.Length <= 2000);
        var body = BodyOf(uri);
        Assert.DoesNotContain('�', body);
    }

    [Fact]
    public void Long_title_is_capped()
    {
        var uri = GitHubIssueLink.ForReport(new string('x', 1000), "r", "crash.txt");

        Assert.Equal(200, TitleOf(uri).Length);
    }

    [Theory]
    [InlineData(@"C:\secret\folder\crash-1.txt", "crash-1.txt", @"C:\secret")]
    [InlineData("/home/secret/folder/crash-2.txt", "crash-2.txt", "/home/secret")]
    public void Embedded_backticks_expand_fence_and_paths_strip_to_filename(string path, string expectedName, string forbiddenPrefix)
    {
        var report = "line\n```\nbreakout attempt\n" + new string('x', 8000);
        var uri = GitHubIssueLink.ForReport("Summary", report, path);
        var body = BodyOf(uri);

        Assert.True(uri.AbsoluteUri.Length <= GitHubIssueLink.DefaultMaxLength);
        Assert.Contains("````text\n", body, StringComparison.Ordinal);
        Assert.Contains(expectedName, body, StringComparison.Ordinal);
        Assert.DoesNotContain(forbiddenPrefix, body, StringComparison.Ordinal);
    }
}
