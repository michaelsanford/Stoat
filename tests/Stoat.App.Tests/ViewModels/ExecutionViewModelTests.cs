using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Core.History;
using Stoat.Core.Sql;

namespace Stoat.App.Tests.ViewModels;

/// <summary>
/// Run, Explain and Cancel; the read-only refusal and PROD guard; errors, fixes and history. Each test runs on one
/// thread, as the UI does: AvaloniaEdit documents may only be touched by the thread that made them.
/// </summary>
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
    public Task Runs_the_statement_at_the_caret_and_shows_its_rows() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task A_truncated_result_turns_the_telemetry_and_footer_to_warning() => OneThread.Run(async () =>
    {
        _h.Executors.Respond = _ => new QueryBatchResult(
            [
                new StatementResult(0, OrderColumns, [["paid", 3L]], "SELECT 1", null, true, TimeSpan.FromMilliseconds(4), [], SizeLimited: true),
                new StatementResult(1, OrderColumns, [["pending", 1L]], "SELECT 1", null, false, TimeSpan.FromMilliseconds(2), []),
            ],
            null);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1; SELECT 2;");
        tab.SelectionStart = 0;
        tab.SelectionLength = tab.Sql.Length;

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.True(tab.Run!.IsTruncated);
        Assert.True(Execution.IsTelemetryWarning);
        Assert.False(Execution.IsTelemetryOk);
        Assert.Contains(" · truncated · ", Execution.TelemetryText, StringComparison.Ordinal);
        Assert.All(tab.Run.ResultSets, s => Assert.True(s.IsRunTruncated));
        Assert.EndsWith("another result of this run is truncated", Execution.ResultSet!.CountText, StringComparison.Ordinal);

        // A run that read every row stays OK.
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(OrderColumns, ["paid", 3L]);
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.True(Execution.IsTelemetryOk);
        Assert.False(Execution.IsTelemetryWarning);
        Assert.False(Execution.ResultSet!.IsRunTruncated);
    });

    [Fact]
    public Task A_selection_runs_every_statement_in_it_as_one_batch() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1; SELECT 2; SELECT 3;");
        tab.SelectionStart = 0;
        tab.SelectionLength = "SELECT 1; SELECT 2;".Length;

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(["SELECT 1", "SELECT 2"], Assert.Single(_h.Executors.Requests).Statements);
        Assert.Equal(2, Execution.Current!.ResultSets.Count);
        Assert.True(Execution.Current.HasManyResultSets);
    });

    [Fact]
    public Task Nothing_to_run_says_so() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "-- just a comment");

        Execution.RunCommand.Execute(null);

        Assert.Empty(_h.Executors.Requests);
        Assert.StartsWith("Nothing to run.", Execution.Notice, StringComparison.Ordinal);
        Assert.Null(tab.Run);
    });

    private List<string> PaletteTitles()
    {
        Main.Palette.Open();
        return [.. Main.Palette.Rows.OfType<PaletteCommandRow>().Select(r => r.Title)];
    }

    [Fact]
    public Task The_palette_lists_run_export_and_copy_only_when_they_apply() => OneThread.Run(async () =>
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(OrderColumns, ["paid", 3L], ["pending", 1L]);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT status, count(*) FROM sales.orders GROUP BY status");

        var before = PaletteTitles();
        Assert.Contains("Run", before);
        Assert.Contains("Explain", before);
        Assert.Contains("Delete connection", before);
        Assert.Contains("Re-read AWS files", before);
        Assert.DoesNotContain("Cancel", before);
        Assert.DoesNotContain("Export CSV", before);
        Assert.DoesNotContain("Copy cell", before);
        Assert.DoesNotContain("Clear history", before);
        Main.Palette.Close();

        Main.Palette.Open();
        Main.Palette.Rows.OfType<PaletteCommandRow>().Single(r => r.Title == "Run").Command.Run();
        Main.Palette.Close();
        Assert.True(Execution.IsRunning);
        Assert.Contains("Cancel", PaletteTitles());
        Assert.DoesNotContain("Run", PaletteTitles());
        Main.Palette.Close();
        await Finish();

        Execution.ResultSet!.Select(0, 0);
        var after = PaletteTitles();
        Assert.Contains("Export CSV", after);
        Assert.Contains("Export JSON", after);
        Assert.Contains("Export Markdown", after);
        Assert.Contains("Copy cell", after);
        Assert.Contains("Clear history", after);
        Assert.DoesNotContain("Cancel", after);

        Main.Palette.Rows.OfType<PaletteCommandRow>().Single(r => r.Title == "Clear history").Command.Run();
        Assert.Equal((int)ResultsTab.History, Main.ResultsTabIndex);
        Assert.True(Execution.IsConfirmingClearHistory);
        Assert.NotNull(tab);
    });

    [Fact]
    public Task The_palette_deletes_the_active_connection_with_the_inline_confirmation() => OneThread.Run(async () =>
    {
        await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        var focused = 0;
        Main.FocusExplorerRequested += (_, _) => focused++;

        Main.Palette.Open();
        Main.Palette.Rows.OfType<PaletteCommandRow>().Single(r => r.Title == "Delete connection").Command.Run();

        Assert.True(Main.Connections.Active!.IsConfirmingDelete);
        Assert.Equal(1, focused);
        Assert.Single(Main.Connections.Items);
    });

    [Fact]
    public Task A_notice_about_a_missing_connection_offers_to_choose_one() => OneThread.Run(async () =>
    {
        await Main.InitializeAsync(Ct);
        var tab = Main.Queries.NewTab(null);
        tab.Sql = "SELECT 1";
        var profiles = 0;
        Main.FocusProfilesRequested += (_, _) => profiles++;

        Execution.RunCommand.Execute(null);
        Assert.Equal("Choose a connection first.", Execution.Notice);
        Assert.True(Execution.NoticeOffersChoose);

        Execution.ChooseConnectionCommand.Execute(null);
        Assert.False(Execution.HasNotice);
        Assert.False(Execution.NoticeOffersChoose);
        Assert.Equal(1, profiles); // Nothing saved yet: the profile list is the way in.
    });

    [Fact]
    public Task A_write_on_a_read_only_connection_is_refused_before_it_runs() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task A_write_on_prod_waits_for_the_connection_name_typed_exactly() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task Dismissing_the_guard_runs_nothing() => OneThread.Run(async () =>
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "DELETE FROM sales.orders", readOnly: false);
        Execution.RunCommand.Execute(null);

        Execution.Guard!.DismissCommand.Execute(null);

        Assert.Null(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
        Assert.True(Execution.CanRun);
    });

    [Fact]
    public Task Explain_of_a_write_on_prod_is_guarded_too() => OneThread.Run(async () =>
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "EXPLAIN ANALYZE DELETE FROM sales.orders", readOnly: false);

        Execution.RunCommand.Execute(null);

        Assert.NotNull(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
    });

    [Fact]
    public Task Reads_on_prod_run_without_the_guard() => OneThread.Run(async () =>
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "SELECT * FROM sales.orders", readOnly: false);

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Null(Execution.Guard);
        Assert.True(Assert.Single(_h.Executors.Requests).ReadOnlyTransaction);
    });

    [Fact]
    public Task Reads_on_dev_run_without_a_read_only_transaction() => OneThread.Run(async () =>
    {
        await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT nextval('s')", readOnly: false);

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.False(Assert.Single(_h.Executors.Requests).ReadOnlyTransaction);
    });

    [Fact]
    public Task A_write_the_server_finds_on_prod_waits_for_the_connection_name() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "SELECT nextval('sales.order_ids')", readOnly: false);
        _h.Executors.Respond = request => request.ReadOnlyTransaction
            ? FakeQueryExecutorFactory.Fails(new QueryError(0, "25006", "cannot execute nextval() in a read-only transaction", null, null, null, QueryErrorKind.ReadOnly))
            : FakeQueryExecutorFactory.Rows(OrderColumns, ["x", 1L]);

        Execution.RunCommand.Execute(null);
        await Finish();

        var guard = Assert.IsType<WriteGuardViewModel>(Execution.Guard);
        Assert.True(guard.ServerDetected);
        Assert.Contains("nothing was kept", guard.Title, StringComparison.Ordinal);
        Assert.Equal(RunState.Cancelled, tab.Run!.State);
        Assert.Empty(Execution.History);

        guard.Typed = "orders-prod";
        guard.ConfirmCommand.Execute(null);
        await Finish();

        Assert.Equal([true, false], _h.Executors.Requests.Select(r => r.ReadOnlyTransaction));
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    });

    [Fact]
    public Task Transaction_control_on_prod_is_confirmed_up_front() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "BEGIN; SELECT 1; COMMIT;", readOnly: false);
        tab.SelectionStart = 0;
        tab.SelectionLength = tab.Sql.Length;

        Execution.RunCommand.Execute(null);

        Assert.NotNull(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
    });

    [Fact]
    public Task An_error_points_at_its_line_and_column_and_offers_a_fix() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task Copy_error_copies_the_message_sqlstate_position_and_line() => OneThread.Run(async () =>
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "42601", "syntax error at or near \"FORM\"", null, null, 18, QueryErrorKind.Syntax));
        await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT id, total\nFORM sales.orders");
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.Equal("Copy error", Execution.CopyErrorLabel);

        await Execution.CopyErrorCommand.ExecuteAsync(null);

        Assert.Equal("Copied", Execution.CopyErrorLabel);
        Assert.Equal(
            string.Join(Environment.NewLine, "syntax error at or near \"FORM\"", "SQLSTATE 42601 · line 2, column 1", "Statement: FORM sales.orders"),
            _h.Clipboard.Text);

        _h.Clipboard.Fails = true;
        await Execution.CopyErrorCommand.ExecuteAsync(null);
        Assert.Equal("Copy failed", Execution.CopyErrorLabel);

        // A new run resets the label.
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.Equal("Copy error", Execution.CopyErrorLabel);
    });

    [Fact]
    public Task Copy_error_masks_credentials_in_the_statement_line() => OneThread.Run(async () =>
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "42710", "role \"x\" already exists", null, null, null, QueryErrorKind.Other));
        await OpenTab("orders-dev", EnvironmentKind.Dev, "CREATE ROLE x LOGIN PASSWORD 'hunter2-secret'");
        Execution.RunCommand.Execute(null);
        await Finish();

        await Execution.CopyErrorCommand.ExecuteAsync(null);

        Assert.DoesNotContain("hunter2-secret", _h.Clipboard.Text, StringComparison.Ordinal);
        Assert.Contains("Statement: CREATE ROLE x LOGIN PASSWORD", _h.Clipboard.Text, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_fix_is_not_applied_once_the_text_has_changed() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task A_conflict_is_a_warning_and_retry_runs_it_again() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task Cancel_stops_the_run_and_history_records_it() => OneThread.Run(async () =>
    {
        _h.Executors.Gate = new TaskCompletionSource();
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT pg_sleep(60)");
        Execution.RunCommand.Execute(null);
        Assert.True(Execution.CancelCommand.CanExecute(null));
        Assert.False(Execution.RunCommand.CanExecute(null));

        Execution.CancelCommand.Execute(null);
        await Finish();

        Assert.Equal(RunState.Cancelled, tab.Run!.State);
        Assert.False(Execution.IsCancelling);
        Assert.StartsWith("Cancelled · ", Execution.TelemetryText, StringComparison.Ordinal);
        Assert.Equal(1, Main.ResultsTabIndex);
        Assert.False(Execution.CancelCommand.CanExecute(null));
        Assert.Equal(QueryOutcome.Cancelled, Assert.Single(Execution.History).Entry.Outcome);
    });

    [Fact]
    public Task Cancel_says_cancelling_and_is_disabled_until_the_run_returns() => OneThread.Run(async () =>
    {
        // The fake honours cancellation only once the gate opens, as DSQL returns about 2 s after a cancel.
        var gate = new TaskCompletionSource();
        _h.Executors.Respond = _ =>
        {
            gate.Task.GetAwaiter().GetResult();
            throw new OperationCanceledException();
        };
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT pg_sleep(60)");
        Execution.RunCommand.Execute(null);
        _h.Time.Advance(TimeSpan.FromSeconds(3));
        Execution.Tick();
        var changed = new List<string?>();
        Execution.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Execution.CancelCommand.Execute(null);

        Assert.True(Execution.IsRunning);
        Assert.True(Execution.IsCancelling);
        Assert.Equal("Cancelling…", Execution.TelemetryText);
        Assert.Equal("Cancelling. This can take a few seconds.", tab.Run!.SlowText);
        Assert.False(Execution.CanCancel);
        Assert.False(Execution.CancelCommand.CanExecute(null));
        Assert.Contains(nameof(ExecutionViewModel.TelemetryText), changed);
        Assert.Contains(nameof(ExecutionViewModel.CanCancel), changed);

        // The clock keeps ticking, but the telemetry keeps saying so.
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        Execution.Tick();
        Assert.Equal("Cancelling…", Execution.TelemetryText);

        gate.SetResult();
        await Finish();
        Assert.Equal(RunState.Cancelled, tab.Run.State);
        Assert.False(Execution.IsCancelling);
        Assert.False(Execution.CancelCommand.CanExecute(null));
        Assert.True(Execution.RunCommand.CanExecute(null));
    });

    [Fact]
    public Task A_session_set_notes_once_per_tab_that_settings_may_not_persist() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SET search_path = sales");

        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.Contains(tab.Run!.Outcomes, o => o.Text == QueryRunViewModel.SessionSettingNote);

        // Once per tab.
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.DoesNotContain(tab.Run!.Outcomes, o => o.Text == QueryRunViewModel.SessionSettingNote);

        // Another tab gets it once too.
        var other = Main.Queries.NewTab(tab.Connection);
        other.Sql = "set statement_timeout = 0";
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.Contains(other.Run!.Outcomes, o => o.Text == QueryRunViewModel.SessionSettingNote);
    });

    [Theory]
    [InlineData("SET LOCAL search_path = sales")]
    [InlineData("SET TRANSACTION READ ONLY")]
    [InlineData("SET CONSTRAINTS ALL DEFERRED")]
    [InlineData("BEGIN; SET search_path = sales; SELECT 1; ROLLBACK;")]
    [InlineData("RESET search_path")]
    [InlineData("SELECT set_config('search_path', 'sales', true)")]
    public Task Transaction_scoped_settings_get_no_note(string sql) => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, sql);
        tab.SelectionStart = 0;
        tab.SelectionLength = sql.Length;

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(RunState.Succeeded, tab.Run!.State);
        Assert.DoesNotContain(tab.Run.Outcomes, o => o.Text == QueryRunViewModel.SessionSettingNote);
    });

    [Theory]
    [InlineData("BEGIN; SELECT 1; COMMIT; SET search_path = sales;")]
    [InlineData("BEGIN; SET search_path = sales; SELECT 1; COMMIT;")]
    public Task A_set_that_lasts_for_the_session_gets_the_note(string sql) => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, sql);
        tab.SelectionStart = 0;
        tab.SelectionLength = sql.Length;

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Contains(tab.Run!.Outcomes, o => o.Text == QueryRunViewModel.SessionSettingNote);
    });

    [Fact]
    public Task Explain_shows_the_plan() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task Explain_takes_one_statement() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1; SELECT 2;");
        tab.SelectionStart = 0;
        tab.SelectionLength = tab.Sql.Length;

        Execution.ExplainCommand.Execute(null);

        Assert.Empty(_h.Executors.Requests);
        Assert.StartsWith("Explain runs one statement.", Execution.Notice, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_elapsed_time_ticks_and_turns_slow_after_two_seconds() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task An_auth_failure_shows_as_an_error() => OneThread.Run(async () =>
    {
        _h.Executors.Failure = new AuthException(AuthFailureKind.SsoExpired, "SsoTokenExpired", "The SSO session for profile 'acme-prod' has expired.");
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(RunState.Failed, tab.Run!.State);
        Assert.Equal("The SSO session for profile 'acme-prod' has expired.", tab.Run.ErrorMessage);
        Assert.Equal(QueryErrorKind.Auth, tab.Run.Error!.Kind);
        Assert.StartsWith("The AWS SSO session", tab.Run.Hint, StringComparison.Ordinal);
        var signIn = Assert.Single(tab.Run.Fixes);
        Assert.Equal(FixKind.SignIn, signIn.Fix.Kind);
        Assert.Equal("Sign in with AWS SSO", signIn.Label);

        await Execution.ApplyFixCommand.ExecuteAsync(signIn);
        await _ui.UntilAsync(() => _h.Sso.Profiles.Count == 1);
        Assert.Equal("acme-prod", _h.Sso.Profiles[0]);
        Main.Auth.CancelSignInCommand.Execute(null);
    });

    [Fact]
    public Task Another_auth_failure_offers_refresh_token() => OneThread.Run(async () =>
    {
        _h.Executors.Failure = new AuthException(AuthFailureKind.Unknown, "ExpiredToken", "The security token included in the request is expired.");
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(QueryErrorKind.Auth, tab.Run!.Error!.Kind);
        var refresh = Assert.Single(tab.Run.Fixes);
        Assert.Equal(FixKind.RefreshToken, refresh.Fix.Kind);
        Assert.Equal("Refresh token", refresh.Label);

        await Execution.ApplyFixCommand.ExecuteAsync(refresh);
        await _ui.UntilAsync(() => _h.Sessions.Last!.RefreshCount == 1 && !Main.Auth.IsBusy);
    });

    [Fact]
    public Task A_signed_out_connection_does_not_send_runs_and_offers_sign_in() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        var session = _h.Sessions.Last!;
        session.Set(new TokenStatus(TokenState.SsoExpired, Sample.Now.AddMinutes(5), null));
        _ui.Drain();

        Execution.RunCommand.Execute(null);

        Assert.Empty(_h.Executors.Requests);
        Assert.False(Execution.IsRunning);
        Assert.True(tab.HasError);
        Assert.Equal(RunState.Failed, tab.Run!.State);
        Assert.Equal(QueryErrorKind.Auth, tab.Run.Error!.Kind);
        Assert.Equal(FixKind.SignIn, Assert.Single(tab.Run.Fixes).Fix.Kind);
        Assert.Equal(1, Main.ResultsTabIndex);
        Assert.Empty(Execution.History);

        // Signed in again: the next run goes out.
        session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(15), null));
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.Single(_h.Executors.Requests);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    });

    [Fact]
    public Task A_signed_out_prod_write_is_blocked_before_the_guard() => OneThread.Run(async () =>
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "UPDATE sales.orders SET status = 'x'", readOnly: false);
        _h.Sessions.Last!.Set(new TokenStatus(TokenState.SsoExpired, null, null));

        Execution.RunCommand.Execute(null);

        Assert.Null(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
        Assert.Equal(QueryErrorKind.Auth, Execution.Current!.Error!.Kind);
    });

    [Theory]
    [InlineData(TokenState.None)]
    [InlineData(TokenState.Expired)]
    [InlineData(TokenState.Expiring)]
    [InlineData(TokenState.Refreshing)]
    public Task Other_token_states_still_run(TokenState state) => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        _h.Sessions.Last!.Set(new TokenStatus(state, null, null));

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Single(_h.Executors.Requests);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
    });

    [Fact]
    public Task Runs_are_recorded_in_the_connections_history_and_open_in_a_new_tab() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task Prod_runs_are_listed_but_not_saved_unless_the_setting_allows_it() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "SELECT 1");
        Execution.RunCommand.Execute(null);
        await Finish();

        var item = Assert.Single(Execution.History);
        Assert.Empty(await _h.History.LoadAsync(item.Entry.ConnectionId, Ct));

        _h.Get<Stoat.App.Services.SettingsService>().Update(s => s with { SaveProdHistory = true });
        Execution.RunCommand.Execute(null);
        await Finish();
        await _ui.UntilAsync(() => _h.History.LoadAsync(item.Entry.ConnectionId, Ct).GetAwaiter().GetResult().Count == 1);

        _h.Get<Stoat.App.Services.SettingsService>().Update(s => s with { SaveHistory = false });
        Execution.RunCommand.Execute(null);
        await Finish();
        Assert.Equal(3, Execution.History.Count);
        Assert.Single(await _h.History.LoadAsync(item.Entry.ConnectionId, Ct));
        Assert.NotNull(tab.Run);
    });

    [Fact]
    public Task History_loads_for_the_active_connection_and_clears() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task Clear_history_asks_inline_before_deleting() => OneThread.Run(async () =>
    {
        var connection = Sample.Connection("orders-dev", EnvironmentKind.Dev);
        await _h.History.AppendAsync(new QueryHistoryEntry(connection.Id, Sample.Now, "SELECT 42", QueryOutcome.Failed, TimeSpan.FromMilliseconds(12), null, "42P01"), Ct);
        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items[0].ActivateCommand.Execute(null);
        await _ui.UntilAsync(() => Execution.HasHistory);

        Execution.RequestClearHistoryCommand.Execute(null);
        Assert.True(Execution.IsConfirmingClearHistory);
        Assert.True(Execution.HasHistory);
        Assert.Single(await _h.History.LoadAsync(connection.Id, Ct));

        Execution.CancelClearHistoryCommand.Execute(null);
        Assert.False(Execution.IsConfirmingClearHistory);
        Assert.True(Execution.HasHistory);

        Execution.RequestClearHistoryCommand.Execute(null);
        await Execution.ConfirmClearHistoryCommand.ExecuteAsync(null);
        Assert.False(Execution.IsConfirmingClearHistory);
        Assert.False(Execution.HasHistory);
        Assert.Empty(await _h.History.LoadAsync(connection.Id, Ct));
    });

    [Fact]
    public Task Switching_connections_lets_a_running_query_finish_on_its_own_executor() => OneThread.Run(async () =>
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
    });

    [Fact]
    public Task A_tab_with_no_connection_runs_on_the_active_one() => OneThread.Run(async () =>
    {
        var connection = Sample.Connection("orders-dev", EnvironmentKind.Dev);
        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items[0].ActivateCommand.Execute(null);
        _ui.Drain();
        var tab = Main.Queries.NewTab(null);
        tab.Sql = "SELECT 1";

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal(connection.Id, tab.Connection!.Id);
        Assert.Single(_h.Executors.Requests);
    });

    [Fact]
    public Task The_toolbar_shows_the_connection_and_role() => OneThread.Run(async () =>
    {
        await OpenTab("orders-prod", EnvironmentKind.Prod, "SELECT 1");

        Assert.Equal("orders-prod · admin", Execution.ContextText);
        Assert.Equal(EnvironmentKind.Prod, Execution.ContextEnvironment);
        Assert.True(Execution.IsReadOnlyContext);
    });

    [Fact]
    public Task Editing_connection_updates_open_tabs_and_dismisses_stale_guard() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "DELETE FROM sales.orders", readOnly: false);
        Execution.RunCommand.Execute(null);
        Assert.NotNull(Execution.Guard);

        Main.Execution.EditConnectionCommand.Execute(null);
        Assert.NotNull(Main.Dialog);
        Main.Dialog!.ReadOnly = true;
        Main.Dialog.SaveCommand.Execute(null);
        await Main.DialogTask;

        Assert.Null(Execution.Guard);
        Assert.True(tab.Connection!.ReadOnly);
        Assert.True(Execution.IsReadOnlyContext);

        Execution.RunCommand.Execute(null);
        Assert.True(Execution.HasNotice);
        Assert.Empty(_h.Executors.Requests);
    });

    [Fact]
    public Task Retry_fix_enforces_read_only_and_may_write_guards() => OneThread.Run(async () =>
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "40001", "serialization failure", null, null, null, QueryErrorKind.Conflict));
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "DO $$ BEGIN END $$", readOnly: false);

        Execution.RunCommand.Execute(null);
        var guard = Assert.IsType<WriteGuardViewModel>(Execution.Guard);
        guard.Typed = "orders-prod";
        guard.ConfirmCommand.Execute(null);
        await Finish();

        Assert.Equal(RunState.Failed, tab.Run!.State);
        var retry = Assert.Single(tab.Run.Fixes, f => f.Fix.Kind == FixKind.Retry);

        // Retrying a MayWrite statement (DO/CALL/EXECUTE) must trigger the write guard again.
        await Execution.ApplyFixCommand.ExecuteAsync(retry);
        Assert.IsType<WriteGuardViewModel>(Execution.Guard);
        Assert.Single(_h.Executors.Requests);
    });

    [Fact]
    public Task Unexpected_executor_exception_fails_cleanly_without_wedging_tab() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        _h.Executors.Failure = new InvalidOperationException("unexpected driver failure");

        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.False(tab.IsRunning);
        Assert.True(tab.HasError);
        Assert.Equal(RunState.Failed, tab.Run!.State);
        Assert.Contains("unexpected driver failure", tab.Run.ErrorMessage, StringComparison.Ordinal);
        Assert.True(Execution.CanRun);
    });

    [Fact]
    public Task Closing_a_running_tab_cancels_the_query() => OneThread.Run(async () =>
    {
        _h.Executors.Gate = new TaskCompletionSource();
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        tab.MarkSaved(null);

        Execution.RunCommand.Execute(null);
        Assert.True(tab.IsRunning);

        Main.Queries.CloseCommand.Execute(tab);
        await Finish();

        Assert.Equal(RunState.Cancelled, tab.Run!.State);
        Assert.False(Execution.IsRunning);
    });

    [Fact]
    public Task Modal_dialog_blocks_tab_and_format_shortcuts() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "select   1");
        tab.MarkSaved(null);
        Main.OpenSettings();
        Assert.True(Main.IsDialogOpen);

        Main.CloseTabCommand.Execute(null);
        Main.FormatCommand.Execute(null);
        Assert.Single(Main.Queries.Tabs);
        Assert.Equal("select   1", tab.Sql);
    });

    [Fact]
    public Task Closing_guarded_tab_and_clearing_tabs_dismiss_guards_and_cancel_runs() => OneThread.Run(async () =>
    {
        var tab1 = await OpenTab("orders-prod", EnvironmentKind.Prod, "DELETE FROM orders", readOnly: false);
        tab1.MarkSaved(null);

        Execution.RunCommand.Execute(null);
        Assert.NotNull(Execution.Guard);

        Main.Queries.CloseCommand.Execute(tab1);
        Assert.Null(Execution.Guard);

        _h.Executors.Gate = new TaskCompletionSource();
        var tab2 = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1");
        tab2.MarkSaved(null);
        Execution.RunCommand.Execute(null);
        Assert.True(Execution.IsRunning);

        Main.Queries.Tabs.Clear();
        await Finish();
        Assert.False(Execution.IsRunning);
        Assert.Equal(RunState.Cancelled, tab2.Run!.State);
    });

    [Fact]
    public Task Host_mismatch_and_object_disposed_executor_fail_cleanly() => OneThread.Run(async () =>
    {
        var tabA = await OpenTab("a-dev", EnvironmentKind.Dev, "SELECT 1");
        var connB = Sample.Connection("b-dev", EnvironmentKind.Dev);
        var tabB = Main.Queries.NewTab(connB);
        tabB.Sql = "SELECT 2";

        // tabB's connection is not the active QueryHost connection.
        Execution.RunCommand.Execute(null);
        Assert.True(Execution.HasNotice);
        Assert.Empty(_h.Executors.Requests);

        // ObjectDisposedException from executor shows a clean connection-closed error without wedging.
        Main.Queries.Selected = tabA;
        _h.Executors.Failure = new ObjectDisposedException("DsqlQueryExecutor");
        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.False(tabA.IsRunning);
        Assert.Equal(RunState.Failed, tabA.Run!.State);
        Assert.Equal("The connection closed while the statement was running.", tabA.Run.ErrorMessage);
    });

    [Fact]
    public Task History_io_failures_never_fail_execution_load_or_clear() => OneThread.Run(async () =>
    {
        var connection = Sample.Connection("orders-dev", EnvironmentKind.Dev);
        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items[0].ActivateCommand.Execute(null);
        _ui.Drain();

        var failingHistory = new FailingQueryHistoryStore();
        using var exec = new ExecutionViewModel(
            Main.Queries,
            Main.Connections,
            _h.Get<Stoat.Core.Schema.SchemaCatalogs>(),
            failingHistory,
            _h.Exports,
            _h.Clipboard,
            _h.Browser,
            _h.Get<Stoat.App.Services.SettingsService>(),
            _h.Time,
            _ui);
        exec.SetHost(new Stoat.App.Services.QueryHost(_h.Sessions.Created[^1], _h.Executors.Create(_h.Sessions.Created[^1])));

        var tab = Main.Queries.NewTab(connection);
        tab.Sql = "SELECT 1";
        exec.RunCommand.Execute(null);
        await _ui.UntilAsync(() => exec.LastRun.IsCompleted);
        _ui.Drain();

        Assert.Equal(RunState.Succeeded, tab.Run!.State);
        await exec.ClearHistoryCommand.ExecuteAsync(null);
    });

    [Fact]
    public Task ApplyFix_handles_goto_line_edit_connection_show_table_and_https_only_docs() => OneThread.Run(async () =>
    {
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT 1;\nSELECT * FROM bad_table;");
        tab.CaretOffset = tab.Sql.IndexOf("bad_table", StringComparison.Ordinal);

        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "42P01", "relation \"bad_table\" does not exist", null, null, 15, QueryErrorKind.UndefinedObject));
        Execution.RunCommand.Execute(null);
        await Finish();

        var run = tab.Run!;
        await Execution.ApplyFixCommand.ExecuteAsync(new FixButton(new ErrorFix(FixKind.GoToLine, "Go"), false));
        Assert.Equal(run.ErrorOffset, tab.SelectionStart);

        // Editing text forces GoToLine down the line/column fallback path.
        tab.Sql = "SELECT 1;\nSELECT * FROM other_table;";
        await Execution.ApplyFixCommand.ExecuteAsync(new FixButton(new ErrorFix(FixKind.GoToLine, "Go"), false));
        Assert.True(tab.CaretOffset > 0);

        ConnectionProfile? edited = null;
        string? shownTable = null;
        Execution.EditConnectionRequested += (_, c) => edited = c;
        Execution.ShowTableRequested += (_, t) => shownTable = t;

        await Execution.ApplyFixCommand.ExecuteAsync(new FixButton(new ErrorFix(FixKind.EditConnection, "Edit"), false));
        await Execution.ApplyFixCommand.ExecuteAsync(new FixButton(new ErrorFix(FixKind.ShowTable, "Show", Target: "public.orders"), false));
        await Execution.ApplyFixCommand.ExecuteAsync(new FixButton(new ErrorFix(FixKind.Docs, "Unsafe", Target: "http://example.com/docs"), false));
        await Execution.ApplyFixCommand.ExecuteAsync(new FixButton(new ErrorFix(FixKind.Docs, "Docs", Target: "https://docs.aws.amazon.com/aurora-dsql/"), false));

        Assert.Equal(tab.Connection, edited);
        Assert.Equal("public.orders", shownTable);
        var opened = Assert.Single(_h.Browser.Opened);
        Assert.Equal("https://docs.aws.amazon.com/aurora-dsql/", opened.AbsoluteUri);
    });

    [Fact]
    public Task History_append_faults_of_any_kind_are_traced_not_raised() => OneThread.Run(async () =>
    {
        using var trace = new HistoryTrace();
        var connection = Sample.Connection("orders-dev", EnvironmentKind.Dev);
        _h.Store.Saved.Add(connection);
        await Main.InitializeAsync(Ct);
        Main.Connections.Items[0].ActivateCommand.Execute(null);
        _ui.Drain();

        using var exec = new ExecutionViewModel(
            Main.Queries,
            Main.Connections,
            _h.Get<Stoat.Core.Schema.SchemaCatalogs>(),
            new FailingQueryHistoryStore(new InvalidOperationException("secret SQL text")),
            _h.Exports,
            _h.Clipboard,
            _h.Browser,
            _h.Get<Stoat.App.Services.SettingsService>(),
            _h.Time,
            _ui);
        exec.SetHost(new Stoat.App.Services.QueryHost(_h.Sessions.Created[^1], _h.Executors.Create(_h.Sessions.Created[^1])));

        var tab = Main.Queries.NewTab(connection);
        tab.Sql = "SELECT 1";
        exec.RunCommand.Execute(null);
        await _ui.UntilAsync(() => exec.LastRun.IsCompleted);

        await trace.Warning.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
        Assert.Contains("InvalidOperationException", trace.Message);
        Assert.DoesNotContain("secret", trace.Message, StringComparison.Ordinal);
    });

    private sealed class HistoryTrace : System.Diagnostics.TraceListener
    {
        public HistoryTrace() => System.Diagnostics.Trace.Listeners.Add(this);

        public string Message { get; private set; } = string.Empty;

        public TaskCompletionSource Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
            if (message is not null && message.Contains("history append", StringComparison.Ordinal))
            {
                Message = message;
                Warning.TrySetResult();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                System.Diagnostics.Trace.Listeners.Remove(this);
            }

            base.Dispose(disposing);
        }
    }

    [Fact]
    public Task Announcements_follow_the_run_state_once_each_and_never_the_clock() => OneThread.Run(async () =>
    {
        _h.Executors.Gate = new TaskCompletionSource();
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(OrderColumns, ["paid", 3L], ["pending", 1L], ["void", 0L], ["new", 9L]);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT status, count(*) FROM sales.orders GROUP BY status");
        var heard = Record(Execution);

        Execution.RunCommand.Execute(null);
        Assert.Equal(["Running on orders-dev"], heard);

        // The telemetry ticks every 100 ms; the announcement changes once, when the run turns slow.
        for (var i = 0; i < 40; i++)
        {
            _h.Time.Advance(ExecutionViewModel.TickInterval);
            Execution.Tick();
        }

        Assert.Equal("Running 4.0 s", Execution.TelemetryText);
        Assert.Equal(["Running on orders-dev", "Still running after 2 seconds"], heard);

        _h.Executors.Gate.SetResult();
        await Finish();
        Assert.Equal(3, heard.Count);
        Assert.Equal("SELECT, 4 rows, 4,000 ms", heard[^1]);
        Assert.Equal(heard[^1], Execution.Announcement);

        // Switching tabs, and back, says nothing: the tab strip speaks for itself.
        var other = Main.Queries.NewTab(tab.Connection);
        Main.Queries.Selected = tab;
        Assert.NotSame(other, Main.Queries.Selected);
        Assert.Equal(3, heard.Count);
    });

    [Fact]
    public Task Cancelling_and_failing_are_announced_with_the_sqlstate_and_first_line() => OneThread.Run(async () =>
    {
        _h.Executors.Gate = new TaskCompletionSource();
        await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT pg_sleep(60)");
        var heard = Record(Execution);

        Execution.RunCommand.Execute(null);
        Execution.CancelCommand.Execute(null);
        Execution.CancelCommand.Execute(null);
        await Finish();

        Assert.Equal(3, heard.Count);
        Assert.Equal(["Running on orders-dev", "Cancelling"], heard[..2]);
        Assert.StartsWith("Cancelled, ", heard[2], StringComparison.Ordinal);

        _h.Executors.Gate = null;
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
            new QueryError(0, "42703", "column \"nme\" does not exist\nsecond line", null, null, 8, QueryErrorKind.UndefinedObject));
        Execution.RunCommand.Execute(null);
        await Finish();

        Assert.Equal("Error 42703: column \"nme\" does not exist", heard[^1]);
        Assert.Equal(5, heard.Count);
    });

    [Fact]
    public void Outcome_announcements_read_the_telemetry_as_a_sentence()
    {
        var statements = SqlStatements.Split("UPDATE t SET a = 1; UPDATE t SET a = 2;");
        var source = "UPDATE t SET a = 1; UPDATE t SET a = 2;";
        var run = new QueryRunViewModel(QueryMode.Run, source, statements, 0);
        run.Complete(
            new QueryBatchResult(
                [
                    new StatementResult(0, [], [], "UPDATE 3", 3, false, TimeSpan.FromMilliseconds(5), []),
                    new StatementResult(1, [], [], "UPDATE 2", 2, false, TimeSpan.FromMilliseconds(7), []),
                ],
                null),
            TimeSpan.FromMilliseconds(12),
            (e, _) => QueryErrorAdvisor.Advise(e, string.Empty, null),
            _ => throw new InvalidOperationException());

        Assert.Equal("2 statements, UPDATE, 2 rows, 12 ms", RunAnnouncements.Outcome(run, heldForConfirmation: false));
        Assert.Equal(RunAnnouncements.HeldForConfirmation, RunAnnouncements.Outcome(run, heldForConfirmation: true));
        Assert.Equal("Running EXPLAIN ANALYZE on orders-prod", RunAnnouncements.Started("orders-prod", QueryMode.Explain));
        Assert.Equal("Conflict, retrying (retry 2)", RunAnnouncements.Retrying(2));
        Assert.DoesNotContain('—', RunAnnouncements.Slow + RunAnnouncements.HeldForConfirmation);
    }

    /// <summary>Each announcement the live region would speak, in order.</summary>
    private static List<string> Record(ExecutionViewModel execution)
    {
        var heard = new List<string>();
        execution.PropertyChanged += (_, e) =>
        {
            // Empty only clears the region so the next text is said again; nothing is spoken.
            if (e.PropertyName == nameof(ExecutionViewModel.Announcement) && execution.Announcement.Length > 0)
            {
                heard.Add(execution.Announcement);
            }
        };
        return heard;
    }

    private sealed class FailingQueryHistoryStore(Exception? appendFailure = null) : IQueryHistoryStore
    {
        public Task<IReadOnlyList<QueryHistoryEntry>> LoadAsync(Guid connectionId, CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<QueryHistoryEntry>>(new IOException("load failed"));

        public Task AppendAsync(QueryHistoryEntry entry, CancellationToken cancellationToken) =>
            Task.FromException(appendFailure ?? new IOException("append failed"));

        public Task ClearAsync(Guid connectionId, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("clear failed"));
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
        tab.Sql = sql;
        tab.CaretOffset = 0;
        return tab;
    }

    /// <summary>Waits for the run on the thread pool, then drains its posted completion.</summary>
    private async Task Finish()
    {
        await _ui.UntilAsync(() => Execution.LastRun.IsCompleted);
        _ui.Drain();
    }
}
