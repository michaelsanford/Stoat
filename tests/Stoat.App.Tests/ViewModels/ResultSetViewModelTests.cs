using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Execution;

namespace Stoat.App.Tests.ViewModels;

/// <summary>Sorting, paging, selection, the JSON inspector, copying and export.</summary>
public sealed class ResultSetViewModelTests
{
    private static readonly TimeSpan TransientTextLifetime = TimeSpan.FromSeconds(2);

    private static readonly ResultColumn[] Columns =
    [
        new("id", "bigint", ResultValueKind.Number),
        new("status", "text", ResultValueKind.Text),
        new("meta", "jsonb", ResultValueKind.Json),
    ];

    private static ResultSetViewModel Create(int rows, FakeExportSaver? exports = null, FakeClipboard? clipboard = null, TimeProvider? time = null)
    {
        var data = Enumerable.Range(1, rows)
            .Select(i => new object?[] { (long)i, i % 3 == 0 ? null : $"s{rows - i:D3}", i == 2 ? "{\"a\":1,\"b\":[1,2]}" : null })
            .ToList();
        var result = new StatementResult(0, Columns, data, $"SELECT {rows}", null, false, TimeSpan.FromMilliseconds(142), []);
        return new ResultSetViewModel(result, exports, clipboard, "orders", time);
    }

    [Fact]
    public void Header_click_cycles_ascending_descending_then_server_order_with_nulls_last()
    {
        var vm = Create(6);

        vm.CycleSort(1);
        Assert.Equal(1, vm.SortColumn);
        Assert.False(vm.SortDescending);
        Assert.Equal(["s001", "s002", "s004", "s005", null, null], Enumerable.Range(0, 6).Select(i => vm.RowAt(i)[1]));

        vm.CycleSort(1);
        Assert.True(vm.SortDescending);
        Assert.Equal(["s005", "s004", "s002", "s001", null, null], Enumerable.Range(0, 6).Select(i => vm.RowAt(i)[1]));

        vm.CycleSort(1);
        Assert.Equal(-1, vm.SortColumn);
        Assert.Equal(1L, vm.RowAt(0)[0]);
    }

    [Fact]
    public void Sorting_keeps_the_selected_row()
    {
        var vm = Create(6);
        vm.Select(0, 0);

        vm.CycleSort(0);
        vm.CycleSort(0);

        Assert.Equal(5, vm.SelectedRow);
        Assert.Equal(1L, vm.RowAt(vm.SelectedRow)[0]);
    }

    [Fact]
    public void A_result_cut_by_the_memory_limit_says_so()
    {
        var result = new StatementResult(0, Columns, [[1L, "a", null]], "SELECT 1", null, true, TimeSpan.FromMilliseconds(142), [], SizeLimited: true);

        var vm = new ResultSetViewModel(result, null, null, "orders");

        Assert.Equal("1 row (first 1 only: the run reached its memory limit) · 142 ms", vm.CountText);
    }

    [Fact]
    public void Pages_split_the_rows_and_the_footer_says_where_you_are()
    {
        var vm = Create(137);
        Assert.Equal("137 rows · 142 ms", vm.CountText);
        Assert.Equal(100, vm.PageSize);
        Assert.Equal("Page 1 of 2", vm.PageText);
        Assert.False(vm.PreviousPageCommand.CanExecute(null));

        vm.NextPageCommand.Execute(null);
        Assert.Equal("Page 2 of 2", vm.PageText);
        Assert.Equal(100, vm.PageStart);
        Assert.Equal(37, vm.PageRowCount);
        Assert.False(vm.NextPageCommand.CanExecute(null));

        vm.PageSize = 25;
        Assert.Equal("Page 1 of 6", vm.PageText);
    }

    [Fact]
    public void Arrows_move_the_selection_within_the_page()
    {
        var vm = Create(30);
        vm.PageSize = 25;

        vm.Move(1, 0);
        Assert.Equal((0, 0), (vm.SelectedRow, vm.SelectedColumn));
        Assert.Equal("R1 C1 · id", vm.SelectionText);

        vm.Move(100, 100);
        Assert.Equal((24, 2), (vm.SelectedRow, vm.SelectedColumn));

        vm.Move(-1, -1);
        Assert.Equal((23, 1), (vm.SelectedRow, vm.SelectedColumn));
    }

    [Fact]
    public void Space_on_a_json_cell_opens_its_indented_value_and_closes_it_again()
    {
        var vm = Create(3);
        vm.Select(0, 2);
        vm.ToggleInspector();
        Assert.Equal(-1, vm.InspectedRow);

        vm.Select(1, 2);
        vm.ToggleInspector();
        Assert.Equal(1, vm.InspectedRow);
        Assert.Contains("\"a\": 1", vm.InspectorText, StringComparison.Ordinal);
        Assert.Contains('\n', vm.InspectorText!);

        vm.ToggleInspector();
        Assert.Equal(-1, vm.InspectedRow);
        Assert.Null(vm.InspectorText);
    }

    [Fact]
    public async Task Ctrl_c_copies_the_cell_value()
    {
        var clipboard = new FakeClipboard();
        var vm = Create(3, clipboard: clipboard);
        vm.Select(1, 1);

        await vm.CopyCellCommand.ExecuteAsync(null);

        Assert.Equal("s001", clipboard.Text);
    }

    [Fact]
    public async Task A_copy_says_Copied_for_a_moment()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var vm = Create(3, clipboard: new FakeClipboard(), time: time);
        vm.Select(1, 1);

        await vm.CopyCellCommand.ExecuteAsync(null);
        Assert.Equal("Copied", vm.ExportStatus);

        time.Advance(TransientTextLifetime);
        Assert.Null(vm.ExportStatus);
    }

    [Fact]
    public async Task Export_shows_a_busy_state_and_turns_the_buttons_off_while_writing()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saver = new FakeExportSaver { Gate = gate };
        var vm = Create(3, saver);

        var export = vm.ExportCsvCommand.ExecuteAsync(null);
        Assert.True(vm.IsExporting);
        Assert.Equal("Exporting…", vm.ExportStatus);
        Assert.False(vm.ExportCsvCommand.CanExecute(null));
        Assert.False(vm.ExportJsonCommand.CanExecute(null));
        Assert.False(vm.ExportMarkdownCommand.CanExecute(null));

        gate.SetResult();
        await export;
        Assert.False(vm.IsExporting);
        Assert.StartsWith("Exported 3 rows", vm.ExportStatus, StringComparison.Ordinal);
        Assert.True(vm.ExportJsonCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_cancelled_export_clears_the_busy_text()
    {
        var vm = Create(3, new FakeExportSaver { NextPath = null });

        await vm.ExportCsvCommand.ExecuteAsync(null);

        Assert.False(vm.IsExporting);
        Assert.Null(vm.ExportStatus);
    }

    [Fact]
    public async Task A_failed_copy_says_so_and_does_not_throw()
    {
        var clipboard = new FakeClipboard { Fails = true };
        var vm = Create(3, clipboard: clipboard);
        vm.Select(1, 1);

        await vm.CopyCellCommand.ExecuteAsync(null);

        Assert.Null(clipboard.Text);
        Assert.StartsWith("Could not copy", vm.ExportStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_writes_every_row_in_sort_order_and_reports_where()
    {
        var exports = new FakeExportSaver();
        var vm = Create(4, exports);
        vm.CycleSort(0);
        vm.CycleSort(0);

        await vm.ExportCsvCommand.ExecuteAsync(null);

        var (name, extension, text) = Assert.Single(exports.Exported);
        Assert.StartsWith("orders-", name, StringComparison.Ordinal);
        Assert.Equal("csv", extension);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal("id,status,meta", lines[0]);
        Assert.StartsWith("4,", lines[1], StringComparison.Ordinal);
        Assert.Equal("Exported 4 rows as CSV to C:/acme/results.csv", vm.ExportStatus);
    }

    [Fact]
    public async Task Exporting_a_truncated_result_says_so()
    {
        var exports = new FakeExportSaver();
        var result = new StatementResult(0, Columns, [[1L, "a", null], [2L, "b", null]], "SELECT 2", null, true, TimeSpan.FromMilliseconds(5), []);
        var vm = new ResultSetViewModel(result, exports, null, "orders");

        await vm.ExportJsonCommand.ExecuteAsync(null);

        Assert.True(vm.IsTruncated);
        Assert.Equal("Exported 2 rows (truncated) as JSON to C:/acme/results.csv", vm.ExportStatus);
    }

    [Fact]
    public void Another_truncated_result_in_the_run_is_noted_in_the_footer()
    {
        var vm = Create(2);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.IsRunTruncated = true;

        Assert.False(vm.IsTruncated);
        Assert.Equal("2 rows · 142 ms · another result of this run is truncated", vm.CountText);
        Assert.Contains(nameof(ResultSetViewModel.CountText), changed);
    }

    [Fact]
    public async Task A_cancelled_export_writes_nothing()
    {
        var exports = new FakeExportSaver { NextPath = null };
        var vm = Create(2, exports);

        await vm.ExportMarkdownCommand.ExecuteAsync(null);

        Assert.Empty(exports.Exported);
        Assert.Null(vm.ExportStatus);
    }
}
