using System.Globalization;
using Stoat.Core.Execution;

namespace Stoat.App.ViewModels;

/// <summary>
/// What screen readers hear about a run, once per state change: started, slow, cancelling, retrying, then the outcome.
/// The toolbar telemetry keeps ticking on screen; these never carry a running clock.
/// </summary>
internal static class RunAnnouncements
{
    public const string Cancelling = "Cancelling";

    public const string HeldForConfirmation = "Stopped: the server reported a write, so nothing was kept. Confirm to run it.";

    private static readonly CultureInfo Canada = CultureInfo.GetCultureInfo("en-CA");

    /// <summary>"Running on orders-prod", or "Running EXPLAIN ANALYZE on orders-prod".</summary>
    public static string Started(string connection, QueryMode mode) =>
        mode == QueryMode.Explain ? $"Running EXPLAIN ANALYZE on {connection}" : $"Running on {connection}";

    /// <summary>"Still running after 2 seconds".</summary>
    public static string Slow => $"Still running after {QueryRunViewModel.SlowAfter.TotalSeconds.ToString("0", Canada)} seconds";

    /// <summary>"Conflict, retrying (retry 1)".</summary>
    public static string Retrying(int retry) => $"Conflict, retrying (retry {retry.ToString("N0", Canada)})";

    /// <summary>
    /// The finished run: "SELECT, 4 rows, 340 ms", "3 statements, UPDATE, 2 rows, 12 ms", "Cancelled, 50 ms",
    /// "Error 42703: column "nme" does not exist" (first line of the message only).
    /// </summary>
    public static string Outcome(QueryRunViewModel run, bool heldForConfirmation)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (heldForConfirmation)
        {
            return HeldForConfirmation;
        }

        if (run.State == RunState.Failed)
        {
            var state = run.Error?.SqlState is { } s ? " " + s : string.Empty;
            var message = FirstLine(run.ErrorMessage);
            var where = run.Statements.Count > 1 && run.Error is { SqlState: not null, StatementIndex: >= 0 } e
                ? $" (statement {e.StatementIndex + 1} of {run.Statements.Count})"
                : string.Empty;
            return $"{run.ErrorTitle}{state}{where}: {message}";
        }

        // The telemetry's own words, read as a sentence: "SELECT · 4 rows · 340 ms" becomes "SELECT, 4 rows, 340 ms".
        return run.TelemetryText.Replace(" · ", ", ", StringComparison.Ordinal);
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var end = trimmed.AsSpan().IndexOfAny('\r', '\n');
        return end < 0 ? trimmed : trimmed[..end].TrimEnd();
    }
}
