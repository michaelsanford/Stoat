using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.Tests.ViewModels;

public sealed class QueryTabsViewModelTests : IDisposable
{
    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    public QueryTabsViewModelTests()
    {
        _h = new TestHarness(_ui);
    }

    private QueryTabsViewModel Tabs => _h.Main.Queries;

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Closing_the_window_asks_about_each_unsaved_tab_then_confirms()
    {
        var clean = Tabs.NewTab(null);
        var first = Tabs.NewTab(null);
        first.Document.Insert(0, "select 1");
        var second = Tabs.NewTab(null);
        second.Document.Insert(0, "select 2");
        var quits = 0;
        Tabs.QuitConfirmed += (_, _) => quits++;

        Assert.False(Tabs.BeginQuit());
        Assert.Same(first, Tabs.Closing);
        Assert.Contains("2 tabs have unsaved changes", Tabs.CloseBarPrompt, StringComparison.Ordinal);

        Tabs.DiscardAndClose();
        Assert.Same(second, Tabs.Closing);
        Assert.Equal(second.ClosePrompt, Tabs.CloseBarPrompt);
        Assert.Equal(0, quits);

        Tabs.DiscardAndClose();
        Assert.Equal(1, quits);
        Assert.False(Tabs.IsQuitting);
        Assert.Equal([clean], Tabs.Tabs);
    }

    [Fact]
    public void Cancel_keeps_the_window_and_the_tabs_open()
    {
        var tab = Tabs.NewTab(null);
        tab.Document.Insert(0, "select 1");
        var quits = 0;
        Tabs.QuitConfirmed += (_, _) => quits++;

        Assert.False(Tabs.BeginQuit());
        Tabs.CancelClose();

        Assert.False(Tabs.IsQuitting);
        Assert.False(Tabs.IsConfirmingClose);
        Assert.Equal(0, quits);
        Assert.Single(Tabs.Tabs);

        // Closing a tab later does not close the window.
        Tabs.Close(tab);
        Tabs.DiscardAndClose();
        Assert.Equal(0, quits);
    }

    [Fact]
    public void Nothing_unsaved_closes_at_once()
    {
        Tabs.NewTab(null);

        Assert.True(Tabs.BeginQuit());
        Assert.False(Tabs.IsQuitting);
    }

    [Fact]
    public void New_tabs_are_numbered_and_selected()
    {
        var first = Tabs.NewTab(null);
        var second = Tabs.NewTab(null);

        Assert.Equal("Query 1", first.Title);
        Assert.Equal("Query 2", second.Title);
        Assert.Same(second, Tabs.Selected);
        Assert.True(second.IsSelected);
        Assert.False(first.IsSelected);
        Assert.True(Tabs.HasTabs);
    }

    [Fact]
    public void Opening_a_table_writes_a_bounded_select_and_starts_clean()
    {
        var tab = Tabs.OpenTable(Sample.Connection("orders-dev", EnvironmentKind.Dev), new TableSummary("sales", "orders", TableKind.Table, 10));

        Assert.Equal("SELECT *\nFROM sales.orders\nLIMIT 100;\n", tab.Sql);
        Assert.False(tab.IsDirty);
        Assert.False(tab.ShowDirtyDot);
        Assert.True(tab.IsDev);
        Assert.Equal(EnvironmentKind.Dev, tab.Environment);
    }

    [Fact]
    public void Editing_marks_the_tab_dirty_and_saving_clears_it()
    {
        var tab = Tabs.NewTab(null);
        tab.Document.Insert(0, "select 1");

        Assert.True(tab.IsDirty);
        Assert.True(tab.ShowDirtyDot);
        Assert.Contains("unsaved changes", tab.AutomationName, StringComparison.Ordinal);

        tab.MarkSaved("C:/acme/q.sql");
        Assert.False(tab.IsDirty);
        Assert.Equal("C:/acme/q.sql", tab.FilePath);
    }

    [Fact]
    public void Tab_names_carry_connection_environment_selection_and_unsaved_state()
    {
        var prod = Tabs.NewTab(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        prod.Title = "orders";
        var other = Tabs.NewTab(Sample.Connection("orders-dev", EnvironmentKind.Dev));
        Assert.Same(other, Tabs.Selected);
        Assert.Equal("orders on orders-prod, PROD", prod.AutomationName);

        var changes = 0;
        prod.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(QueryTabViewModel.AutomationName) ? 1 : 0;
        Tabs.Selected = prod;
        prod.Document.Insert(0, "select 1");
        Assert.Equal("orders on orders-prod, PROD, selected, unsaved changes", prod.AutomationName);
        Assert.Equal(2, changes);
        Assert.EndsWith(", dev", other.AutomationName, StringComparison.Ordinal);
    }

    [Fact]
    public void Running_takes_the_dirty_dot_slot_but_a_failed_run_keeps_it()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";
        tab.IsRunning = true;
        Assert.False(tab.ShowDirtyDot);
        tab.IsRunning = false;
        tab.HasError = true;
        Assert.True(tab.ShowDirtyDot);
        Assert.Contains("last run failed", tab.AutomationName, StringComparison.Ordinal);
    }

    [Fact]
    public void Closing_a_clean_tab_selects_its_neighbour()
    {
        var a = Tabs.NewTab(null);
        var b = Tabs.NewTab(null);
        var c = Tabs.NewTab(null);
        Tabs.Select(b);

        Tabs.Close(b);

        Assert.Equal([a, c], Tabs.Tabs);
        Assert.Same(c, Tabs.Selected);
        Assert.False(Tabs.IsConfirmingClose);
    }

    [Fact]
    public void Showing_the_close_bar_is_announced_so_the_window_can_focus_Save()
    {
        var shown = 0;
        Tabs.CloseConfirmationShown += (_, _) => shown++;
        var clean = Tabs.NewTab(null);
        var dirty = Tabs.NewTab(null);
        dirty.Sql = "select 1";

        Tabs.Close(clean);
        Assert.Equal(0, shown);
        Tabs.Close(dirty);
        Assert.Equal(1, shown);
    }

    [Fact]
    public void Closing_a_dirty_tab_asks_inline_and_cancel_keeps_it()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";

        Tabs.Close(tab);

        Assert.Same(tab, Tabs.Closing);
        Assert.True(tab.IsConfirmingClose);
        Assert.Equal("Close Query 1 with unsaved changes?", tab.ClosePrompt);
        Assert.Contains(tab, Tabs.Tabs);

        Tabs.CancelClose();
        Assert.False(Tabs.IsConfirmingClose);
        Assert.False(tab.IsConfirmingClose);
        Assert.Contains(tab, Tabs.Tabs);
    }

    [Fact]
    public void A_dirty_tab_with_only_whitespace_closes_without_asking()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "  \n";

        Tabs.Close(tab);

        Assert.Empty(Tabs.Tabs);
        Assert.False(Tabs.HasTabs);
    }

    [Fact]
    public void Discard_closes_without_saving()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";
        Tabs.Close(tab);

        Tabs.DiscardAndClose();

        Assert.Empty(Tabs.Tabs);
        Assert.Empty(_h.Saver.Saved);
    }

    [Fact]
    public async Task Save_then_close_writes_the_file()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";
        Tabs.Close(tab);

        await Tabs.SaveAndCloseAsync();

        Assert.Empty(Tabs.Tabs);
        Assert.Equal([("C:/acme/query.sql", "select 1")], _h.Saver.Saved);
    }

    [Fact]
    public async Task Cancelling_the_file_picker_keeps_the_tab_and_the_question()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";
        Tabs.Close(tab);
        _h.Saver.NextPath = null;

        await Tabs.SaveAndCloseAsync();

        Assert.Contains(tab, Tabs.Tabs);
        Assert.True(Tabs.IsConfirmingClose);
        Assert.True(tab.IsDirty);
    }

    [Fact]
    public async Task A_failed_save_says_why_and_keeps_the_tab()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";
        _h.Saver.Failure = new IOException("Disk full");

        var saved = await Tabs.SaveAsync();

        Assert.False(saved);
        Assert.StartsWith("Could not save.", Tabs.SaveError, StringComparison.Ordinal);
        Assert.True(tab.IsDirty);

        _h.Saver.Failure = null;
        Assert.True(await Tabs.SaveAsync());
        Assert.Null(Tabs.SaveError);
    }

    [Fact]
    public async Task Saving_again_reuses_the_file()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select 1";
        await Tabs.SaveAsync();
        tab.Sql = "select 2";
        _h.Saver.NextPath = "C:/acme/other.sql";

        await Tabs.SaveAsync();

        Assert.Equal("C:/acme/query.sql", _h.Saver.Saved[^1].Path);
    }

    [Fact]
    public void Next_and_previous_wrap_around()
    {
        var a = Tabs.NewTab(null);
        var b = Tabs.NewTab(null);
        var c = Tabs.NewTab(null);

        Tabs.SelectNext(1);
        Assert.Same(a, Tabs.Selected);
        Tabs.SelectNext(-1);
        Assert.Same(c, Tabs.Selected);
        Tabs.SelectNext(-1);
        Assert.Same(b, Tabs.Selected);
    }

    [Fact]
    public void Format_without_an_editor_formats_everything_as_one_undoable_edit()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "select a, b from t where a = 1";
        tab.Document.UndoStack.ClearAll();

        tab.Format();

        Assert.Equal("SELECT\n  a,\n  b\nFROM t\nWHERE a = 1\n", tab.Sql);
        tab.Document.UndoStack.Undo();
        Assert.Equal("select a, b from t where a = 1", tab.Sql);
    }

    [Fact]
    public void Formatting_a_selection_keeps_the_text_around_it()
    {
        var tab = Tabs.NewTab(null);
        tab.Sql = "-- keep\nselect a from t\n-- tail";

        tab.FormatRange(8, "select a from t".Length);

        Assert.Equal("-- keep\nSELECT a\nFROM t\n-- tail", tab.Sql);
    }

    [Fact]
    public void Caret_position_reads_as_line_and_column()
    {
        var tab = Tabs.NewTab(null);
        tab.CaretLine = 3;
        tab.CaretColumn = 14;
        Assert.Equal("Ln 3, Col 14", tab.CursorText);
        Assert.Equal("Ln 3, Col 14", _h.Main.CursorText);
    }

    [Fact]
    public async Task Selecting_a_tab_activates_its_connection()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev, profile: "acme-dev", cluster: "devcluster"));
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        await _h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        _ui.Drain();
        var dev = _h.Main.Connections.Items[0];
        var prod = _h.Main.Connections.Items[1];
        _h.Main.Connections.Activate(dev);
        var devTab = Tabs.NewTab(dev.Connection);
        var prodTab = Tabs.NewTab(prod.Connection);

        Assert.True(prod.IsActive);
        Tabs.Select(devTab);
        Assert.True(dev.IsActive);
        Assert.Same(devTab, Tabs.Selected);
        Assert.True(prodTab.IsProd);
    }
}
