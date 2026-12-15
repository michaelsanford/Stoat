using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Stoat.Core.Execution;
using Stoat.Core.Sql;

namespace Stoat.App.ViewModels;

public enum RunState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>What the Results tab shows for a run.</summary>
public enum ResultsMode
{
    /// <summary>Not run yet.</summary>
    Idle,

    /// <summary>Waiting for the server; Cancel is offered.</summary>
    Running,

    /// <summary>A row set with at least one row.</summary>
    Data,

    /// <summary>A row set with no rows.</summary>
    Empty,

    /// <summary>A statement without a row set: DML or DDL.</summary>
    Command,

    /// <summary>The run failed or was cancelled before any result; the Messages tab says why.</summary>
    Nothing,
}

/// <summary>A line of the error excerpt: the failing line carries the caret.</summary>
public sealed record ExcerptLine(int Number, string Text, bool IsError, int CaretColumn, int CaretLength)
{
    public string NumberText => Number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Spaces up to the caret, then carets under the span; empty for context lines.</summary>
    public string CaretText => IsError ? new string(' ', Math.Max(0, CaretColumn - 1)) + new string('^', Math.Max(1, CaretLength)) : string.Empty;
}

/// <summary>One statement's outcome in the Messages tab.</summary>
public sealed record OutcomeLine(string Text, bool IsNotice);

/// <summary>An action button under an error.</summary>
public sealed record FixButton(ErrorFix Fix, bool IsPrimary)
{
    public string Label => Fix.Label;
}

/// <summary>
/// One run of one or more statements from a tab: its live elapsed time, then its result sets, outcome lines, error
/// with advice and excerpt, and plan text. Statement offsets refer to <see cref="Source"/>, the tab's text when it ran.
/// </summary>
public sealed partial class QueryRunViewModel : ObservableObject
{
    public static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(2);

    private static readonly CultureInfo Canada = CultureInfo.GetCultureInfo("en-CA");

    public QueryRunViewModel(QueryMode mode, string source, IReadOnlyList<SqlStatement> statements, long startedTimestamp, bool readOnlyTransaction = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(statements);
        Mode = mode;
        Source = source;
        Statements = statements;
        StartedTimestamp = startedTimestamp;
        Request = new QueryRequest([.. statements.Select(s => s.Text(source))], mode, ReadOnlyTransaction: readOnlyTransaction);
    }

    public QueryMode Mode { get; }

    public string Source { get; }

    public IReadOnlyList<SqlStatement> Statements { get; }

    public QueryRequest Request { get; }

    public long StartedTimestamp { get; }

    /// <summary>The statements as one text, for history.</summary>
    public string SqlText => string.Join(";\n", Request.Statements);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(TelemetryText), nameof(IsSlow), nameof(ResultsMode), nameof(HasFailed), nameof(IsCancelled), nameof(IsDone))]
    public partial RunState State { get; private set; } = RunState.Running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryText), nameof(IsSlow), nameof(ElapsedText))]
    public partial TimeSpan Elapsed { get; set; }

    /// <summary>Automatic retries after 40001 conflicts so far (see <see cref="ConflictRetry"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryText), nameof(HasRetried), nameof(RetryText))]
    public partial int Retries { get; set; }

    public bool HasRetried => Retries > 0;

    /// <summary>
    /// Cancel was pressed and the run has not finished yet (Aurora DSQL ignores cancel requests, so the driver gives up
    /// on the connection about two seconds later).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryText), nameof(SlowText))]
    public partial bool IsCancelling { get; set; }

    /// <summary>"Retried once", "Retried 2 times"; empty before any retry.</summary>
    public string RetryText => Retries switch
    {
        0 => string.Empty,
        1 => "Retried once",
        var n => $"Retried {n} times",
    };

    public bool IsRunning => State == RunState.Running;

    public bool IsDone => State != RunState.Running;

    public bool HasFailed => State == RunState.Failed;

    public bool IsCancelled => State == RunState.Cancelled;

    /// <summary>Still running after <see cref="SlowAfter"/>.</summary>
    public bool IsSlow => IsRunning && Elapsed >= SlowAfter;

    /// <summary>"1.2 s" while running; "340 ms" after.</summary>
    public string ElapsedText => IsRunning ? Seconds(Elapsed) : ResultSetViewModel.Milliseconds(Elapsed);

    /// <summary>
    /// The toolbar's telemetry: "Running 1.2 s", "SELECT · 4 rows · 340 ms", "Error · 120 ms", "Cancelled · 50 ms";
    /// after automatic retries, " · retried 2 times" (or "retry 2" while running) follows.
    /// </summary>
    public string TelemetryText => State switch
    {
        RunState.Running when IsCancelling => "Cancelling…",
        RunState.Running => "Running " + Seconds(Elapsed) + (HasRetried ? $" · retry {Retries}" : string.Empty),
        RunState.Cancelled => "Cancelled · " + ResultSetViewModel.Milliseconds(Elapsed) + RetrySuffix,
        RunState.Failed => (IsConflict ? "Conflict · " : "Error · ") + ResultSetViewModel.Milliseconds(Elapsed) + RetrySuffix,
        _ => SuccessSummary() + (IsTruncated ? " · truncated" : string.Empty) + " · " + ResultSetViewModel.Milliseconds(Elapsed) + RetrySuffix,
    };

    private string RetrySuffix => HasRetried ? " · " + RetryText.ToLowerInvariant() : string.Empty;

    /// <summary>The slow-query note shown inline after two seconds.</summary>
    public string SlowText => IsCancelling
        ? "Cancelling. This can take a few seconds."
        : Mode == QueryMode.Explain
            ? "Still running. EXPLAIN ANALYZE runs the statement in full."
            : "Still running. Press Esc to cancel.";

    public IReadOnlyList<StatementResult> Completed { get; private set; } = [];

    /// <summary>A result of this run was cut short (the row limit or the memory limit): more rows exist.</summary>
    public bool IsTruncated => Mode == QueryMode.Run && Completed.Any(static r => r.Truncated);

    /// <summary>Row sets, in statement order.</summary>
    public IReadOnlyList<ResultSetViewModel> ResultSets { get; private set; } = [];

    public bool HasManyResultSets => ResultSets.Count > 1;

    /// <summary>The row set the grid shows: the last one, until the user picks another.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultsMode))]
    public partial ResultSetViewModel? SelectedResultSet { get; set; }

    /// <summary>The last statement without a row set, for the Command state.</summary>
    public StatementResult? LastCommand { get; private set; }

    public ResultsMode ResultsMode => State switch
    {
        RunState.Running => ResultsMode.Running,
        _ when SelectedResultSet is { } set => set.RowCount > 0 ? ResultsMode.Data : ResultsMode.Empty,
        _ when LastCommand is not null => ResultsMode.Command,
        _ => ResultsMode.Nothing,
    };

    /// <summary>"UPDATE 214".</summary>
    public string CommandTitle => LastCommand?.CommandTag ?? string.Empty;

    /// <summary>"214 rows changed in 340 ms." or "Done in 12 ms."</summary>
    public string CommandDetail => LastCommand is not { } command ? string.Empty
        : command.RowsAffected is { } n ? $"{Rows(n)} changed in {ResultSetViewModel.Milliseconds(command.Elapsed)}."
        : $"Done in {ResultSetViewModel.Milliseconds(command.Elapsed)}.";

    /// <summary>"The statement succeeded and returned no rows." with the time.</summary>
    public string EmptyDetail => SelectedResultSet is { } set
        ? $"The statement succeeded and returned no rows in {ResultSetViewModel.Milliseconds(set.Result.Elapsed)}."
        : string.Empty;

    /// <summary>Per-statement outcomes and server notices, for the Messages tab.</summary>
    public IReadOnlyList<OutcomeLine> Outcomes { get; private set; } = [];

    public QueryError? Error { get; private set; }

    public ErrorAdvice? Advice { get; private set; }

    /// <summary>The failing statement, when the error came from one.</summary>
    public SqlStatement? ErrorStatement { get; private set; }

    public bool HasError => Error is not null;

    public bool IsConflict => Error?.Kind == QueryErrorKind.Conflict || Advice?.IsWarning == true;

    /// <summary>"Error" or "Conflict".</summary>
    public string ErrorTitle => IsConflict ? "Conflict" : "Error";

    public string ErrorMessage => Error?.Message ?? string.Empty;

    /// <summary>"SQLSTATE 42703 · line 3, column 8".</summary>
    public string ErrorMeta
    {
        get
        {
            if (Error is null)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (Error.SqlState is { } state)
            {
                parts.Add("SQLSTATE " + state);
            }

            if (ErrorLine is { } line && ErrorColumn is { } column)
            {
                parts.Add($"line {line}, column {column}");
            }

            if (Statements.Count > 1)
            {
                parts.Add($"statement {Error.StatementIndex + 1} of {Statements.Count}");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// The error as plain text for the clipboard: the message, SQLSTATE, position, statement number, the server's
    /// detail and the failing line of SQL (or the statement's first line without a position). Empty without an error.
    /// </summary>
    public string ErrorReport
    {
        get
        {
            if (Error is not { } error)
            {
                return string.Empty;
            }

            var lines = new List<string> { error.Message };
            if (ErrorMeta.Length > 0)
            {
                lines.Add(ErrorMeta);
            }

            if (HasErrorDetail)
            {
                lines.Add("Detail: " + error.Detail);
            }

            var statementLine = Excerpt.FirstOrDefault(static l => l.IsError)?.Text
                ?? ErrorStatement?.Text(Source).Split('\n')[0].TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(statementLine))
            {
                // Copied text leaves the app (chat, tickets): mask anything credential-like, as history does.
                lines.Add("Statement: " + Stoat.Core.Logging.Redactor.Redact(statementLine.Trim()));
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public string? ErrorDetail => Error?.Detail;

    public bool HasErrorDetail => !string.IsNullOrWhiteSpace(Error?.Detail);

    public string Hint => Advice?.Hint ?? string.Empty;

    /// <summary>1-based line in the tab's text the error points at.</summary>
    public int? ErrorLine { get; private set; }

    public int? ErrorColumn { get; private set; }

    /// <summary>Offset in <see cref="Source"/> of the error position.</summary>
    public int? ErrorOffset { get; private set; }

    public int ErrorLength => Advice?.CaretLength ?? 1;

    /// <summary>The failing line with a caret, and its neighbours.</summary>
    public IReadOnlyList<ExcerptLine> Excerpt { get; private set; } = [];

    public bool HasExcerpt => Excerpt.Count > 0;

    public IReadOnlyList<FixButton> Fixes { get; private set; } = [];

    /// <summary>The plan, one line per row, for Explain runs.</summary>
    public string? PlanText { get; private set; }

    public bool HasPlan => PlanText is not null;

    /// <summary>Records the batch's outcome.</summary>
    public void Complete(
        QueryBatchResult result,
        TimeSpan elapsed,
        Func<QueryError, string, ErrorAdvice> advise,
        Func<StatementResult, ResultSetViewModel> resultSet)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(advise);
        ArgumentNullException.ThrowIfNull(resultSet);
        Completed = result.Completed;
        if (Mode == QueryMode.Explain)
        {
            PlanText = string.Join('\n', result.Completed.SelectMany(r => r.Rows).Select(row => row.Length > 0 ? row[0]?.ToString() ?? string.Empty : string.Empty));
        }
        else
        {
            ResultSets = [.. result.Completed.Where(r => r.HasRows).Select(resultSet)];
            LastCommand = result.Completed.LastOrDefault(r => !r.HasRows);
            if (IsTruncated)
            {
                foreach (var set in ResultSets)
                {
                    set.IsRunTruncated = true;
                }
            }
        }

        var outcomes = new List<OutcomeLine>();
        if (HasRetried)
        {
            outcomes.Add(new OutcomeLine(
                result.Error is { Kind: QueryErrorKind.Conflict }
                    ? $"{RetryText} after optimistic-concurrency conflicts (40001); the conflict persisted."
                    : $"{RetryText} after optimistic-concurrency conflicts (40001).",
                false));
        }

        foreach (var r in result.Completed)
        {
            var prefix = Statements.Count > 1 ? $"Statement {r.StatementIndex + 1}: " : string.Empty;
            var more = !r.Truncated ? string.Empty
                : r.SizeLimited ? " (more not read: the run reached its memory limit)"
                : " (more not read)";
            var what = r.HasRows ? $"{Rows(r.Rows.Count)}{more}"
                : r.RowsAffected is { } n ? $"{r.CommandTag}, {Rows(n)} changed"
                : r.CommandTag;
            outcomes.Add(new OutcomeLine($"{prefix}{what} in {ResultSetViewModel.Milliseconds(r.Elapsed)}.", false));
            outcomes.AddRange(r.Notices.Select(n => new OutcomeLine($"{n.Severity} {n.SqlState}: {n.Message}", true)));
            if (r.OmittedNotices > 0)
            {
                var count = r.OmittedNotices.ToString("N0", Canada);
                outcomes.Add(new OutcomeLine($"{count} more {(r.OmittedNotices == 1 ? "notice" : "notices")} not shown.", true));
            }
        }

        Outcomes = outcomes;
        if (result.Error is { } error)
        {
            SetError(error, advise);
        }

        SelectedResultSet = ResultSets.Count > 0 ? ResultSets[^1] : null;
        Elapsed = elapsed;
        State = result.Error is null ? RunState.Succeeded : RunState.Failed;
        RaiseOutcome();
    }

    /// <summary>The run failed before the server answered (no token, for one).</summary>
    public void Fail(string message, TimeSpan elapsed, Func<QueryError, string, ErrorAdvice> advise) =>
        Fail(new QueryError(0, null, message, null, null, null, QueryErrorKind.Connection), elapsed, advise);

    /// <summary>The run failed before the server answered, with a client-side <paramref name="error"/> (no SQLSTATE).</summary>
    public void Fail(QueryError error, TimeSpan elapsed, Func<QueryError, string, ErrorAdvice> advise)
    {
        ArgumentNullException.ThrowIfNull(error);
        SetError(error, advise);
        Elapsed = elapsed;
        State = RunState.Failed;
        RaiseOutcome();
    }

    /// <summary>
    /// The server refused a write inside the read-only transaction that guards a protected connection: nothing was kept,
    /// and the run waits for the typed confirmation.
    /// </summary>
    public void HoldForConfirmation(TimeSpan elapsed)
    {
        Outcomes = [new OutcomeLine($"Stopped after {ResultSetViewModel.Milliseconds(elapsed)}: the server reported a write, so nothing was kept. Confirm to run it.", false)];
        Elapsed = elapsed;
        State = RunState.Cancelled;
        RaiseOutcome();
    }

    public void Cancel(TimeSpan elapsed)
    {
        var cancelled = new OutcomeLine($"Cancelled after {ResultSetViewModel.Milliseconds(elapsed)}. Nothing from the cancelled statement was kept.", false);
        Outcomes = HasRetried
            ? [new OutcomeLine($"{RetryText} after optimistic-concurrency conflicts (40001).", false), cancelled]
            : [cancelled];
        Elapsed = elapsed;
        State = RunState.Cancelled;
        RaiseOutcome();
    }

    /// <summary>The note for <see cref="RanSessionSet"/>, shown once per tab.</summary>
    public const string SessionSettingNote =
        "Settings from SET stay on the pooled connection this run used, so later runs may or may not see them. Run the SET together with the statements that need it.";

    /// <summary>
    /// A session-level <c>SET</c> took effect: not <c>SET LOCAL</c>, <c>SET TRANSACTION</c> or <c>SET CONSTRAINTS</c>,
    /// which end with their transaction, and not one inside a transaction that was rolled back or is still open. A plain
    /// <c>SET</c> inside a committed transaction lasts for the session, like one outside it.
    /// </summary>
    public bool RanSessionSet
    {
        get
        {
            var inTransaction = false;
            var setInTransaction = false;
            for (var i = 0; i < Completed.Count && i < Statements.Count; i++)
            {
                var statement = Statements[i];
                switch (statement.Kind, statement.Verb)
                {
                    case (StatementKind.Transaction, "BEGIN" or "START TRANSACTION"):
                        inTransaction = true;
                        setInTransaction = false;
                        break;
                    case (StatementKind.Transaction, "COMMIT" or "END"):
                        if (setInTransaction)
                        {
                            return true;
                        }

                        inTransaction = false;
                        break;
                    case (StatementKind.Transaction, "ROLLBACK" or "ABORT" or "PREPARE TRANSACTION"):
                        inTransaction = false;
                        setInTransaction = false;
                        break;
                    case (StatementKind.Session, "SET") when IsSessionScoped(statement.Text(Source)):
                        if (!inTransaction)
                        {
                            return true;
                        }

                        setInTransaction = true;
                        break;
                    default:
                        break;
                }
            }

            return false;
        }
    }

    /// <summary>Adds an informational line to the Messages tab.</summary>
    public void AddNote(string text)
    {
        Outcomes = [.. Outcomes, new OutcomeLine(text, false)];
        OnPropertyChanged(nameof(Outcomes));
    }

    /// <summary>Total rows returned or changed, for history.</summary>
    public long? RowTotal => Completed.Count == 0 ? null : Completed.Sum(r => r.HasRows ? r.Rows.Count : r.RowsAffected ?? 0);

    internal static string Seconds(TimeSpan elapsed) =>
        (Math.Floor(elapsed.TotalSeconds * 10) / 10).ToString("0.0", Canada) + " s";

    internal static string Rows(long n) => n.ToString("N0", Canada) + (n == 1 ? " row" : " rows");

    private string SuccessSummary()
    {
        if (Mode == QueryMode.Explain)
        {
            return "EXPLAIN ANALYZE";
        }

        var last = Completed.Count > 0 ? Completed[^1] : null;
        if (last is null)
        {
            return "Done";
        }

        var verb = Statements[Math.Min(last.StatementIndex, Statements.Count - 1)].Verb;
        var count = last.HasRows ? Rows(last.Rows.Count) : last.RowsAffected is { } n ? Rows(n) : null;
        var batch = Statements.Count > 1 ? $"{Statements.Count} statements · " : string.Empty;
        return batch + (count is null ? last.CommandTag : $"{verb} · {count}");
    }

    private void SetError(QueryError error, Func<QueryError, string, ErrorAdvice> advise)
    {
        Error = error;
        var statement = error.SqlState is null || error.StatementIndex < 0 || error.StatementIndex >= Statements.Count
            ? (SqlStatement?)null
            : Statements[error.StatementIndex];
        ErrorStatement = statement;
        var text = statement?.Text(Source)
            ?? (error.StatementIndex >= 0 && error.StatementIndex < Request.Statements.Count ? Request.Statements[error.StatementIndex] : string.Empty);
        Advice = advise(error, text);
        var fixes = Advice.Fixes.Select((f, i) => new FixButton(f, i == 0)).ToList();
        Fixes = fixes;

        if (statement is { } s && error.Position is { } position)
        {
            var offset = s.Start + Math.Clamp(position - 1, 0, s.Length);
            ErrorOffset = offset;
            (ErrorLine, ErrorColumn) = LineAndColumn(Source, offset);
            Excerpt = BuildExcerpt(Source, ErrorLine.Value, ErrorColumn.Value, Advice.CaretLength);
        }
    }

    /// <summary>The word after SET is not LOCAL, TRANSACTION or CONSTRAINTS.</summary>
    private static bool IsSessionScoped(string text)
    {
        var words = SqlTokenizer.Tokenize(text).Where(static t => !t.IsTrivia).Skip(1).Take(1).Select(t => t.Text(text)).ToList();
        return words is not [var word]
            || !(word.Equals("LOCAL", StringComparison.OrdinalIgnoreCase)
                || word.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase)
                || word.Equals("CONSTRAINTS", StringComparison.OrdinalIgnoreCase));
    }

    private static (int Line, int Column) LineAndColumn(string text, int offset)
    {
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        return (line, offset - lineStart + 1);
    }

    private static List<ExcerptLine> BuildExcerpt(string text, int line, int column, int caretLength)
    {
        var firstLine = Math.Max(1, line - 1);
        var lastLine = line + 1;
        var excerpt = new List<ExcerptLine>(3);
        var currentLine = 1;
        var lineStart = 0;

        for (var i = 0; i <= text.Length && currentLine <= lastLine; i++)
        {
            if (i < text.Length && text[i] != '\n')
            {
                continue;
            }

            if (currentLine >= firstLine)
            {
                var end = i > lineStart && text[i - 1] == '\r' ? i - 1 : i;
                var content = text[lineStart..end].Replace('\t', ' ');
                excerpt.Add(currentLine == line
                    ? new ExcerptLine(currentLine, content, true, column, caretLength)
                    : new ExcerptLine(currentLine, content, false, 0, 0));
            }

            currentLine++;
            lineStart = i + 1;
        }

        return excerpt;
    }

    private void RaiseOutcome()
    {
        OnPropertyChanged(string.Empty);
    }
}
