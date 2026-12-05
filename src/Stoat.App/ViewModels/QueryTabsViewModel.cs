using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.ViewModels;

/// <summary>One editor tab: its SQL and the connection it runs against.</summary>
public sealed partial class QueryTabViewModel : ObservableObject
{
    public QueryTabViewModel(string title, string sql, ConnectionProfile? connection)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(sql);
        Title = title;
        Connection = connection;
        Sql = sql;
    }

    public string Title { get; }

    /// <summary>The connection the tab was opened from; null for a scratch tab.</summary>
    public ConnectionProfile? Connection { get; }

    [ObservableProperty]
    public partial string Sql { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; internal set; }

    /// <summary>"orders · orders-dev".</summary>
    public string ToolTip => Connection is { } c ? $"{Title} · {c.Name}" : Title;

    public string CloseName => $"Close {Title}";

    public bool IsProd => Connection?.Environment == EnvironmentKind.Prod;

    public bool IsStaging => Connection?.Environment == EnvironmentKind.Staging;

    public bool IsDev => Connection?.Environment == EnvironmentKind.Dev;
}

/// <summary>The editor's tabs. Opening a table from the explorer adds a tab with a bounded <c>SELECT</c>.</summary>
public sealed partial class QueryTabsViewModel : ObservableObject
{
    /// <summary>Rows fetched when a table is opened from the explorer.</summary>
    public const int OpenTableLimit = 100;

    public ObservableCollection<QueryTabViewModel> Tabs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTabs))]
    public partial QueryTabViewModel? Selected { get; set; }

    public bool HasTabs => Selected is not null;

    /// <summary><c>SELECT * FROM sales.orders LIMIT 100;</c>, quoting identifiers only where needed.</summary>
    public static string SelectSql(TableSummary table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return $"SELECT *\nFROM {SqlIdentifier.Quote(table.Schema)}.{SqlIdentifier.Quote(table.Name)}\nLIMIT {OpenTableLimit};\n";
    }

    /// <summary>Opens a new tab on <paramref name="table"/> and selects it.</summary>
    public QueryTabViewModel OpenTable(ConnectionProfile connection, TableSummary table)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(table);
        var tab = new QueryTabViewModel(table.Name, SelectSql(table), connection);
        Tabs.Add(tab);
        Selected = tab;
        return tab;
    }

    [RelayCommand]
    public void Select(QueryTabViewModel? tab)
    {
        if (tab is not null && Tabs.Contains(tab))
        {
            Selected = tab;
        }
    }

    /// <summary>Closes a tab; the neighbour to its right (or left) becomes selected.</summary>
    [RelayCommand]
    public void Close(QueryTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        Tabs.RemoveAt(index);
        if (ReferenceEquals(Selected, tab))
        {
            Selected = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
        }
    }

    partial void OnSelectedChanged(QueryTabViewModel? oldValue, QueryTabViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }
    }
}
