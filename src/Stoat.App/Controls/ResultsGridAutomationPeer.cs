using System.Globalization;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Stoat.App.Input;
using Stoat.App.ViewModels;
using Stoat.Core.Execution;

namespace Stoat.App.Controls;

/// <summary>
/// Screen-reader view of the custom-drawn <see cref="ResultsGrid"/>: a read-only data grid whose value is a summary of
/// the result, its sort and the selected cell, e.g. "Results, 2 rows, 3 columns, sorted by id, descending; row 1,
/// column id: 42". The value is raised as changed whenever the result, the sort or the selection moves, so arrowing
/// through cells and sorting with S are announced.
/// </summary>
internal sealed class ResultsGridAutomationPeer(ResultsGrid owner) : ControlAutomationPeer(owner), IValueProvider
{
    private static readonly CultureInfo Canada = CultureInfo.GetCultureInfo("en-CA");
    private string? _last;

    public bool IsReadOnly => true;

    public string? Value => Describe(((ResultsGrid)Owner).ResultSet);

    public void SetValue(string? value) => throw new InvalidOperationException("The results grid is read-only.");

    /// <summary>The spoken summary of <paramref name="set"/>; no em-dashes, Canadian number formatting.</summary>
    public static string Describe(ResultSetViewModel? set)
    {
        if (set is null)
        {
            return "No results";
        }

        var text = $"Results, {Count(set.RowCount, "row")}, {Count(set.Columns.Count, "column")}";
        if (set.SortColumn >= 0 && set.SortColumn < set.Columns.Count)
        {
            text += $", sorted by {set.Columns[set.SortColumn].Name}, {(set.SortDescending ? "descending" : "ascending")}";
        }

        if (set.PageCount > 1)
        {
            text += $", page {set.PageIndex + 1} of {set.PageCount}";
        }

        if (!set.HasSelection)
        {
            return text;
        }

        var column = set.Columns[set.SelectedColumn];
        var cell = ResultValueFormatter.Format(set.RowAt(set.SelectedRow)[set.SelectedColumn], column.Kind);
        var value = cell.Style == CellStyle.Null ? "NULL" : cell.ToString();
        return $"{text}; row {(set.SelectedRow + 1).ToString("N0", Canada)}, column {column.Name}: {value}";
    }

    /// <summary>Raises a value change when the summary differs from the last one announced.</summary>
    public void Refresh()
    {
        var now = Value;
        if (now == _last)
        {
            return;
        }

        var old = _last;
        _last = now;
        RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, old, now);
    }

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataGrid;

    protected override string GetClassNameCore() => nameof(ResultsGrid);

    protected override string? GetNameCore() => base.GetNameCore() is { Length: > 0 } name ? name : "Results grid";

    protected override string? GetHelpTextCore() =>
        base.GetHelpTextCore() is { Length: > 0 } help ? help
        : $"Arrow keys move between cells, Page Up and Page Down change page, S sorts by the cell's column, Enter inspects JSON, {KeyCaps.Command("C")} copies the cell";

    protected override bool IsContentElementCore() => true;

    protected override bool IsControlElementCore() => true;

    private static string Count(int n, string noun) => $"{n.ToString("N0", Canada)} {noun}{(n == 1 ? string.Empty : "s")}";
}
