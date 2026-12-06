using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Execution;
using Stoat.Core.Settings;

namespace Stoat.App.ViewModels;

/// <summary>
/// One result set in the grid: sorting (header click cycles ascending, descending, none), pagination, the selected
/// cell, the JSON inspector row, copying and export. Row indexes are positions in the current sort order.
/// </summary>
public sealed partial class ResultSetViewModel : ObservableObject
{
    public static IReadOnlyList<int> PageSizes => UserSettings.PageSizes;

    private static readonly CultureInfo Canada = CultureInfo.GetCultureInfo("en-CA");
    private readonly IExportSaver? _exports;
    private readonly ITextClipboard? _clipboard;
    private readonly string _exportName;
    private int[] _order;

    public ResultSetViewModel(StatementResult result, IExportSaver? exports = null, ITextClipboard? clipboard = null, string exportName = "results")
    {
        ArgumentNullException.ThrowIfNull(result);
        Result = result;
        _exports = exports;
        _clipboard = clipboard;
        _exportName = exportName;
        _order = Enumerable.Range(0, result.Rows.Count).ToArray();
    }

    /// <summary>Raised when anything the grid draws changes (sort, page, selection, inspector).</summary>
    public event EventHandler? Changed;

    public StatementResult Result { get; }

    public IReadOnlyList<ResultColumn> Columns => Result.Columns;

    public int RowCount => Result.Rows.Count;

    /// <summary>"Statement 2 · 4 rows", for picking among a batch's row sets.</summary>
    public string Title => $"Statement {Result.StatementIndex + 1} · {RowCount.ToString("N0", Canada)} {(RowCount == 1 ? "row" : "rows")}";

    /// <summary>"137 rows · 142 ms", noting a truncated read.</summary>
    public string CountText
    {
        get
        {
            var rows = RowCount.ToString("N0", Canada) + (RowCount == 1 ? " row" : " rows");
            var truncated = Result.Truncated ? " (first " + RowCount.ToString("N0", Canada) + " only)" : string.Empty;
            return $"{rows}{truncated} · {Milliseconds(Result.Elapsed)}";
        }
    }

    /// <summary>Column sorted by, or -1.</summary>
    [ObservableProperty]
    public partial int SortColumn { get; private set; } = -1;

    [ObservableProperty]
    public partial bool SortDescending { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageCount), nameof(PageText), nameof(CanGoBack), nameof(CanGoForward))]
    public partial int PageSize { get; set; } = UserSettings.DefaultPageSize;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageText), nameof(CanGoBack), nameof(CanGoForward))]
    public partial int PageIndex { get; private set; }

    public int PageCount => Math.Max(1, (RowCount + PageSize - 1) / PageSize);

    public string PageText => $"Page {PageIndex + 1} of {PageCount}";

    public bool CanGoBack => PageIndex > 0;

    public bool CanGoForward => PageIndex < PageCount - 1;

    /// <summary>First row (in sort order) on the current page.</summary>
    public int PageStart => PageIndex * PageSize;

    /// <summary>Rows on the current page.</summary>
    public int PageRowCount => Math.Max(0, Math.Min(PageSize, RowCount - PageStart));

    /// <summary>Selected row in sort order, or -1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText), nameof(HasSelection))]
    public partial int SelectedRow { get; private set; } = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText))]
    public partial int SelectedColumn { get; private set; } = -1;

    public bool HasSelection => SelectedRow >= 0 && SelectedColumn >= 0;

    /// <summary>"R3 C2 · status".</summary>
    public string SelectionText => HasSelection ? $"R{SelectedRow + 1} C{SelectedColumn + 1} · {Columns[SelectedColumn].Name}" : string.Empty;

    /// <summary>Row (in sort order) whose JSON is expanded under it, or -1.</summary>
    [ObservableProperty]
    public partial int InspectedRow { get; private set; } = -1;

    /// <summary>Column shown in the inspector.</summary>
    public int InspectedColumn { get; private set; } = -1;

    /// <summary>"Exported 137 rows as CSV to …", or why not.</summary>
    [ObservableProperty]
    public partial string? ExportStatus { get; private set; }

    /// <summary>The row at <paramref name="sortedIndex"/> in the current sort order.</summary>
    public object?[] RowAt(int sortedIndex) => Result.Rows[_order[sortedIndex]];

    /// <summary>The inspector's indented JSON, or null when nothing is inspected.</summary>
    public string? InspectorText => InspectedRow >= 0 && InspectedColumn >= 0 && RowAt(InspectedRow)[InspectedColumn] is string json
        ? ResultValueFormatter.PrettyJson(json) ?? json
        : null;

    /// <summary>Header click: ascending, descending, then back to the server's order. Nulls always sort last.</summary>
    public void CycleSort(int column)
    {
        if (column < 0 || column >= Columns.Count)
        {
            return;
        }

        if (SortColumn != column)
        {
            SortColumn = column;
            SortDescending = false;
        }
        else if (!SortDescending)
        {
            SortDescending = true;
        }
        else
        {
            SortColumn = -1;
            SortDescending = false;
        }

        var selected = SelectedRow >= 0 ? _order[SelectedRow] : -1;
        var inspected = InspectedRow >= 0 ? _order[InspectedRow] : -1;
        Reorder();
        SelectedRow = selected >= 0 ? Array.IndexOf(_order, selected) : -1;
        InspectedRow = inspected >= 0 ? Array.IndexOf(_order, inspected) : -1;
        if (SelectedRow >= 0)
        {
            PageIndex = SelectedRow / PageSize;
        }

        RaiseChanged();
    }

    public void Select(int row, int column)
    {
        if (row < 0 || row >= RowCount || column < 0 || column >= Columns.Count)
        {
            return;
        }

        SelectedRow = row;
        SelectedColumn = column;
        PageIndex = row / PageSize;
        RaiseChanged();
    }

    /// <summary>Arrow keys: moves within the current page and the columns.</summary>
    public void Move(int rows, int columns)
    {
        if (RowCount == 0)
        {
            return;
        }

        if (!HasSelection)
        {
            Select(PageStart, 0);
            return;
        }

        var last = PageStart + PageRowCount - 1;
        Select(Math.Clamp(SelectedRow + rows, PageStart, last), Math.Clamp(SelectedColumn + columns, 0, Columns.Count - 1));
    }

    /// <summary>Space, Enter or a click on a JSON cell: shows or hides its value indented under the row.</summary>
    public void ToggleInspector()
    {
        if (!HasSelection || Columns[SelectedColumn].Kind != ResultValueKind.Json || RowAt(SelectedRow)[SelectedColumn] is null)
        {
            return;
        }

        if (InspectedRow == SelectedRow && InspectedColumn == SelectedColumn)
        {
            InspectedRow = -1;
            InspectedColumn = -1;
        }
        else
        {
            InspectedColumn = SelectedColumn;
            InspectedRow = SelectedRow;
        }

        RaiseChanged();
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    public void PreviousPage() => GoToPage(PageIndex - 1);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    public void NextPage() => GoToPage(PageIndex + 1);

    /// <summary>Ctrl+C: the selected cell's full value.</summary>
    [RelayCommand]
    public async Task CopyCellAsync()
    {
        if (HasSelection && _clipboard is not null)
        {
            var column = Columns[SelectedColumn];
            await _clipboard.SetTextAsync(ResultValueFormatter.Plain(RowAt(SelectedRow)[SelectedColumn], column.Kind));
        }
    }

    [RelayCommand]
    public Task ExportCsvAsync() => ExportAsync(ExportFormat.Csv);

    [RelayCommand]
    public Task ExportJsonAsync() => ExportAsync(ExportFormat.Json);

    [RelayCommand]
    public Task ExportMarkdownAsync() => ExportAsync(ExportFormat.Markdown);

    /// <summary>Writes every row, in the current sort order, to a file the user picks.</summary>
    public async Task ExportAsync(ExportFormat format)
    {
        if (_exports is null)
        {
            return;
        }

        var name = format switch
        {
            ExportFormat.Csv => "CSV",
            ExportFormat.Json => "JSON",
            _ => "Markdown",
        };
        var rows = _order.Select(i => Result.Rows[i]).ToList();
        try
        {
            var path = await _exports.ExportAsync(
                $"{_exportName}-{DateTime.Now:yyyy-MM-dd}",
                ResultExport.FileExtension(format),
                writer =>
                {
                    ResultExport.Write(writer, format, Columns, rows);
                    return Task.CompletedTask;
                });
            if (path is not null)
            {
                ExportStatus = $"Exported {rows.Count.ToString("N0", Canada)} {(rows.Count == 1 ? "row" : "rows")} as {name} to {path}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExportStatus = "Could not export. " + Display.Failure(ex);
        }
    }

    partial void OnPageSizeChanged(int value)
    {
        PageIndex = HasSelection ? SelectedRow / Math.Max(1, value) : 0;
        RaiseChanged();
    }

    internal static string Milliseconds(TimeSpan elapsed) =>
        ((long)Math.Round(elapsed.TotalMilliseconds)).ToString("N0", Canada) + " ms";

    private void GoToPage(int page)
    {
        page = Math.Clamp(page, 0, PageCount - 1);
        if (page == PageIndex)
        {
            return;
        }

        PageIndex = page;
        SelectedRow = HasSelection ? PageStart : -1;
        RaiseChanged();
    }

    private void Reorder()
    {
        var order = Enumerable.Range(0, RowCount).ToArray();
        if (SortColumn >= 0)
        {
            var column = SortColumn;
            var kind = Columns[column].Kind;
            var rows = Result.Rows;
            var sign = SortDescending ? -1 : 1;

            // Stable, and nulls last in either direction.
            order = [.. order.OrderBy(i => i, Comparer<int>.Create((a, b) =>
            {
                var x = rows[a][column];
                var y = rows[b][column];
                if (x is null || y is null)
                {
                    return (x is null ? 1 : 0) - (y is null ? 1 : 0);
                }

                return sign * ResultValueFormatter.Compare(x, y, kind);
            }))];
        }

        _order = order;
    }

    private void RaiseChanged()
    {
        OnPropertyChanged(nameof(InspectorText));
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
