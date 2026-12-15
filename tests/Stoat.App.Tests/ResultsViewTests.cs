using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Stoat.App.Controls;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.Views;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>Headless checks of running from the toolbar and keyboard, the results grid, the guard and the Messages tab.</summary>
public sealed class ResultsViewTests
{
    internal static readonly ResultColumn[] OrderColumns =
    [
        new("id", "bigint", ResultValueKind.Number),
        new("status", "text", ResultValueKind.Text),
        new("total", "numeric(12,2)", ResultValueKind.Number),
        new("paid", "boolean", ResultValueKind.Boolean),
        new("placed_at", "timestamp with time zone", ResultValueKind.Timestamp),
        new("meta", "jsonb", ResultValueKind.Json),
        new("note", "text", ResultValueKind.Text),
    ];

    internal static object?[][] OrderRows(int count) =>
    [
        .. Enumerable.Range(1, count).Select(i => new object?[]
        {
            (long)i,
            (i % 4) switch { 0 => "refunded", 1 => "paid", 2 => "pending", _ => "shipped" },
            Math.Round(19.99m * i, 2),
            i % 2 == 1,
            new DateTimeOffset(2026, 11, 26, 2, 17, 1, TimeSpan.Zero).AddMinutes(i * 37.0),
            i % 3 == 0 ? null : $"{{\"channel\":\"web\",\"items\":{i},\"tags\":[\"gift\",\"rush\"]}}",
            i % 5 == 0 ? "call before delivery" : null,
        }),
    ];

    [AvaloniaFact]
    public void Ctrl_enter_runs_the_statement_and_the_grid_shows_its_rows()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                harness.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(OrderColumns, OrderRows(30));
                OpenTab(window, harness, "SELECT * FROM sales.orders");

                window.KeyPressQwerty(PhysicalKey.Enter, ToRaw(CommandKey));
                var execution = harness.Main.Execution;
                PumpUntil(() => execution.ShowData);

                var pane = Find<ResultsPaneView>(window, "ResultsPane");
                var grid = Find<ResultsGrid>(pane, "Grid");
                Assert.True(grid.IsEffectivelyVisible);
                Assert.Same(execution.ResultSet, grid.ResultSet);
                Assert.Equal(OrderColumns.Length, grid.ColumnWidths.Count);
                Assert.Equal("30 rows · 42 ms", Find<TextBlock>(pane, "RowCountText").Text);
                Assert.StartsWith("SELECT · 30 rows", Find<TextBlock>(window, "TelemetryText").Text, StringComparison.Ordinal);
                Assert.Equal(["SELECT * FROM sales.orders"], Assert.Single(harness.Executors.Requests).Statements);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Clicking_a_header_sorts_and_arrows_move_the_selected_cell()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                harness.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(OrderColumns, OrderRows(10));
                OpenTab(window, harness, "SELECT * FROM sales.orders");
                harness.Main.Execution.RunCommand.Execute(null);
                PumpUntil(() => harness.Main.Execution.ShowData);
                var grid = Find<ResultsGrid>(Find<ResultsPaneView>(window, "ResultsPane"), "Grid");
                var set = grid.ResultSet!;
                var origin = grid.TranslatePoint(default, window)!.Value;
                var firstColumn = grid.ColumnWidths[0];

                // The header row is RowGrid tall; the first data column starts after the row numbers.
                var rowNumbers = grid.Bounds.Width - grid.ColumnWidths.Sum();
                window.MouseDown(origin + new Point(rowNumbers + (firstColumn / 2), 12), MouseButton.Left);
                window.MouseUp(origin + new Point(rowNumbers + (firstColumn / 2), 12), MouseButton.Left);
                Assert.Equal(0, set.SortColumn);

                window.MouseDown(origin + new Point(rowNumbers + (firstColumn / 2), 24 + 12), MouseButton.Left);
                window.MouseUp(origin + new Point(rowNumbers + (firstColumn / 2), 24 + 12), MouseButton.Left);
                Assert.Equal((0, 0), (set.SelectedRow, set.SelectedColumn));
                Assert.True(grid.IsFocused);

                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                Assert.Equal((1, 1), (set.SelectedRow, set.SelectedColumn));
                Assert.Equal("R2 C2 · status", Find<TextBlock>(Find<ResultsPaneView>(window, "ResultsPane"), "SelectionText").Text);

                window.KeyPressQwerty(PhysicalKey.C, ToRaw(CommandKey));
                PumpUntil(() => harness.Clipboard.Text is not null);
                Assert.Equal(set.RowAt(1)[1], harness.Clipboard.Text);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void A_prod_write_stops_at_the_guard_until_the_name_is_typed()
    {
        var (window, harness) = ShowProdReadWrite();
        using (harness)
        {
            try
            {
                OpenTab(window, harness, "UPDATE sales.orders SET status = 'cancelled' WHERE id = 7");
                window.KeyPressQwerty(PhysicalKey.Enter, ToRaw(CommandKey));

                var guardBar = Find<Border>(window, "WriteGuard");
                Assert.True(guardBar.IsEffectivelyVisible);
                Assert.Equal("Run UPDATE", Find<Button>(window, "GuardConfirm").Content);
                var input = Find<TextBox>(window, "GuardInput");
                PumpUntil(() => input.IsFocused);
                Assert.False(Find<Button>(window, "GuardConfirm").IsEffectivelyEnabled);
                Assert.Empty(harness.Executors.Requests);

                window.KeyTextInput("orders-prod");
                Assert.True(Find<Button>(window, "GuardConfirm").IsEffectivelyEnabled);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

                PumpUntil(() => harness.Main.Execution.Current?.IsDone == true);
                Assert.False(guardBar.IsEffectivelyVisible);
                Assert.Single(harness.Executors.Requests);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void The_guard_title_wraps_and_a_batch_of_writes_shows_its_note()
    {
        var (window, harness) = ShowProdReadWrite();
        using (harness)
        {
            try
            {
                var editor = OpenTab(window, harness, "UPDATE sales.orders SET status = 'x'; DELETE FROM sales.carts;");
                editor.SelectAll();
                harness.Main.Execution.RunCommand.Execute(null);

                var title = Find<TextBlock>(window, "GuardTitle");
                var note = Find<TextBlock>(window, "GuardBatchNote");
                PumpUntil(() => Find<Border>(window, "WriteGuard").IsEffectivelyVisible);
                Assert.Equal(TextWrapping.Wrap, title.TextWrapping);
                Assert.Equal(TextTrimming.None, title.TextTrimming);
                Assert.True(note.IsEffectivelyVisible);
                Assert.Equal(TextWrapping.Wrap, note.TextWrapping);
                Assert.Equal("2 statements in this run change data or schema.", note.Text);

                harness.Main.Execution.Guard!.DismissCommand.Execute(null);
                OpenTab(window, harness, "UPDATE sales.orders SET status = 'x' WHERE id = 1");
                harness.Main.Execution.RunCommand.Execute(null);
                PumpUntil(() => Find<Border>(window, "WriteGuard").IsEffectivelyVisible);
                Assert.False(note.IsEffectivelyVisible);
                Assert.Empty(harness.Executors.Requests);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Enter_on_guard_cancel_dismisses_and_does_not_confirm_write()
    {
        var (window, harness) = ShowProdReadWrite();
        using (harness)
        {
            try
            {
                OpenTab(window, harness, "UPDATE sales.orders SET status = 'cancelled' WHERE id = 7");
                window.KeyPressQwerty(PhysicalKey.Enter, ToRaw(CommandKey));

                var guardBar = Find<Border>(window, "WriteGuard");
                PumpUntil(() => Find<TextBox>(window, "GuardInput").IsFocused);
                window.KeyTextInput("orders-prod");
                Assert.True(Find<Button>(window, "GuardConfirm").IsEffectivelyEnabled);

                var cancel = Find<Button>(window, "GuardCancel");
                Assert.True(cancel.Focus(NavigationMethod.Tab));
                PumpUntil(() => cancel.IsFocused);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                PumpUntil(() => !guardBar.IsEffectivelyVisible);

                Assert.Empty(harness.Executors.Requests);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Switching_to_zero_row_result_set_keeps_result_set_picker_visible()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                harness.Executors.Respond = _ => new QueryBatchResult(
                    [
                        new StatementResult(0, OrderColumns, OrderRows(2), "SELECT 2", null, false, TimeSpan.FromMilliseconds(10), []),
                        new StatementResult(1, OrderColumns, [], "SELECT 0", null, false, TimeSpan.FromMilliseconds(5), []),
                    ],
                    null);
                OpenTab(window, harness, "SELECT * FROM sales.orders LIMIT 2; SELECT * FROM sales.orders WHERE false;");

                window.KeyPressQwerty(PhysicalKey.Enter, ToRaw(CommandKey));
                var execution = harness.Main.Execution;
                PumpUntil(() => execution.Current?.IsDone == true);

                var pane = Find<ResultsPaneView>(window, "ResultsPane");
                var picker = Find<ItemsControl>(pane, "ResultSetPicker");
                Assert.True(picker.IsEffectivelyVisible);
                Assert.True(Find<StackPanel>(pane, "ResultsZero").IsEffectivelyVisible);

                execution.Current!.SelectedResultSet = execution.Current.ResultSets[0];
                PumpUntil(() => execution.ShowData);
                Assert.True(picker.IsEffectivelyVisible);

                execution.Current.SelectedResultSet = execution.Current.ResultSets[1];
                PumpUntil(() => execution.ShowEmpty);
                Assert.True(picker.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Escape_cancels_a_running_query()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                harness.Executors.Gate = new TaskCompletionSource();
                OpenTab(window, harness, "SELECT pg_sleep(60)");
                window.KeyPressQwerty(PhysicalKey.Enter, ToRaw(CommandKey));
                PumpUntil(() => harness.Main.Execution.IsRunning);
                Assert.True(Find<Button>(window, "CancelButton").IsEffectivelyEnabled);
                Assert.False(Find<Button>(window, "RunButton").IsEffectivelyEnabled);

                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                PumpUntil(() => harness.Main.Execution.Current?.IsCancelled == true);

                Assert.Equal(1, harness.Main.ResultsTabIndex);
                Assert.False(Find<Button>(window, "CancelButton").IsEffectivelyEnabled);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void An_error_shows_in_messages_with_its_caret_and_a_fix_that_edits_the_tab()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                harness.Executors.Respond = _ => FakeQueryExecutorFactory.Fails(
                    new QueryError(0, "42601", "syntax error at or near \"FORM\"", null, null, 11, QueryErrorKind.Syntax));
                var editor = OpenTab(window, harness, "SELECT id FORM sales.orders");
                window.KeyPressQwerty(PhysicalKey.Enter, ToRaw(CommandKey));
                PumpUntil(() => harness.Main.Execution.Current?.HasFailed == true);

                var pane = Find<ResultsPaneView>(window, "ResultsPane");
                Assert.True(Find<StackPanel>(pane, "ErrorPanel").IsEffectivelyVisible);
                Assert.Equal("syntax error at or near \"FORM\"", Find<SelectableTextBlock>(pane, "ErrorMessage").Text);
                Assert.Equal("SQLSTATE 42601 · line 1, column 11", Find<TextBlock>(pane, "ErrorMeta").Text);
                Assert.True(Find<Border>(pane, "Excerpt").IsEffectivelyVisible);

                var fix = harness.Main.Execution.Current!.Fixes.First(f => f.Fix.Kind == FixKind.ReplaceText);
                Pump(harness.Main.Execution.ApplyFixCommand.ExecuteAsync(fix));
                Assert.Equal("SELECT id FROM sales.orders", editor.Document.Text);
                Assert.Equal(10, editor.SelectionStart);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void History_lists_runs_and_opens_one_in_a_new_tab()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                OpenTab(window, harness, "SELECT 1");
                harness.Main.Execution.RunCommand.Execute(null);
                PumpUntil(() => harness.Main.Execution.HasHistory);
                harness.Main.ResultsTabIndex = 3;
                PumpUntil(() => true);

                var pane = Find<ResultsPaneView>(window, "ResultsPane");
                Assert.True(Find<ItemsControl>(pane, "HistoryList").IsEffectivelyVisible);
                var tabs = harness.Main.Queries.Tabs.Count;
                harness.Main.Execution.OpenHistoryCommand.Execute(harness.Main.Execution.History[0]);
                Assert.Equal(tabs + 1, harness.Main.Queries.Tabs.Count);
            }
            finally
            {
                window.Close();
            }
        }
    }

    internal static (MainWindow Window, TestHarness Harness) ShowProdReadWrite(StoatTheme? theme = null) =>
        ShowHarness(theme ?? StoatThemes.Default, h =>
            h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod) with { ReadOnly = false }));

    /// <summary>Activates the first connection, opens a tab with <paramref name="sql"/> and focuses its editor at the start.</summary>
    internal static AvaloniaEdit.TextEditor OpenTab(Window window, TestHarness harness, string sql)
    {
        var main = harness.Main;
        if (main.Connections.Active is null)
        {
            main.Connections.Items[0].ActivateCommand.Execute(null);
        }

        PumpUntil(() => main.Connections.Active is not null);
        main.NewTab();
        main.Queries.Selected!.Sql = sql;
        var editor = Find<SqlEditorView>(window, "SqlEditor").TextEditor;
        PumpUntil(() => editor.TextArea.IsFocused);
        editor.CaretOffset = 0;
        return editor;
    }

    private static KeyModifiers CommandKey =>
        Application.Current!.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

    private static RawInputModifiers ToRaw(KeyModifiers modifiers) =>
        (modifiers.HasFlag(KeyModifiers.Control) ? RawInputModifiers.Control : RawInputModifiers.None)
        | (modifiers.HasFlag(KeyModifiers.Meta) ? RawInputModifiers.Meta : RawInputModifiers.None)
        | (modifiers.HasFlag(KeyModifiers.Shift) ? RawInputModifiers.Shift : RawInputModifiers.None);
}
