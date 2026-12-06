using System.Text;

namespace Stoat.Core.Diagnostics;

/// <summary>
/// A prefilled "new issue" link for a crash report. Opening it only shows the form: the user reviews and submits it
/// themselves. Browsers and GitHub refuse very long URLs, so the report is cut to keep the link under a limit, with a
/// note asking for the full file as an attachment.
/// </summary>
public static class GitHubIssueLink
{
    /// <summary>The repository's new-issue page.</summary>
    public const string NewIssueUrl = "https://github.com/michaelsanford/Stoat/issues/new";

    /// <summary>Default cap on the whole URL, in characters.</summary>
    public const int DefaultMaxLength = 7500;

    private const int MaxTitleLength = 200;
    private static readonly char[] PathSeparators = ['/', '\\'];

    /// <summary>Builds the link for a report.</summary>
    /// <param name="summary">The report's one-line summary; the title becomes "Crash: summary".</param>
    /// <param name="reportText">The report as written to disk.</param>
    /// <param name="fileName">The report's file name, named in the truncation note.</param>
    /// <param name="maxLength">Cap on the URL length.</param>
    public static Uri ForReport(string summary, string reportText, string fileName, int maxLength = DefaultMaxLength)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(reportText);
        ArgumentNullException.ThrowIfNull(fileName);
        var title = "Crash: " + summary;
        if (title.Length > MaxTitleLength)
        {
            title = Cut(title, MaxTitleLength - 3) + "...";
        }

        var prefix = $"{NewIssueUrl}?title={Uri.EscapeDataString(title)}&body=";
        var budget = maxLength - prefix.Length;
        if (budget <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), "Too short for the title.");
        }

        var report = reportText.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        var fence = FenceFor(report);
        var full = Body(report, fence, null);
        var encoded = Uri.EscapeDataString(full);
        if (encoded.Length <= budget)
        {
            return new Uri(prefix + encoded);
        }

        var lastSeparator = fileName.LastIndexOfAny(PathSeparators);
        var safeName = lastSeparator >= 0 ? fileName[(lastSeparator + 1)..] : fileName;
        var note = string.IsNullOrEmpty(safeName)
            ? "[Report cut to fit the link. Please attach the full file from the crash reports folder.]"
            : $"[Report cut to fit the link. Please attach the full file, {safeName}, from the crash reports folder.]";
        if (Uri.EscapeDataString(Body(string.Empty, fence, note)).Length > budget)
        {
            note = "[Report cut to fit the link.]";
            if (Uri.EscapeDataString(Body(string.Empty, fence, note)).Length > budget)
            {
                throw new ArgumentOutOfRangeException(nameof(maxLength), "Too short for the issue template.");
            }
        }

        // Largest prefix of the report whose encoded body fits.
        int low = 0, high = report.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Uri.EscapeDataString(Body(Cut(report, mid), fence, note)).Length <= budget)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        var kept = Cut(report, low);
        var lastLine = kept.LastIndexOf('\n');
        if (lastLine > 0 && kept.Length - lastLine < 200)
        {
            kept = kept[..lastLine];
        }

        return new Uri(prefix + Uri.EscapeDataString(Body(kept, fence, note)));
    }

    private static string FenceFor(string report)
    {
        var longest = 0;
        var current = 0;
        foreach (var ch in report)
        {
            if (ch == '`')
            {
                current++;
                if (current > longest)
                {
                    longest = current;
                }
            }
            else
            {
                current = 0;
            }
        }

        return longest < 3 ? "```" : new string('`', longest + 1);
    }

    private static string Body(string report, string fence, string? note)
    {
        var body = new StringBuilder()
            .Append("Stoat closed unexpectedly. The crash report below was saved on my computer; I have reviewed it.\n\n")
            .Append("**What I was doing:**\n\n\n\n")
            .Append(fence).Append("text\n").Append(report).Append('\n').Append(fence).Append('\n');
        if (note is not null)
        {
            body.Append('\n').Append(note).Append('\n');
        }

        return body.ToString();
    }

    /// <summary>The first <paramref name="length"/> characters, never splitting a surrogate pair.</summary>
    private static string Cut(string text, int length)
    {
        if (length >= text.Length)
        {
            return text;
        }

        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }
}
