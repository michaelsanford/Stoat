using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Core.History;
using Stoat.Core.Schema;
using Stoat.Core.Sql;

namespace Stoat.App.ViewModels;

/// <summary>Results-pane tabs.</summary>
public enum ResultsTab
{
    Results = 0,
    Messages = 1,
    Plan = 2,
    History = 3,
}

/// <summary>The inline guard before a write on a protected connection: the connection name typed exactly.</summary>
public sealed partial class WriteGuardViewModel : ObservableObject
{
    public WriteGuardViewModel(QueryTabViewModel tab, QueryMode mode, IReadOnlyList<SqlStatement> statements, string source, ConnectionProfile connection, bool serverDetected = false)
    {
        Tab = tab;
        ServerDetected = serverDetected;
        Mode = mode;
        Statements = statements;
        Source = source;
        Connection = connection;
        Verb = statements.FirstOrDefault(s => s.MayWrite).Verb is { Length: > 0 } v ? v : "statement";
    }

    public QueryTabViewModel Tab { get; }

    public QueryMode Mode { get; }

    public IReadOnlyList<SqlStatement> Statements { get; }

    public string Source { get; }

    public ConnectionProfile Connection { get; }

    /// <summary>
    /// True when the statements looked like reads but the server refused one as a write inside a read-only transaction
    /// (nothing was kept); false when the client saw the write before running anything.
    /// </summary>
    public bool ServerDetected { get; }

    /// <summary>The write's verb, e.g. UPDATE or CREATE INDEX ASYNC.</summary>
    public string Verb { get; }

    public string Expected => Connection.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    public partial string Typed { get; set; } = string.Empty;

    public bool CanConfirm => string.Equals(Typed, Expected, StringComparison.Ordinal);

    /// <summary>"Run UPDATE".</summary>
    public string ConfirmLabel => Mode == QueryMode.Explain ? $"Explain {Verb}" : $"Run {Verb}";

    public string Title
    {
        get
        {
            if (Mode == QueryMode.Explain)
            {
                return $"EXPLAIN ANALYZE runs this {Verb} on {Connection.Name}, then rolls it back. Type the connection name to run.";
            }

            if (ServerDetected)
            {
                return $"The server reported that this run writes to {Connection.Name}, so nothing was kept. Type the connection name to run it.";
            }

            return Statements.Any(s => s.IsWrite)
                ? $"This {Verb} writes to {Connection.Name}. Type the connection name to run."
                : $"This {Verb} may write to {Connection.Name}. Type the connection name to run.";
        }
    }

    public string Prompt => $"Type {Connection.Name} to confirm.";

    /// <summary>"Write on PROD", or "Confirm write" on another protected connection.</summary>
    public string Lead => Connection.Environment == EnvironmentKind.Prod ? "Write on PROD" : "Confirm write";

    public string BatchNote => Statements.Count(s => s.MayWrite) is var n and > 1
        ? (Statements.Any(s => s.IsWrite)
            ? $"{n} statements in this run change data or schema."
            : $"{n} statements in this run may change data or schema.")
        : string.Empty;

    public bool HasBatchNote => BatchNote.Length > 0;

    /// <summary>Raised by Confirm once the name matches.</summary>
    public event EventHandler? Confirmed;

    public event EventHandler? Dismissed;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    public void Confirm() => Confirmed?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void Dismiss() => Dismissed?.Invoke(this, EventArgs.Empty);
}

/// <summary>A history entry in the History tab.</summary>
public sealed class HistoryItemViewModel(QueryHistoryEntry entry)
{
    private static readonly char[] PreviewSeparators = ['\n', '\r', '\t'];

    public QueryHistoryEntry Entry { get; } = entry;

    /// <summary>The SQL on one line, shortened.</summary>
    public string Preview
    {
        get
        {
            var flat = string.Join(' ', Entry.Sql.Split(PreviewSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return flat.Length > 160 ? flat[..159] + "…" : flat;
        }
    }

    /// <summary>"2026-12-05 14:03".</summary>
    public string When => Entry.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"4 rows · 340 ms", "Error 42703 · 120 ms", "Cancelled · 50 ms".</summary>
    public string Summary => Entry.Outcome switch
    {
        QueryOutcome.Cancelled => "Cancelled · " + ResultSetViewModel.Milliseconds(Entry.Elapsed),
        QueryOutcome.Failed => $"Error{(Entry.SqlState is { } s ? " " + s : string.Empty)} · {ResultSetViewModel.Milliseconds(Entry.Elapsed)}",
        _ => (Entry.Rows is { } n ? QueryRunViewModel.Rows(n) + " · " : string.Empty) + ResultSetViewModel.Milliseconds(Entry.Elapsed),
    };

    public bool Failed => Entry.Outcome == QueryOutcome.Failed;

    public bool Cancelled => Entry.Outcome == QueryOutcome.Cancelled;

    public string AutomationName => $"{Preview}, {When}, {Summary}";
}

/// <summary>
/// Runs the selected tab's SQL: the selection, or the statement at the caret. Refuses writes on read-only connections,
/// asks for the connection name before writes on protected ones, keeps the elapsed time live, and records each run in
/// the connection's history. Runs happen on the thread pool and are cancellable; results are posted to the UI thread.
/// </summary>
public sealed partial class ExecutionViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);

    // read_only_sql_transaction: the server refused a write inside a read-only transaction.
    private const string ReadOnlyViolation = "25006";

    private readonly QueryTabsViewModel _tabs;
    private readonly ConnectionsViewModel _connections;
    private readonly SchemaCatalogs _catalogs;
    private readonly IQueryHistoryStore _history;
    private readonly IExportSaver _exports;
    private readonly ITextClipboard _clipboard;
    private readonly IBrowserLauncher _browser;
    private readonly SettingsService _settings;
    private readonly TimeProvider _time;
    private readonly IUiDispatcher _ui;
    private readonly Dictionary<QueryTabViewModel, CancellationTokenSource> _running = [];
    private ITimer? _ticker;
    private QueryHost? _host;
    private QueryTabViewModel? _watched;
    private QueryRunViewModel? _watchedRun;
    private int _historyLoad;

    public ExecutionViewModel(
        QueryTabsViewModel tabs,
        ConnectionsViewModel connections,
        SchemaCatalogs catalogs,
        IQueryHistoryStore history,
        IExportSaver exports,
        ITextClipboard clipboard,
        IBrowserLauncher browser,
        SettingsService settings,
        TimeProvider time,
        IUiDispatcher ui)
    {
        ArgumentNullException.ThrowIfNull(tabs);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(catalogs);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(exports);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(ui);
        _tabs = tabs;
        _connections = connections;
        _catalogs = catalogs;
        _history = history;
        _exports = exports;
        _clipboard = clipboard;
        _browser = browser;
        _settings = settings;
        _time = time;
        _ui = ui;
        _tabs.PropertyChanged += OnTabsChanged;
        _tabs.Tabs.CollectionChanged += OnTabsCollectionChanged;
        _connections.PropertyChanged += OnConnectionsChanged;
    }

    /// <summary>Asks the shell to show a results tab.</summary>
    public event EventHandler<ResultsTab>? ResultsTabRequested;

    /// <summary>Asks the shell to open the connection's settings.</summary>
    public event EventHandler<ConnectionProfile>? EditConnectionRequested;

    /// <summary>Asks the shell to reveal a table (<c>schema.table</c>) in the explorer.</summary>
    public event EventHandler<string>? ShowTableRequested;

    /// <summary>Asks the shell to start AWS SSO sign-in for the active connection (an auth error's fix).</summary>
    public event EventHandler? SignInRequested;

    /// <summary>Asks the shell to generate a fresh token for the active connection (an auth error's fix).</summary>
    public event EventHandler? RefreshTokenRequested;

    /// <summary>The selected tab's run, which the toolbar and results pane show.</summary>
    public QueryRunViewModel? Current => _tabs.Selected?.Run;

    public bool IsRunning => Current?.IsRunning == true;

    public bool CanRun => _tabs.Selected is { } tab && !IsRunning && Guard is null && tab.Document.TextLength > 0;

    /// <summary>Running and not already cancelling: a second Cancel would change nothing.</summary>
    public bool CanCancel => IsRunning && Current?.IsCancelling != true;

    /// <summary>Cancel was pressed and the run is winding down.</summary>
    public bool IsCancelling => IsRunning && Current?.IsCancelling == true;

    /// <summary>"Not run yet", or the current run's telemetry.</summary>
    public string TelemetryText => Current?.TelemetryText ?? "Not run yet";

    public bool ShowSlow => Current?.IsSlow == true;

    /// <summary>
    /// The toolbar's live region: set when a run starts, turns slow, is cancelled, retries or finishes in the selected
    /// tab; never by the clock and never by switching tabs. The same text twice in a row is not announced again.
    /// </summary>
    [ObservableProperty]
    public partial string Announcement { get; private set; } = string.Empty;

    public bool IsTelemetryIdle => Current is null;

    public bool IsTelemetryOk => Current is { State: RunState.Succeeded, IsTruncated: false };

    /// <summary>Cancelled, a conflict, or a success that did not read every row.</summary>
    public bool IsTelemetryWarning => Current is
    { IsCancelled: true }
        or { HasFailed: true, IsConflict: true }
        or { State: RunState.Succeeded, IsTruncated: true };

    public bool IsTelemetryError => Current is { HasFailed: true, IsConflict: false };

    public ResultsMode ResultsMode => Current?.ResultsMode ?? ResultsMode.Idle;

    public bool IsIdle => ResultsMode == ResultsMode.Idle;

    public bool ShowRunning => ResultsMode == ResultsMode.Running;

    public bool ShowData => ResultsMode == ResultsMode.Data;

    public bool ShowEmpty => ResultsMode == ResultsMode.Empty;

    public bool ShowRowSet => ShowData || ShowEmpty;

    public bool ShowCommand => ResultsMode == ResultsMode.Command;

    public bool ShowNothing => ResultsMode == ResultsMode.Nothing;

    /// <summary>The grid's row set.</summary>
    public ResultSetViewModel? ResultSet => Current?.SelectedResultSet;

    /// <summary>The toolbar's environment badge: "orders-prod · admin".</summary>
    public string ContextText => _tabs.Selected?.Connection is { } c ? $"{c.Name} · {c.DbUser}" : "No connection";

    public EnvironmentKind? ContextEnvironment => _tabs.Selected?.Connection?.Environment;

    public bool IsReadOnlyContext => _tabs.Selected?.Connection?.ReadOnly == true;

    public bool IsLocalContext => _tabs.Selected?.Connection?.IsLocalPostgres == true;

    /// <summary>The write guard while it is waiting for the name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun), nameof(HasGuard))]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(ExplainCommand))]
    public partial WriteGuardViewModel? Guard { get; private set; }

    public bool HasGuard => Guard is not null;

    /// <summary>"Copy error", then "Copied" or "Copy failed" until the run or tab changes.</summary>
    [ObservableProperty]
    public partial string CopyErrorLabel { get; private set; } = CopyErrorText;

    private const string CopyErrorText = "Copy error";

    /// <summary>Why the last Run did nothing (read-only connection, nothing to run); cleared by the next run.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; private set; }

    public bool HasNotice => Notice is not null;

    /// <summary>The notice offers Edit connection (read-only refusals).</summary>
    [ObservableProperty]
    public partial bool NoticeOffersEdit { get; private set; }

    /// <summary>The notice offers Choose connection (nothing to run on, or the tab's connection is not the active one).</summary>
    [ObservableProperty]
    public partial bool NoticeOffersChoose { get; private set; }

    /// <summary>The active connection's history, newest first.</summary>
    public ObservableCollection<HistoryItemViewModel> History { get; } = [];

    public bool HasHistory => History.Count > 0;

    public string HistoryCaption => _connections.Active is { } a ? $"History · {a.Connection.Name}" : "History";

    /// <summary>The task of the most recent run, for tests.</summary>
    public Task LastRun { get; private set; } = Task.CompletedTask;

    /// <summary>The task of the most recent history load, for tests.</summary>
    public Task HistoryLoad { get; private set; } = Task.CompletedTask;

    /// <summary>Called by the shell (on the UI thread) when the active connection's session changes.</summary>
    public void SetHost(QueryHost? host)
    {
        _host = host;
        IsConfirmingClearHistory = false;

        // The list empties now; runs that finish before the stored entries arrive stay at the top.
        History.Clear();
        OnPropertyChanged(nameof(HasHistory));
        HistoryLoad = LoadHistoryAsync();
    }

    /// <summary>Ctrl+Enter: the selection, or the statement at the caret.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    public void Run() => Start(QueryMode.Run);

    /// <summary>Ctrl+Shift+E: EXPLAIN ANALYZE of the statement at the caret (rolled back).</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    public void Explain() => Start(QueryMode.Explain);

    /// <summary>Esc while running.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    public void Cancel()
    {
        if (_tabs.Selected is { } tab && _running.TryGetValue(tab, out var cts))
        {
            if (tab.Run is { IsRunning: true } run)
            {
                run.IsCancelling = true;
            }

            cts.Cancel();
            Announcement = RunAnnouncements.Cancelling;
            RaiseRunState();
        }
    }

    [RelayCommand]
    public void DismissNotice()
    {
        Notice = null;
        NoticeOffersEdit = false;
        NoticeOffersChoose = false;
    }

    /// <summary>Raised when a notice's "Choose connection" is used: the shell opens the profile and connection switcher.</summary>
    public event EventHandler? ChooseConnectionRequested;

    [RelayCommand]
    public void ChooseConnection()
    {
        DismissNotice();
        ChooseConnectionRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void EditConnection()
    {
        DismissNotice();
        if (_tabs.Selected?.Connection is { } c)
        {
            EditConnectionRequested?.Invoke(this, c);
        }
    }

    /// <summary>A fix button under an error.</summary>
    [RelayCommand]
    public async Task ApplyFixAsync(FixButton? button)
    {
        if (button is null || _tabs.Selected is not { Run: { } run } tab)
        {
            return;
        }

        var fix = button.Fix;
        switch (fix.Kind)
        {
            case FixKind.ReplaceText when run.ErrorStatement is { } statement:
                if (!string.Equals(tab.Sql, run.Source, StringComparison.Ordinal))
                {
                    SetNotice("The text changed since this run, so the fix was not applied. Run it again to get a fresh fix.");
                    return;
                }

                var start = statement.Start + Math.Clamp(fix.Start, 0, statement.Length);
                var length = Math.Clamp(fix.Length, 0, statement.End - start);
                tab.Document.Replace(start, length, fix.Replacement);
                tab.Select(start, fix.Replacement.Length);
                break;
            case FixKind.GoToLine:
                GoToError(tab, run);
                break;
            case FixKind.Retry:
                if (!IsRunning && Guard is null)
                {
                    StartStatements(tab, run.Mode, run.Statements, run.Source);
                }

                break;
            case FixKind.EditConnection when tab.Connection is { } connection:
                EditConnectionRequested?.Invoke(this, connection);
                break;
            case FixKind.ShowTable when fix.Target is { } table:
                ShowTableRequested?.Invoke(this, table);
                break;
            case FixKind.Docs when Uri.TryCreate(fix.Target, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps:
                await _browser.OpenAsync(uri);
                break;
            case FixKind.SignIn:
                SignInRequested?.Invoke(this, EventArgs.Empty);
                break;
            case FixKind.RefreshToken:
                RefreshTokenRequested?.Invoke(this, EventArgs.Empty);
                break;
            default:
                break;
        }
    }

    /// <summary>Copies the current run's error (message, SQLSTATE, position, failing line) to the clipboard.</summary>
    [RelayCommand]
    public async Task CopyErrorAsync()
    {
        if (Current is not { HasError: true } run)
        {
            return;
        }

        CopyErrorLabel = await _clipboard.SetTextAsync(run.ErrorReport) ? "Copied" : "Copy failed";
    }

    /// <summary>Opens a history entry in a new tab on the active connection.</summary>
    [RelayCommand]
    public void OpenHistory(HistoryItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var tab = _tabs.NewTab(_connections.Active?.Connection);
        tab.Sql = item.Entry.Sql;
        tab.RequestFocus();
    }

    /// <summary>The History tab is asking, inline, whether to delete this connection's history.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingClearHistory { get; private set; }

    /// <summary>"Clear" in the History tab: asks first (inline); nothing is deleted until <see cref="ConfirmClearHistoryCommand"/>.</summary>
    [RelayCommand]
    public void RequestClearHistory() => IsConfirmingClearHistory = HasHistory;

    [RelayCommand]
    public void CancelClearHistory() => IsConfirmingClearHistory = false;

    [RelayCommand]
    public Task ConfirmClearHistoryAsync()
    {
        IsConfirmingClearHistory = false;
        return ClearHistoryAsync();
    }

    [RelayCommand]
    public async Task ClearHistoryAsync()
    {
        if (_connections.Active?.Connection is not { } connection)
        {
            return;
        }

        Interlocked.Increment(ref _historyLoad);
        History.Clear();
        OnPropertyChanged(nameof(HasHistory));
        try
        {
            await Task.Run(() => _history.ClearAsync(connection.Id, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // History is a convenience: an I/O failure must not crash the shell.
        }
    }

    /// <summary>Moves the elapsed times on; the timer calls this every 100 ms while anything runs.</summary>
    internal void Tick()
    {
        var now = _time.GetTimestamp();
        foreach (var run in _running.Keys.Select(static tab => tab.Run).OfType<QueryRunViewModel>().Where(static r => r.IsRunning))
        {
            var wasSlow = run.IsSlow;
            run.Elapsed = _time.GetElapsedTime(run.StartedTimestamp, now);
            if (!wasSlow && run.IsSlow && ReferenceEquals(run, Current))
            {
                Announcement = RunAnnouncements.Slow;
            }
        }

        // Only the clock moved: state changes raise everything through RaiseRunState.
        OnPropertyChanged(nameof(TelemetryText));
        OnPropertyChanged(nameof(ShowSlow));
    }

    public void Dispose()
    {
        _ticker?.Dispose();
        _ticker = null;
        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnSelectedTabChanged;
            _watched = null;
        }

        if (_watchedRun is not null)
        {
            _watchedRun.PropertyChanged -= OnRunChanged;
            _watchedRun = null;
        }

        foreach (var cts in _running.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }

        _running.Clear();
        _tabs.PropertyChanged -= OnTabsChanged;
        _tabs.Tabs.CollectionChanged -= OnTabsCollectionChanged;
        _connections.PropertyChanged -= OnConnectionsChanged;
    }

    internal void OnConnectionUpdated(ConnectionProfile connection)
    {
        if (Guard is { } guard && guard.Connection.Id == connection.Id)
        {
            Guard = null;
        }

        if (NoticeOffersEdit && _tabs.Selected?.Connection?.Id == connection.Id && !connection.ReadOnly)
        {
            DismissNotice();
        }

        RaiseContextChanged();
    }

    private void Start(QueryMode mode)
    {
        if (_tabs.Selected is not { } tab || IsRunning || Guard is not null)
        {
            return;
        }

        DismissNotice();
        var source = tab.Sql;
        IReadOnlyList<SqlStatement> statements;
        if (tab.SelectionLength > 0 && tab.SelectionStart + tab.SelectionLength <= source.Length)
        {
            var offset = tab.SelectionStart;
            statements = [.. SqlStatements.Split(source.Substring(offset, tab.SelectionLength))
                .Select(s => new SqlStatement(s.Start + offset, s.Length, s.Kind, s.Verb, s.IsWrite && s.Kind == StatementKind.Explain))];
        }
        else
        {
            statements = SqlStatements.At(source, tab.CaretOffset) is { } at ? [at] : [];
        }

        if (statements.Count == 0)
        {
            SetNotice("Nothing to run. Write a statement, or put the caret in one.");
            return;
        }

        if (mode == QueryMode.Explain && statements.Count > 1)
        {
            SetNotice("Explain runs one statement. Select just one, or put the caret in it.");
            return;
        }

        if (tab.Connection is null)
        {
            if (_connections.Active?.Connection is not { } active)
            {
                SetNotice("Choose a connection first.", offerChoose: true);
                return;
            }

            // A tab opened with no connection runs on the active one from now on.
            tab.UpdateConnection(active);
        }

        StartStatements(tab, mode, statements, source);
    }

    private void StartStatements(QueryTabViewModel tab, QueryMode mode, IReadOnlyList<SqlStatement> statements, string source)
    {
        if (tab.Connection is not { } current)
        {
            SetNotice("Choose a connection first.", offerChoose: true);
            return;
        }

        var connection = ResolveConnection(current);
        if (!ReferenceEquals(connection, current))
        {
            tab.UpdateConnection(connection);
        }

        if (statements.FirstOrDefault(s => s.IsWrite) is { IsWrite: true } write && connection.ReadOnly)
        {
            SetNotice(
                mode == QueryMode.Explain
                    ? $"{connection.Name} is read-only, and EXPLAIN ANALYZE runs the {write.Verb}. Edit the connection to allow writes."
                    : $"{connection.Name} is read-only, so the {write.Verb} was not run. Edit the connection to allow writes.",
                offerEdit: true);
            return;
        }

        // Signed out: the banner says new queries are paused, so nothing is sent (nor confirmed) until sign-in.
        if (BlockSignedOut(tab, mode, statements, source, connection))
        {
            return;
        }

        var protectedWrites = !connection.ReadOnly && (connection.Environment == EnvironmentKind.Prod || connection.ConfirmWrites);

        // Transaction control cannot run inside the read-only transaction that detects hidden writes, so a batch that
        // manages its own transaction is confirmed up front, like a visible write.
        if (protectedWrites && statements.Any(s => s.MayWrite || s.Kind == StatementKind.Transaction))
        {
            ShowGuard(new WriteGuardViewModel(tab, mode, statements, source, connection));
            return;
        }

        // A statement that looks like a read can still write (SELECT nextval(...), a function that inserts): on a
        // protected connection it runs in a read-only transaction first, and a 25006 refusal asks for confirmation.
        Execute(tab, mode, statements, source, readOnlyTransaction: protectedWrites);
    }

    private void ShowGuard(WriteGuardViewModel guard)
    {
        guard.Confirmed += (_, _) =>
            {
                Guard = null;
                if (!_tabs.Tabs.Contains(guard.Tab))
                {
                    return;
                }

                var latest = ResolveConnection(guard.Connection);
                if (!ReferenceEquals(latest, guard.Tab.Connection))
                {
                    guard.Tab.UpdateConnection(latest);
                }

                if (latest.ReadOnly && (guard.ServerDetected || guard.Statements.Any(s => s.IsWrite)))
                {
                    SetNotice($"{latest.Name} is now read-only, so the write was not run.", offerEdit: true);
                    return;
                }

                Execute(guard.Tab, guard.Mode, guard.Statements, guard.Source, readOnlyTransaction: false);
            };
        guard.Dismissed += (_, _) =>
        {
            Guard = null;
            if (_tabs.Tabs.Contains(guard.Tab))
            {
                guard.Tab.RequestFocus();
            }
        };
        Guard = guard;
    }

    private static QueryError AuthError(string message, AuthFailureKind kind) =>
        new(0, null, message, null, null, null, QueryErrorKind.Auth) { AuthFailure = kind };

    /// <summary>
    /// While the active connection's AWS SSO session is known to have expired, shows the run as an auth error with
    /// "Sign in with AWS SSO" instead of sending it. Any other token state (including unknown) runs: the executor gets
    /// or regenerates the token itself and reports a failure as an auth error.
    /// </summary>
    private bool BlockSignedOut(QueryTabViewModel tab, QueryMode mode, IReadOnlyList<SqlStatement> statements, string source, ConnectionProfile connection)
    {
        if (connection.IsLocalPostgres || _host is not { } host || host.Connection.Id != connection.Id || host.Session.Status.State != TokenState.SsoExpired)
        {
            return false;
        }

        var run = new QueryRunViewModel(mode, source, statements, _time.GetTimestamp());
        run.Fail(
            AuthError($"The AWS SSO session for profile {connection.AwsProfile} has expired, so nothing was run.", AuthFailureKind.SsoExpired),
            TimeSpan.Zero,
            (e, text) => QueryErrorAdvisor.Advise(e, text, null, connection.Kind));
        tab.Run = run;
        tab.HasError = true;
        tab.ErrorLine = null;
        if (ReferenceEquals(tab, _tabs.Selected))
        {
            ResultsTabRequested?.Invoke(this, ResultsTab.Messages);
        }

        RaiseRunState();
        return true;
    }

    private ConnectionProfile ResolveConnection(ConnectionProfile connection) =>
        _connections.Items.FirstOrDefault(i => i.Connection.Id == connection.Id)?.Connection ?? connection;

    private void Execute(QueryTabViewModel tab, QueryMode mode, IReadOnlyList<SqlStatement> statements, string source, bool readOnlyTransaction)
    {
        if (_running.ContainsKey(tab))
        {
            return;
        }

        if (tab.Connection is not { } connection || _host is not { } host || host.Connection.Id != connection.Id)
        {
            SetNotice($"{tab.Connection?.Name ?? "This tab's connection"} is not connected. Choose it in the explorer, then run again.", offerChoose: true);
            return;
        }

        if (BlockSignedOut(tab, mode, statements, source, connection))
        {
            return;
        }

        var lease = host.Acquire();
        if (lease is null)
        {
            SetNotice("The connection is changing. Run again in a moment.");
            return;
        }

        var run = new QueryRunViewModel(mode, source, statements, _time.GetTimestamp(), readOnlyTransaction);
        var cts = new CancellationTokenSource();
        _running[tab] = cts;
        tab.Run = run;
        tab.IsRunning = true;
        tab.HasError = false;
        tab.ErrorLine = null;
        EnsureTicker();
        ResultsTabRequested?.Invoke(this, mode == QueryMode.Explain ? ResultsTab.Plan : ResultsTab.Results);
        RaiseRunState();
        // Said again even when the last announcement was the same start (a run in another tab finished silently).
        Announcement = string.Empty;
        Announcement = RunAnnouncements.Started(connection.Name, mode);

        // Settings are read once per run: a change while it runs applies to the next one.
        var settings = _settings.Current;
        LastRun = RunAsync(tab, run, connection, lease, cts, settings.EffectiveRetryAttempts, settings.EffectivePageSize);
    }

    /// <summary>
    /// Runs the request, then re-runs it after a 40001 conflict while auto-retry allows and
    /// <see cref="ConflictRetry.IsSafeToRetry"/> holds (nothing before the conflict was committed), waiting a short
    /// jittered backoff on <see cref="_time"/> first. Cancel stops the wait too. The write guard was passed once, before
    /// the first attempt, for exactly this request; retries never change it.
    /// </summary>
    private async Task RunAsync(
        QueryTabViewModel tab,
        QueryRunViewModel run,
        ConnectionProfile connection,
        QueryHost.Lease lease,
        CancellationTokenSource cts,
        int maxRetries,
        int pageSize)
    {
        QueryBatchResult? result = null;
        Exception? failure = null;
        var retries = 0;
        using (lease)
        {
            try
            {
                var executor = lease.Executor;
                var token = cts.Token;
                while (true)
                {
                    result = await Task.Run(() => executor.ExecuteAsync(run.Request, token), CancellationToken.None).ConfigureAwait(false);
                    if (retries >= maxRetries || !ConflictRetry.IsSafeToRetry(run.Request, result))
                    {
                        break;
                    }

                    retries++;
                    var attempt = retries;
                    _ui.Post(() =>
                    {
                        run.Retries = attempt;
                        RaiseRunState();
                    });
                    var jitter = RandomNumberGenerator.GetInt32(1_000) / 1_000d;
                    await Task.Delay(ConflictRetry.Delay(attempt, jitter), _time, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ex;
            }
        }

        var elapsed = _time.GetElapsedTime(run.StartedTimestamp);
        var done = new TaskCompletionSource();
        _ui.Post(() =>
        {
            try
            {
                run.Retries = retries;
                Finish(tab, run, connection, result, failure, elapsed, pageSize);
            }
            finally
            {
                done.TrySetResult();
            }
        });
        await done.Task.ConfigureAwait(false);
    }

    private void Finish(QueryTabViewModel tab, QueryRunViewModel run, ConnectionProfile connection, QueryBatchResult? result, Exception? failure, TimeSpan elapsed, int pageSize)
    {
        if (_running.Remove(tab, out var cts))
        {
            cts.Dispose();
        }

        var catalogue = _catalogs.Peek(connection);
        ErrorAdvice Advise(QueryError e, string text) => QueryErrorAdvisor.Advise(e, text, catalogue, connection.Kind);
        var detectedWrite = failure is null && run.Request.ReadOnlyTransaction && result?.Error is { SqlState: ReadOnlyViolation };
        switch (failure)
        {
            case null when detectedWrite:
                run.HoldForConfirmation(elapsed);
                break;
            case OperationCanceledException:
                run.Cancel(elapsed);
                break;
            case AuthException auth:
                run.Fail(AuthError(auth.Message, auth.Kind), elapsed, Advise);
                break;
            case ObjectDisposedException:
                run.Fail("The connection closed while the statement was running.", elapsed, Advise);
                break;
            case not null:
                run.Fail(Display.Failure(failure), elapsed, Advise);
                break;
            default:
                run.Complete(result!, elapsed, Advise, r => new ResultSetViewModel(r, _exports, _clipboard, tab.Title) { PageSize = pageSize });
                if (!tab.SessionSettingNoted && run.RanSessionSet)
                {
                    tab.SessionSettingNoted = true;
                    run.AddNote(QueryRunViewModel.SessionSettingNote);
                }

                break;
        }

        tab.IsRunning = false;
        tab.HasError = run.HasFailed;
        tab.ErrorLine = run.ErrorLine;
        if (_running.Count == 0)
        {
            _ticker?.Dispose();
            _ticker = null;
        }

        if (ReferenceEquals(tab, _tabs.Selected))
        {
            var target = run.HasFailed || run.IsCancelled ? ResultsTab.Messages
                : run.Mode == QueryMode.Explain ? ResultsTab.Plan
                : ResultsTab.Results;
            ResultsTabRequested?.Invoke(this, target);
        }

        RaiseRunState();
        if (ReferenceEquals(tab, _tabs.Selected))
        {
            Announcement = RunAnnouncements.Outcome(run, detectedWrite);
        }

        if (detectedWrite)
        {
            // Nothing was kept (the read-only transaction rolled back); ask before running it for real.
            ShowGuard(new WriteGuardViewModel(tab, run.Mode, run.Statements, run.Source, connection, serverDetected: true));
            return;
        }

        Record(connection, run);
    }

    private void Record(ConnectionProfile connection, QueryRunViewModel run)
    {
        var entry = new QueryHistoryEntry(
            connection.Id,
            _time.GetUtcNow(),
            run.SqlText,
            run.State switch
            {
                RunState.Cancelled => QueryOutcome.Cancelled,
                RunState.Failed => QueryOutcome.Failed,
                _ => QueryOutcome.Succeeded,
            },
            run.Elapsed,
            run.RowTotal,
            run.Error?.SqlState);
        if (_connections.Active?.Connection.Id == connection.Id)
        {
            History.Insert(0, new HistoryItemViewModel(QueryHistory.Prepare(entry)));
            while (History.Count > QueryHistory.MaxEntries)
            {
                History.RemoveAt(History.Count - 1);
            }

            OnPropertyChanged(nameof(HasHistory));
        }

        if (_settings.Current.PersistsHistory(connection.Environment == EnvironmentKind.Prod))
        {
            _ = AppendQuietlyAsync(entry);
        }
    }

    private async Task AppendQuietlyAsync(QueryHistoryEntry entry)
    {
        try
        {
            await Task.Run(() => _history.AppendAsync(entry, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // History is a convenience: a full disk or any other fault must not fail the run or crash the app
            // (this task is unobserved). The type name only, never the message or SQL.
            System.Diagnostics.Trace.TraceWarning("ExecutionViewModel: history append failed: {0}", ex.GetType().Name);
        }
    }

    private async Task LoadHistoryAsync()
    {
        var load = Interlocked.Increment(ref _historyLoad);
        var connection = _connections.Active?.Connection;
        IReadOnlyList<QueryHistoryEntry> entries = [];
        if (connection is not null)
        {
            try
            {
                entries = await Task.Run(() => _history.LoadAsync(connection.Id, CancellationToken.None)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entries = [];
            }
        }

        var done = new TaskCompletionSource();
        _ui.Post(() =>
        {
            if (Volatile.Read(ref _historyLoad) == load)
            {
                // Runs recorded while loading are already in the list (and may be in the file too).
                var shown = History.Select(h => h.Entry).ToHashSet();
                foreach (var e in entries)
                {
                    if (History.Count >= QueryHistory.MaxEntries)
                    {
                        break;
                    }

                    if (shown.Add(e))
                    {
                        History.Add(new HistoryItemViewModel(e));
                    }
                }

                OnPropertyChanged(nameof(HasHistory));
                OnPropertyChanged(nameof(HistoryCaption));
            }

            done.TrySetResult();
        });
        await done.Task.ConfigureAwait(false);
    }

    private static void GoToError(QueryTabViewModel tab, QueryRunViewModel run)
    {
        if (run.ErrorOffset is { } offset && string.Equals(tab.Sql, run.Source, StringComparison.Ordinal))
        {
            tab.Select(offset, run.ErrorLength);
        }
        else if (run.ErrorLine is { } line && line <= tab.Document.LineCount)
        {
            var l = tab.Document.GetLineByNumber(line);
            tab.Select(l.Offset + Math.Min((run.ErrorColumn ?? 1) - 1, l.Length), 0);
        }
        else
        {
            tab.RequestFocus();
        }
    }

    private void SetNotice(string text, bool offerEdit = false, bool offerChoose = false)
    {
        Notice = text;
        NoticeOffersEdit = offerEdit;
        NoticeOffersChoose = offerChoose;
    }

    private void EnsureTicker()
    {
        _ticker ??= _time.CreateTimer(_ => _ui.Post(Tick), null, TickInterval, TickInterval);
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (QueryTabViewModel tab in e.OldItems)
            {
                if (_running.TryGetValue(tab, out var cts))
                {
                    cts.Cancel();
                }

                if (Guard is { } guard && ReferenceEquals(guard.Tab, tab))
                {
                    Guard = null;
                }
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var cts in _running.Values)
            {
                cts.Cancel();
            }

            Guard = null;
        }
    }

    private void RaiseContextChanged()
    {
        OnPropertyChanged(nameof(ContextText));
        OnPropertyChanged(nameof(ContextEnvironment));
        OnPropertyChanged(nameof(IsReadOnlyContext));
        OnPropertyChanged(nameof(IsLocalContext));
    }

    private void OnTabsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(QueryTabsViewModel.Selected))
        {
            return;
        }

        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnSelectedTabChanged;
        }

        _watched = _tabs.Selected;
        if (_watched is not null)
        {
            _watched.PropertyChanged += OnSelectedTabChanged;
        }

        // The guard belongs to the tab it was raised in.
        Guard = null;
        DismissNotice();
        RaiseRunState();
        RaiseContextChanged();
    }

    private void OnSelectedTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(QueryTabViewModel.Run) or nameof(QueryTabViewModel.IsRunning):
                RaiseRunState();
                break;
            case nameof(QueryTabViewModel.Connection):
                RaiseContextChanged();
                break;
            case nameof(QueryTabViewModel.Sql):
                OnPropertyChanged(nameof(CanRun));
                RunCommand.NotifyCanExecuteChanged();
                ExplainCommand.NotifyCanExecuteChanged();
                break;
            default:
                break;
        }
    }

    private void OnConnectionsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionsViewModel.Active))
        {
            OnPropertyChanged(nameof(HistoryCaption));
            RaiseContextChanged();
        }
    }

    private void OnRunChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(QueryRunViewModel.SelectedResultSet) or nameof(QueryRunViewModel.ResultsMode) or "")
        {
            OnPropertyChanged(nameof(ResultSet));
            OnPropertyChanged(nameof(ResultsMode));
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(ShowRunning));
            OnPropertyChanged(nameof(ShowData));
            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(ShowRowSet));
            OnPropertyChanged(nameof(ShowCommand));
            OnPropertyChanged(nameof(ShowNothing));
        }
        else if (e.PropertyName == nameof(QueryRunViewModel.Retries) && sender is QueryRunViewModel { IsRunning: true, Retries: > 0 } run)
        {
            Announcement = RunAnnouncements.Retrying(run.Retries);
        }
    }

    private void RaiseRunState()
    {
        if (!ReferenceEquals(_watchedRun, Current))
        {
            if (_watchedRun is not null)
            {
                _watchedRun.PropertyChanged -= OnRunChanged;
            }

            _watchedRun = Current;
            if (_watchedRun is not null)
            {
                _watchedRun.PropertyChanged += OnRunChanged;
            }
        }

        CopyErrorLabel = CopyErrorText;
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanRun));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(IsCancelling));
        OnPropertyChanged(nameof(TelemetryText));
        OnPropertyChanged(nameof(ShowSlow));
        OnPropertyChanged(nameof(IsTelemetryIdle));
        OnPropertyChanged(nameof(IsTelemetryOk));
        OnPropertyChanged(nameof(IsTelemetryWarning));
        OnPropertyChanged(nameof(IsTelemetryError));
        OnPropertyChanged(nameof(ResultsMode));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(ShowRunning));
        OnPropertyChanged(nameof(ShowData));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowRowSet));
        OnPropertyChanged(nameof(ShowCommand));
        OnPropertyChanged(nameof(ShowNothing));
        OnPropertyChanged(nameof(ResultSet));
        RunCommand.NotifyCanExecuteChanged();
        ExplainCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }
}
