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
    private readonly TimeProvider _time;
    private int _statusGeneration;
    private int[] _order;
    private (int RowIndex, int Column, string? Text, IReadOnlyList<string> Lines) _inspectorCache = (-1, -1, null, []);

    public ResultSetViewModel(StatementResult result, IExportSaver? exports = null, ITextClipboard? clipboard = null, string exportName = "results", TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        Result = result;
        _exports = exports;
        _clipboard = clipboard;
        _exportName = exportName;
        _time = time ?? TimeProvider.System;
        _order = Enumerable.Range(0, result.Rows.Count).ToArray();
    }

    /// <summary>Raised when anything the grid draws changes (sort, page, selection, inspector).</summary>
    public event EventHandler? Changed;

    public StatementResult Result { get; }

    public IReadOnlyList<ResultColumn> Columns => Result.Columns;

    public int RowCount => Result.Rows.Count;

    /// <summary>"Statement 2 · 4 rows", for picking among a batch's row sets.</summary>
    public string Title => $"Statement {Result.StatementIndex + 1} · {RowCount.ToString("N0", Canada)} {(RowCount == 1 ? "row" : "rows")}";

    /// <summary>"137 rows · 142 ms", noting a truncated read (here or in another result of the same run).</summary>
    public string CountText
    {
        get
        {
            var rows = RowCount.ToString("N0", Canada) + (RowCount == 1 ? " row" : " rows");
            var truncated = !Result.Truncated ? string.Empty
                : Result.SizeLimited ? " (first " + RowCount.ToString("N0", Canada) + " only: the run reached its memory limit)"
                : " (first " + RowCount.ToString("N0", Canada) + " only)";
            var other = IsRunTruncated && !Result.Truncated ? " · another result of this run is truncated" : string.Empty;
            return $"{rows}{truncated} · {Milliseconds(Result.Elapsed)}{other}";
        }
    }

    /// <summary>Not every row of this result was read (the row limit or the run's memory limit).</summary>
    public bool IsTruncated => Result.Truncated;

    /// <summary>This result or another of the same run is truncated: the footer takes the warning tone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial bool IsRunTruncated { get; set; }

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

    public int PageCount => Math.Max(1, (RowCount + EffectivePageSize - 1) / EffectivePageSize);

    public string PageText => $"Page {PageIndex + 1} of {PageCount}";

    public bool CanGoBack => PageIndex > 0;

    public bool CanGoForward => PageIndex < PageCount - 1;

    /// <summary>First row (in sort order) on the current page.</summary>
    public int PageStart => PageIndex * EffectivePageSize;

    /// <summary>Rows on the current page.</summary>
    public int PageRowCount => Math.Max(0, Math.Min(EffectivePageSize, RowCount - PageStart));

    private int EffectivePageSize => Math.Max(1, PageSize);

    /// <summary>Selected row in sort order, or -1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText), nameof(HasSelection))]
    public partial int SelectedRow { get; private set; } = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText), nameof(HasSelection))]
    public partial int SelectedColumn { get; private set; } = -1;

    public bool HasSelection => SelectedRow >= 0 && SelectedRow < RowCount && SelectedColumn >= 0 && SelectedColumn < Columns.Count;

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

    /// <summary>A file is being written: the export buttons are off until it is done.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand), nameof(ExportJsonCommand), nameof(ExportMarkdownCommand))]
    public partial bool IsExporting { get; private set; }

    private bool CanExport => !IsExporting;

    /// <summary>The row at <paramref name="sortedIndex"/> in the current sort order.</summary>
    public object?[] RowAt(int sortedIndex) => Result.Rows[_order[sortedIndex]];

    /// <summary>The inspector's indented JSON, or null when nothing is inspected.</summary>
    public string? InspectorText => GetInspectorCache().Text;

    /// <summary>Pre-split lines of <see cref="InspectorText"/> for viewport-culled drawing.</summary>
    public IReadOnlyList<string> InspectorLines => GetInspectorCache().Lines;

    private (int RowIndex, int Column, string? Text, IReadOnlyList<string> Lines) GetInspectorCache()
    {
        if (InspectedRow < 0 || InspectedRow >= RowCount || InspectedColumn < 0 || InspectedColumn >= Columns.Count)
        {
            _inspectorCache = (-1, -1, null, []);
            return _inspectorCache;
        }

        var rawRow = _order[InspectedRow];
        if (_inspectorCache.RowIndex == rawRow && _inspectorCache.Column == InspectedColumn)
        {
            return _inspectorCache;
        }

        if (Result.Rows[rawRow][InspectedColumn] is string json)
        {
            var text = ResultValueFormatter.PrettyJson(json) ?? json;
            _inspectorCache = (rawRow, InspectedColumn, text, text.Split('\n'));
        }
        else
        {
            _inspectorCache = (rawRow, InspectedColumn, null, []);
        }

        return _inspectorCache;
    }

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
            PageIndex = SelectedRow / EffectivePageSize;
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
        PageIndex = row / EffectivePageSize;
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
            if (await _clipboard.SetTextAsync(ResultValueFormatter.Plain(RowAt(SelectedRow)[SelectedColumn], column.Kind)))
            {
                ShowTransientStatus("Copied");
            }
            else
            {
                ExportStatus = "Could not copy the value. Another program may be using the clipboard; try again.";
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    public Task ExportCsvAsync() => ExportAsync(ExportFormat.Csv);

    [RelayCommand(CanExecute = nameof(CanExport))]
    public Task ExportJsonAsync() => ExportAsync(ExportFormat.Json);

    [RelayCommand(CanExecute = nameof(CanExport))]
    public Task ExportMarkdownAsync() => ExportAsync(ExportFormat.Markdown);

    /// <summary>Writes every row, in the current sort order, to a file the user picks.</summary>
    public async Task ExportAsync(ExportFormat format)
    {
        if (_exports is null || IsExporting)
        {
            return;
        }

        var name = format switch
        {
            ExportFormat.Csv => "CSV",
            ExportFormat.Json => "JSON",
            _ => "Markdown",
        };
        var rows = new object?[_order.Length][];
        for (var i = 0; i < _order.Length; i++)
        {
            rows[i] = Result.Rows[_order[i]];
        }

        IsExporting = true;
        _statusGeneration++;
        ExportStatus = "Exporting…";
        try
        {
            var path = await _exports.ExportAsync(
                $"{SanitizeFileName(_exportName)}-{DateTime.Now:yyyy-MM-dd}",
                ResultExport.FileExtension(format),
                writer =>
                {
                    ResultExport.Write(writer, format, Columns, rows);
                    return Task.CompletedTask;
                });
            if (path is null)
            {
                ExportStatus = null; // Cancelled in the file picker.
            }
            else
            {
                var truncated = Result.Truncated ? " (truncated)" : string.Empty;
                ExportStatus = $"Exported {rows.Length.ToString("N0", Canada)} {(rows.Length == 1 ? "row" : "rows")}{truncated} as {name} to {path}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExportStatus = "Could not export. " + Display.Failure(ex);
        }
        finally
        {
            IsExporting = false;
            if (ExportStatus == "Exporting…")
            {
                ExportStatus = null;
            }
        }
    }

    private void ShowTransientStatus(string text)
    {
        var generation = ++_statusGeneration;
        ExportStatus = text;
        _ = TransientText.RevertAfterAsync(_time, () =>
        {
            if (generation == _statusGeneration)
            {
                ExportStatus = null;
            }
        });
    }

    partial void OnPageSizeChanged(int value)
    {
        if (value <= 0)
        {
            PageSize = UserSettings.DefaultPageSize;
            return;
        }

        PageIndex = HasSelection ? SelectedRow / value : 0;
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

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var buffer = new char[name.Length];
        var len = 0;
        foreach (var ch in name)
        {
            if (ch is not ('/' or '\\') && Array.IndexOf(invalid, ch) < 0)
            {
                buffer[len++] = ch;
            }
            else if (len > 0 && buffer[len - 1] != '-')
            {
                buffer[len++] = '-';
            }
        }

        var clean = new string(buffer, 0, len).Trim(' ', '.', '-');
        return clean.Length > 0 ? clean : "results";
    }

    private void Reorder()
    {
        var order = new int[RowCount];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        if (SortColumn >= 0)
        {
            var column = SortColumn;
            var kind = Columns[column].Kind;
            var rows = Result.Rows;
            var sign = SortDescending ? -1 : 1;

            // Stable (tie-broken by original index), and nulls last in either direction.
            Array.Sort(order, (a, b) =>
            {
                var x = rows[a][column];
                var y = rows[b][column];
                var cmp = x is null || y is null
                    ? (x is null ? 1 : 0) - (y is null ? 1 : 0)
                    : sign * ResultValueFormatter.Compare(x, y, kind);

                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }

        _order = order;
    }

    private void RaiseChanged()
    {
        OnPropertyChanged(nameof(InspectorText));
        OnPropertyChanged(nameof(InspectorLines));
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
