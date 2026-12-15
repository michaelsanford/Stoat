using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Connections;
using Stoat.Core.Execution;

namespace Stoat.App.Tests.ViewModels;

/// <summary>
/// Automatic retry of 40001 conflicts: only when re-running cannot repeat committed work, never past the limit,
/// cancellable during the backoff, and never around the PROD write guard. Backoffs wait on the test clock.
/// </summary>
public sealed class AutoRetryTests : IDisposable
{
    private static readonly ResultColumn[] Columns = [new("n", "bigint", ResultValueKind.Number)];

    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    public AutoRetryTests()
    {
        _h = new TestHarness(_ui);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MainWindowViewModel Main => _h.Main;

    private ExecutionViewModel Execution => Main.Execution;

    public void Dispose() => _h.Dispose();

    private static QueryError Conflict(int index = 0) =>
        new(index, "40001", "change conflicts with another transaction, please retry: (OC000)", null, null, null, QueryErrorKind.Conflict);

    private static StatementResult Command(int index, string tag = "UPDATE 1") =>
        new(index, [], [], tag, 1, false, TimeSpan.FromMilliseconds(4), []);

    [Fact]
    public Task Retries_a_single_statement_conflict_and_says_so() => OneThread.Run(async () =>
    {
        EnableRetry(3);
        var calls = 0;
        _h.Executors.Respond = _ => ++calls <= 2 ? FakeQueryExecutorFactory.Fails(Conflict()) : FakeQueryExecutorFactory.Rows(Columns, [1L]);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT n FROM sales.counters");
        var heard = new List<string>();
        Execution.PropertyChanged += (_, e) =>
        {
            // Empty only clears the region so the next text is said again; nothing is spoken.
            if (e.PropertyName == nameof(ExecutionViewModel.Announcement) && Execution.Announcement.Length > 0)
            {
                heard.Add(Execution.Announcement);
            }
        };

        Execution.RunCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Equal(["Running on orders-dev", "Conflict, retrying (retry 1)", "Conflict, retrying (retry 2)"], heard[..3]);
        Assert.Equal(4, heard.Count);
        Assert.StartsWith("SELECT, 1 row, ", heard[3], StringComparison.Ordinal);
        Assert.EndsWith(" ms, retried 2 times", heard[3], StringComparison.Ordinal);
        Assert.Equal(3, _h.Executors.Requests.Count);
        var run = tab.Run!;
        Assert.Equal(RunState.Succeeded, run.State);
        Assert.Equal(2, run.Retries);
        Assert.EndsWith(" · retried 2 times", Execution.TelemetryText, StringComparison.Ordinal);
        Assert.StartsWith("Retried 2 times after optimistic-concurrency conflicts (40001).", run.Outcomes[0].Text, StringComparison.Ordinal);
    });

    [Fact]
    public Task Retries_one_explicit_transaction_that_rolled_back() => OneThread.Run(async () =>
    {
        EnableRetry(3);
        var calls = 0;
        _h.Executors.Respond = _ => ++calls == 1
            ? FakeQueryExecutorFactory.Fails(Conflict(2), Command(0, "BEGIN"), Command(1))
            : new QueryBatchResult([Command(0, "BEGIN"), Command(1), Command(2, "COMMIT")], null);
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "BEGIN; UPDATE sales.orders SET status = 'paid' WHERE id = 1; COMMIT;");
        SelectAll(tab);

        Execution.RunCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Equal(2, _h.Executors.Requests.Count);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
        Assert.Equal(1, tab.Run.Retries);
        Assert.EndsWith(" · retried once", Execution.TelemetryText, StringComparison.Ordinal);
    });

    [Fact]
    public Task Does_not_retry_when_an_earlier_statement_committed() => OneThread.Run(async () =>
    {
        EnableRetry(3);
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(Conflict(1), Command(0, "INSERT 0 1"));
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "INSERT INTO sales.audit VALUES (1); UPDATE sales.orders SET status = 'paid';");
        SelectAll(tab);

        Execution.RunCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Single(_h.Executors.Requests);
        Assert.Equal(RunState.Failed, tab.Run!.State);
        Assert.True(tab.Run.IsConflict);
        Assert.Equal(0, tab.Run.Retries);
        Assert.Equal(0, _h.Time.PendingOneShots);

        // The manual Retry stays available for the user to decide.
        Assert.Contains(tab.Run.Fixes, f => f.Fix.Kind == FixKind.Retry);
    });

    [Fact]
    public Task Stops_at_the_retry_limit_and_keeps_the_conflict() => OneThread.Run(async () =>
    {
        EnableRetry(2);
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(Conflict());
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "UPDATE sales.orders SET status = 'paid' WHERE id = 1");

        Execution.RunCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Equal(3, _h.Executors.Requests.Count);
        Assert.Equal(RunState.Failed, tab.Run!.State);
        Assert.Equal(2, tab.Run.Retries);
        Assert.True(Execution.IsTelemetryWarning);
        Assert.StartsWith("Conflict · ", Execution.TelemetryText, StringComparison.Ordinal);
        Assert.EndsWith(" · retried 2 times", Execution.TelemetryText, StringComparison.Ordinal);
        Assert.Contains("the conflict persisted", tab.Run.Outcomes[0].Text, StringComparison.Ordinal);
    });

    [Fact]
    public Task Is_off_by_default() => OneThread.Run(async () =>
    {
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(Conflict());
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "UPDATE sales.orders SET status = 'paid' WHERE id = 1");

        Execution.RunCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Single(_h.Executors.Requests);
        Assert.Equal(0, tab.Run!.Retries);
    });

    [Fact]
    public Task Cancel_during_the_backoff_stops_retrying() => OneThread.Run(async () =>
    {
        EnableRetry(3);
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(Conflict());
        var tab = await OpenTab("orders-dev", EnvironmentKind.Dev, "UPDATE sales.orders SET status = 'paid' WHERE id = 1");

        Execution.RunCommand.Execute(null);
        await _ui.UntilAsync(() => _h.Time.PendingOneShots > 0);
        _ui.Drain();
        Assert.True(Execution.IsRunning);
        Assert.Equal(1, tab.Run!.Retries);
        Assert.EndsWith(" · retry 1", Execution.TelemetryText, StringComparison.Ordinal);

        Execution.CancelCommand.Execute(null);
        await _ui.UntilAsync(() => Execution.LastRun.IsCompleted);
        _ui.Drain();

        Assert.Single(_h.Executors.Requests);
        Assert.Equal(RunState.Cancelled, tab.Run.State);
        Assert.Equal(0, _h.Time.PendingOneShots);
        Assert.StartsWith("Retried once", tab.Run.Outcomes[0].Text, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_prod_guard_is_asked_once_and_never_skipped() => OneThread.Run(async () =>
    {
        EnableRetry(3);
        var calls = 0;
        _h.Executors.Respond = _ => ++calls == 1 ? FakeQueryExecutorFactory.Fails(Conflict()) : new QueryBatchResult([Command(0)], null);
        var tab = await OpenTab("orders-prod", EnvironmentKind.Prod, "UPDATE sales.orders SET status = 'paid' WHERE id = 1", readOnly: false);

        // Dismissed: nothing runs, retry or not.
        Execution.RunCommand.Execute(null);
        Execution.Guard!.DismissCommand.Execute(null);
        Assert.Empty(_h.Executors.Requests);

        Execution.RunCommand.Execute(null);
        var guard = Assert.IsType<WriteGuardViewModel>(Execution.Guard);
        Assert.Empty(_h.Executors.Requests);
        guard.Typed = "orders-prod";
        guard.ConfirmCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Equal(2, _h.Executors.Requests.Count);
        Assert.All(_h.Executors.Requests, r => Assert.Equal(["UPDATE sales.orders SET status = 'paid' WHERE id = 1"], r.Statements));
        Assert.Null(Execution.Guard);
        Assert.Equal(RunState.Succeeded, tab.Run!.State);
        Assert.Equal(1, tab.Run.Retries);
    });

    [Fact]
    public Task New_result_sets_use_the_default_page_size() => OneThread.Run(async () =>
    {
        _h.Get<SettingsService>().Update(s => s with { ResultsPageSize = 25 });
        _h.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(Columns, [.. Enumerable.Range(0, 60).Select(i => new object?[] { (long)i })]);
        await OpenTab("orders-dev", EnvironmentKind.Dev, "SELECT n FROM sales.counters");

        Execution.RunCommand.Execute(null);
        await FinishThroughBackoffs();

        Assert.Equal(25, Execution.ResultSet!.PageSize);
        Assert.Equal(3, Execution.ResultSet.PageCount);
    });

    private void EnableRetry(int attempts) =>
        _h.Get<SettingsService>().Update(s => s with { AutoRetryConflicts = true, AutoRetryAttempts = attempts });

    private static void SelectAll(QueryTabViewModel tab)
    {
        tab.SelectionStart = 0;
        tab.SelectionLength = tab.Sql.Length;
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

    /// <summary>Waits for the run, moving the clock past each backoff as it starts, then drains the completion.</summary>
    private async Task FinishThroughBackoffs()
    {
        while (true)
        {
            await _ui.UntilAsync(() => Execution.LastRun.IsCompleted || _h.Time.PendingOneShots > 0);
            if (Execution.LastRun.IsCompleted)
            {
                break;
            }

            _h.Time.Advance(ConflictRetry.MaxDelay);
        }

        _ui.Drain();
    }
}
