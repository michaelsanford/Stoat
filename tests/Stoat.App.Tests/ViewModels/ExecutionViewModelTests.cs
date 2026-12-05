using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Core.History;

namespace Stoat.App.Tests.ViewModels;

/// <summary>Run, Explain and Cancel; the read-only refusal and PROD guard; errors, fixes and history.</summary>
public sealed class ExecutionViewModelTests : IDisposable
{
    private static readonly ResultColumn[] OrderColumns =
    [
        new("status", "text", ResultValueKind.Text),
        new("count", "bigint", ResultValueKind.Number),
    ];

    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    public ExecutionViewModelTests()
    {
        _h = new TestHarness(_ui);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MainWindowViewModel Main => _h.Main;

    private ExecutionViewModel Execution => Main.Execution;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Runs_the_statement_at_the_caret_and_shows_its_rows()
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(OrderColumns, ["paid", 3L], ["pending", 1L]);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1;\nSELECT status, count(*) FROM sales.orders GROUP BY status;");
        tab.CaretOffset = tab.Sql.IndexOf("status", StringComparison.Ordinal);
        Assert.Equal("Not run yet", Execution.TelemetryText);

        Execution.RunCommand.Execute(null);
        Assert.True(Execution.IsRunning);
        Assert.True(tab.IsRunning);
        Assert.StartsWith("Running ", Execution.TelemetryText, StringComparison.Ordinal);
        await Finish();

        var request = Assert.Single(_h.Executors.Requests);
        Assert.Equal(["SELECT status, count(*) FROM sales.orders GROUP BY status"], request.Statements);
        Assert.Equal(QueryMode.Run, request.Mode);
        Assert.False(tab.IsRunning);
        Assert.Equal(ResultsMode.Data, Execution.ResultsMode);
        Assert.True(Execution.ShowData);
        Assert.Equal(2, Execution.ResultSet!.RowCount);
        Assert.Equal("SELECT · 2 rows · 0 ms", Execution.TelemetryText);
        Assert.True(Execution.IsTelemetryOk);
        Assert.Equal(0, Main.ResultsTabIndex);
    }

    [Fact]
    public async Task A_selection_runs_every_statement_in_it_as_one_batch()
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1; SELECT 2; SELECT 3;");
        tab.SelectionStart = 0;
        tab.SelectionLength = "SELECT 1; SELECT 2;".Length;

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(["SELECT 1", "SELECT 2"], Assert.Single(_h.Executors.Requests).Statements);
        Assert.Equal(2, Execution.Current!.ResultSets.Count);
        Assert.True(Execution.Current.HasManyResultSets);
    }

    [Fact]
    public async Task Nothing_to_run_says_so()
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "-- just a comment");

        Execution.RunCommand.Execute(null);

        Assert.Empty(_h.Executors.Requests);
        Assert.StartsWith("Nothing to run.", Execution.Notice, StringComparison.Ordinal);
        Assert.Null(tab.Run);
    }

    [Fact]
    public async Task A_write_on_a_read_only_connection_is_refused_before_it_runs()
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "UPDATE sales.orders SET status = 'x'");
        var edits = 0;
        Execution.EditConnectionRequested += (_, _) => edits++;

        Execution.RunCommand.Execute(null);

        Assert.Empty(_h.Executors.Requests);
        Assert.Equal("orders-prod is read-only, so the UPDATE was not run. Edit the connection to allow writes.", Execution.Notice);
        Assert.True(Execution.NoticeOffersEdit);
        Execution.EditConnectionCommand.Execute(null);
        Assert.Equal(1, edits);
        Assert.False(Execution.HasNotice);
    }

    [Fact]
    public async Task A_write_on_prod_waits_for_the_connection_name_typed_exactly()
    {
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "UPDATE sales.orders SET status = 'cancelled' WHERE id = 1", readOnly: false);

        Execution.RunCommand.Execute(null);

        var guard = Assert.IsType<WriteGuardViewModel>(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
        Assert.Equal("Run UPDATE", guard.ConfirmLabel);
        Assert.Equal("Write on PROD", guard.Lead);
        Assert.False(Execution.CanRun);
        Assert.False(guard.ConfirmCommand.CanExecute(null));

        guard.Typed = "Orders-prod";
        Assert.False(guard.ConfirmCommand.CanExecute(null));
        guard.Typed = "orders-prod";
        Assert.True(guard.ConfirmCommand.CanExecute(null));

        guard.ConfirmCommand.Execute(null);
        Assert.Null(Execution.Guard);
        await Finish();

        Assert.Single(_h.Executors.Requests);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    }

    [Fact]
    public async Task Dismissing_the_guard_runs_nothing()
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "DELETE FROM sales.orders", readOnly: false);
        Execution.RunCommand.Execute(null);

        Execution.Guard!.DismissCommand.Execute(null);

        Assert.Null(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
        Assert.True(Execution.CanRun);
    }

    [Fact]
    public async Task Explain_of_a_write_on_prod_is_guarded_too()
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "EXPLAIN ANALYZE DELETE FROM sales.orders", readOnly: false);

        Execution.RunCommand.Execute(null);

        Assert.NotNull(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
    }

    [Fact]
    public async Task Reads_on_prod_run_without_the_guard()
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "SELECT * FROM sales.orders", readOnly: false);

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Null(Execution.Guard);
        Assert.Single(_h.Executors.Requests);
    }

    [Fact]
    public async Task An_error_points_at_its_line_and_column_and_offers_a_fix()
    {
        var sql = "SELECT id, total\nFORM sales.orders";
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "42601", "syntax error at or near \"FORM\"", null, null, 18, QueryErrorKind.Syntax));
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, sql);

        Execution.RunCommand.Execute(null);
        await Finish();

        var run = tab.Run!;
        Assert.Equal(RunState.Failed, run.State);
        Assert.True(tab.HasError);
        Assert.Equal(2, tab.ErrorLine);
        Assert.Equal(1, run.ErrorColumn);
        Assert.Equal("Error", run.ErrorTitle);
        Assert.Equal("SQLSTATE 42601 · line 2, column 1", run.ErrorMeta);
        Assert.Equal(1, Main.ResultsTabIndex);
        Assert.True(Execution.IsTelemetryError);
        Assert.StartsWith("Error · ", Execution.TelemetryText, StringComparison.Ordinal);

        var caret = Assert.Single(run.Excerpt, l => l.IsError);
        Assert.Equal(2, caret.Number);
        Assert.Equal("^^^^", caret.CaretText);

        var fix = run.Fixes.First(f => f.Fix.Kind == FixKind.ReplaceText);
        Assert.True(fix.IsPrimary);
        await Execution.ApplyFixCommand.ExecuteAsync(fix);
        Assert.Equal("SELECT id, total\nFROM sales.orders", tab.Sql);
    }

    [Fact]
    public async Task A_fix_is_not_applied_once_the_text_has_changed()
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "42601", "syntax error at or near \"FORM\"", null, null, 10, QueryErrorKind.Syntax));
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1 FORM t");
        Execution.RunCommand.Execute(null);
        await Finish();
        tab.Sql = "SELECT 2 FORM t";

        await Execution.ApplyFixCommand.ExecuteAsync(tab.Run!.Fixes.First(f => f.Fix.Kind == FixKind.ReplaceText));

        Assert.Equal("SELECT 2 FORM t", tab.Sql);
        Assert.StartsWith("The text changed since this run", Execution.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_conflict_is_a_warning_and_retry_runs_it_again()
    {
        var calls = 0;
        _h.Executors.Respond = _ => ++calls == 1
            ? FakeQueryExecutorFactory.Fails(new QueryError(0, "40001", "change conflicts with another transaction, please retry: (OC000)", null, null, null, QueryErrorKind.Conflict))
            : FakeQueryExecutorFactory.Rows(OrderColumns, ["paid", 1L]);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT status, count(*) FROM sales.orders GROUP BY status");

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.True(tab.Run!.IsConflict);
        Assert.Equal("Conflict", tab.Run.ErrorTitle);
        Assert.True(Execution.IsTelemetryWarning);
        var retry = tab.Run.Fixes.First(f => f.Fix.Kind == FixKind.Retry);

        await Execution.ApplyFixCommand.ExecuteAsync(retry);
        await Finish();

        Assert.Equal(2, _h.Executors.Requests.Count);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    }

    [Fact]
    public async Task Cancel_stops_the_run_and_history_records_it()
    {
        _h.Executors.Gate = new TaskCompletionSource();
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT pg_sleep(60)");
        Execution.RunCommand.Execute(null);
        Assert.True(Execution.CancelCommand.CanExecute(null));
        Assert.False(Execution.RunCommand.CanExecute(null));

        Execution.CancelCommand.Execute(null);
        await Finish();

        Assert.Equal(RunState.Cancelled, tab.Run!.State);
        Assert.StartsWith("Cancelled · ", Execution.TelemetryText, StringComparison.Ordinal);
        Assert.Equal(1, Main.ResultsTabIndex);
        Assert.False(Execution.CancelCommand.CanExecute(null));
        Assert.Equal(QueryOutcome.Cancelled, Assert.Single(Execution.History).Entry.Outcome);
    }

    [Fact]
    public async Task Explain_shows_the_plan()
    {
        _h.Executors.Respond = r => r.Mode == QueryMode.Explain
            ? FakeQueryExecutorFactory.Rows([new ResultColumn("QUERY PLAN", "text", ResultValueKind.Text)], ["Aggregate (rows=1)"], ["  ->  Full Scan on orders"])
            : throw new InvalidOperationException();
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT count(*) FROM sales.orders");

        Execution.ExplainCommand.Execute(null);
        Assert.Equal(2, Main.ResultsTabIndex);
        await Finish();

        Assert.Equal(QueryMode.Explain, Assert.Single(_h.Executors.Requests).Mode);
        Assert.Equal("Aggregate (rows=1)\n  ->  Full Scan on orders", tab.Run!.PlanText);
        Assert.Equal(2, Main.ResultsTabIndex);
        Assert.Equal("EXPLAIN ANALYZE · 0 ms", Execution.TelemetryText);
    }

    [Fact]
    public async Task Explain_takes_one_statement()
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1; SELECT 2;");
        tab.SelectionStart = 0;
        tab.SelectionLength = tab.Sql.Length;

        Execution.ExplainCommand.Execute(null);

        Assert.Empty(_h.Executors.Requests);
        Assert.StartsWith("Explain runs one statement.", Execution.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_elapsed_time_ticks_and_turns_slow_after_two_seconds()
    {
        _h.Executors.Gate = new TaskCompletionSource();
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        Execution.RunCommand.Execute(null);

        _h.Time.Advance(TimeSpan.FromMilliseconds(1250));
        Execution.Tick();
        Assert.Equal("Running 1.2 s", Execution.TelemetryText);
        Assert.False(Execution.ShowSlow);

        _h.Time.Advance(TimeSpan.FromSeconds(1));
        Execution.Tick();
        Assert.True(Execution.ShowSlow);

        _h.Executors.Gate.SetResult();
        await Finish();
        Assert.False(Execution.ShowSlow);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    }

    [Fact]
    public async Task An_auth_failure_shows_as_an_error()
    {
        _h.Executors.Failure = new AuthException(AuthFailureKind.SsoExpired, "SsoTokenExpired", "The SSO session for profile 'acme-prod' has expired.");
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(RunState.Failed, tab.Run!.State);
        Assert.Equal("The SSO session for profile 'acme-prod' has expired.", tab.Run.ErrorMessage);
    }

    [Fact]
    public async Task Runs_are_recorded_in_the_connections_history_and_open_in_a_new_tab()
    {
        await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        Execution.RunCommand.Execute(null);
        await Finish();

        var item = Assert.Single(Execution.History);
        Assert.Equal("SELECT 1", item.Entry.Sql);
        Assert.Equal(QueryOutcome.Succeeded, item.Entry.Outcome);
        await _ui.UntilAsync(() => _h.History.LoadAsync(item.Entry.ConnectionId, Ct).GetAwaiter().GetResult().Count == 1);

        var before = Main.Queries.Tabs.Count;
        Execution.OpenHistoryCommand.Execute(item);
        Assert.Equal(before + 1, Main.Queries.Tabs.Count);
        Assert.Equal("SELECT 1", Main.Queries.Selected!.Sql);
    }

    [Fact]
    public async Task History_loads_for_the_active_connection_and_clears()
    {
        var connection = Sample.Connection("orders-dev", EnvironmentKind.Dev);
        await _h.History.AppendAsync(new QueryHistoryEntry(connection.Id, Sample.Now, "SELECT 42", QueryOutcome.Failed, TimeSpan.FromMilliseconds(12), null, "42P01"), Ct);
        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items[0].ActivateCommand.Execute(null);
        await _ui.UntilAsync(() => Execution.HasHistory);

        var item = Assert.Single(Execution.History);
        Assert.Equal("Error 42P01 · 12 ms", item.Summary);
        Assert.Equal("History · orders-dev", Execution.HistoryCaption);

        await Execution.ClearHistoryCommand.ExecuteAsync(null);
        Assert.False(Execution.HasHistory);
        Assert.Empty(await _h.History.LoadAsync(connection.Id, Ct));
    }

    [Fact]
    public async Task Switching_connections_lets_a_running_query_finish_on_its_own_executor()
    {
        _h.Executors.Gate = new TaskCompletionSource();
        _h.Store.Saved.Add(Sample.Connection("orders-staging", EnvironmentKind.Staging));
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        Execution.RunCommand.Execute(null);
        var first = _h.Executors.Last!;

        Main.Connections.Activate(Main.Connections.Items.First(i => i.Connection.Name == "orders-staging"));
        _ui.Drain();
        Assert.False(first.Disposed);

        _h.Executors.Gate.SetResult();
        await Finish();
        await _ui.UntilAsync(() => first.Disposed);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    }

    [Fact]
    public async Task A_tab_with_no_connection_runs_on_the_active_one()
    {
        var connection = Sample.Connection("orders-dev", EnvironmentKind.Dev);
        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items[0].ActivateCommand.Execute(null);
        _ui.Drain();
        var tab = Main.Queries.NewTab(null);
        Own();
        tab.Sql = "SELECT 1";

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(connection.Id, tab.Connection!.Id);
        Assert.Single(_h.Executors.Requests);
    }

    [Fact]
    public async Task The_toolbar_shows_the_connection_and_role()
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "SELECT 1");

        Assert.Equal("orders-prod · admin", Execution.ContextText);
        Assert.Equal(EnvironmentKind.Prod, Execution.ContextEnvironment);
        Assert.True(Execution.IsReadOnlyContext);
    }

    private async Task<QueryTabViewModel> OpenTab(string name, EnvironmentKind env, string sql, bool? readOnly = null)
    {
        var connection = Sample.Connection(name, env);
        if (readOnly is { } ro)
        {
            connection = connection with { ReadOnly = ro };
        }

        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items.First(i => i.Connection.Id == connection.Id).ActivateCommand.Execute(null);
        _ui.Drain();
        var tab = Main.Queries.NewTab(connection);
        Own();
        tab.Sql = sql;
        tab.CaretOffset = 0;
        return tab;
    }

    /// <summary>Waits for the run on the thread pool, then drains its posted completion.</summary>
    private async Task Finish()
    {
        await _ui.UntilAsync(() => Execution.LastRun.IsCompleted);
        _ui.Drain();
        Own();
    }

    /// <summary>
    /// AvaloniaEdit documents belong to the thread that made them. The app touches them only on the UI thread; a test
    /// can resume on another thread after an await, so it takes the documents over before using them.
    /// </summary>
    private void Own()
    {
        foreach (var tab in Main.Queries.Tabs)
        {
            OwnerThread.SetValue(tab.Document, Thread.CurrentThread);
        }
    }

    // SetOwnerThread may only be called by the current owner, so the owner field is set directly.
    private static readonly System.Reflection.FieldInfo OwnerThread =
        typeof(AvaloniaEdit.Document.TextDocument)
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(Thread));
}
