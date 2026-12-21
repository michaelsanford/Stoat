using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.ViewModels;

/// <summary>A table the user asked to open in a new tab.</summary>
public sealed record TableOpenRequest(ConnectionProfile Connection, TableSummary Table);

/// <summary>An <see cref="ObservableCollection{T}"/> that can replace its contents with a single reset notification.</summary>
public sealed class ResettableCollection<T> : ObservableCollection<T>
{
    /// <summary>Replaces every item and raises one <see cref="NotifyCollectionChangedAction.Reset"/>.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// The explorer tree: saved connections, then Schema, Table, Columns and an Indexes folder, read lazily from each
/// connection's <see cref="SchemaCatalog"/>. Opening a connection makes it the active one (one token session at a
/// time). Load failures show inline with their real code. The filter flattens the tree to matching tables and columns
/// across what has been introspected, and introspects the rest of the active connection in the background.
/// </summary>
public sealed partial class ExplorerViewModel : ObservableObject, IDisposable
{
    private readonly ConnectionsViewModel _connections;
    private readonly SchemaCatalogs _catalogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> _errors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExplorerRow> _byKey = new(StringComparer.Ordinal);
    private readonly List<ConnectionItemViewModel> _watchedItems = [];
    private IReadOnlyList<DockerPostgresContainer> _discoveredDocker = [];
    private int _rebuildPosted;
    private CancellationTokenSource? _filterLoad;
    private bool _filterSearching;
    private string? _signingInProfile;
    private volatile bool _disposed;

    public ExplorerViewModel(ConnectionsViewModel connections, SchemaCatalogs catalogs, IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(catalogs);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _connections = connections;
        _catalogs = catalogs;
        _dispatcher = dispatcher;
        foreach (var item in _connections.Items)
        {
            item.PropertyChanged += OnItemChanged;
            _watchedItems.Add(item);
        }

        _connections.Items.CollectionChanged += OnItemsChanged;
        _catalogs.Changed += OnCatalogChanged;
        Rebuild();
    }

    /// <summary>Raised by Enter or a double-click on a table.</summary>
    public event EventHandler<TableOpenRequest>? OpenTableRequested;

    /// <summary>Raised by Enter or a double-click on an unsaved discovered Docker PostgreSQL container.</summary>
    public event EventHandler<DockerPostgresContainer>? DockerContainerRequested;

    /// <summary>Updates the auto-discovered running local Docker PostgreSQL containers shown in the Local PostgreSQL section.</summary>
    public void SetDiscoveredDocker(IReadOnlyList<DockerPostgresContainer> containers)
    {
        ArgumentNullException.ThrowIfNull(containers);
        _discoveredDocker = containers;
        Rebuild();
    }

    /// <summary>The visible rows, top to bottom.</summary>
    public ResettableCollection<ExplorerRow> Rows { get; } = [];

    /// <summary>The selected row (keyboard and click).</summary>
    [ObservableProperty]
    public partial ExplorerRow? Selected { get; set; }

    /// <summary>Filters to matching tables and columns; empty shows the tree.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilter))]
    public partial string FilterText { get; set; } = string.Empty;

    public bool HasFilter => FilterText.Trim().Length > 0;

    /// <summary>Why the last refresh could not reload everything, with the real code.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRefreshError))]
    public partial string? RefreshError { get; private set; }

    public bool HasRefreshError => RefreshError is not null;

    [ObservableProperty]
    public partial bool IsRefreshing { get; private set; }

    /// <summary>The task of the last refresh, for tests.</summary>
    public Task RefreshTask { get; private set; } = Task.CompletedTask;

    /// <summary>The task of the filter's background introspection, for tests.</summary>
    public Task FilterLoadTask { get; private set; } = Task.CompletedTask;

    // Keyboard ---------------------------------------------------------------------------------------

    /// <summary>Up / Down.</summary>
    public void MoveSelection(int delta)
    {
        var selectable = Rows.Where(r => r.IsSelectable).ToList();
        if (selectable.Count == 0)
        {
            return;
        }

        var index = Selected is { } s ? selectable.IndexOf(s) : -1;
        index = index < 0 ? (delta > 0 ? 0 : selectable.Count - 1) : Math.Clamp(index + delta, 0, selectable.Count - 1);
        Selected = selectable[index];
    }

    /// <summary>Home.</summary>
    public void SelectFirst() => Selected = Rows.FirstOrDefault(r => r.IsSelectable);

    /// <summary>End.</summary>
    public void SelectLast() => Selected = Rows.LastOrDefault(r => r.IsSelectable);

    /// <summary>Right: opens a closed node, or moves into an open one.</summary>
    public void ExpandOrEnter()
    {
        if (Selected is not { } row)
        {
            return;
        }

        if (row.IsExpandable && !row.IsExpanded && !HasFilter)
        {
            Expand(row);
        }
        else
        {
            MoveSelection(1);
        }
    }

    /// <summary>Left: closes an open node, or moves to its parent.</summary>
    public void CollapseOrParent()
    {
        if (Selected is not { } row)
        {
            return;
        }

        if (row.IsExpandable && row.IsExpanded && !HasFilter)
        {
            Collapse(row);
        }
        else if (row.ParentKey is { } parent && _byKey.TryGetValue(parent, out var p))
        {
            Selected = p;
        }
    }

    /// <summary>Enter, or a double-click: opens a table in a new tab, retries a failed load, toggles any other node.</summary>
    public void Activate(ExplorerRow? row)
    {
        row ??= Selected;
        switch (row)
        {
            case TableRow t when ConnectionOf(t) is { } connection:
                OpenTableRequested?.Invoke(this, new TableOpenRequest(connection, t.Table));
                break;
            case DiscoveredDockerRow d:
                DockerContainerRequested?.Invoke(this, d.Container);
                break;
            case ExplorerErrorRow error:
                Retry(error);
                break;
            case { IsExpandable: true } when !HasFilter:
                Toggle(row);
                break;
            default:
                break;
        }
    }

    // Open and close ---------------------------------------------------------------------------------

    /// <summary>A click on the chevron.</summary>
    [RelayCommand]
    public void Toggle(ExplorerRow? row)
    {
        if (row is null || !row.IsExpandable || HasFilter)
        {
            return;
        }

        if (row.IsExpanded)
        {
            Collapse(row);
        }
        else
        {
            Expand(row);
        }
    }

    public void Expand(ExplorerRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Selected = row;
        if (row is ConnectionRow c && !c.Item.IsActive)
        {
            // One token session at a time: opening a connection makes it the active one, which then opens here
            // through ActiveConnectionChanged.
            _connections.Activate(c.Item);
            return;
        }

        _expanded.Add(row.Key);
        StartLoad(row);
        Rebuild();
    }

    public void Collapse(ExplorerRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _expanded.Remove(row.Key);
        Rebuild();
    }

    /// <summary>Closes every node.</summary>
    [RelayCommand]
    public void CollapseAll()
    {
        _expanded.Clear();
        FilterText = string.Empty;
        Rebuild();
        if (Selected is not null && !_byKey.ContainsKey(Selected.Key))
        {
            SelectFirst();
        }
    }

    /// <summary>
    /// Called by the shell after the active connection changed and its token session (and introspector) is in place:
    /// opens the active connection, closes the others and reads its schemas.
    /// </summary>
    public void ActiveConnectionChanged()
    {
        foreach (var item in _connections.Items.Where(i => !i.IsActive))
        {
            _expanded.RemoveWhere(k => k.StartsWith(ConnectionRow.KeyOf(item), StringComparison.Ordinal));
        }

        if (_connections.Active is { } active)
        {
            var key = ConnectionRow.KeyOf(active);
            _expanded.Add(key);
            ClearErrorsUnder(key);
            LoadSchemas(active.Connection, key);
            if (HasFilter)
            {
                CancelFilterLoad();
                StartFilterLoad();
            }
        }

        Rebuild();
        if (_connections.Active is { } a && _byKey.TryGetValue(ConnectionRow.KeyOf(a), out var row))
        {
            Selected = row;
        }
    }

    /// <summary>"Refresh schema": reloads everything introspected for the active connection, keeping it visible meanwhile.</summary>
    [RelayCommand]
    public void Refresh()
    {
        if (_connections.Active is not { } active)
        {
            return;
        }

        var key = ConnectionRow.KeyOf(active);
        ClearErrorsUnder(key);
        var catalog = _catalogs.Get(active.Connection);
        RefreshTask = RefreshAsync(catalog);
    }

    /// <summary>Hides expired-SSO error rows for <paramref name="profileName"/> while SSO sign-in is underway.</summary>
    public void SetSigningInProfile(string? profileName)
    {
        if (string.Equals(_signingInProfile, profileName, StringComparison.Ordinal))
        {
            return;
        }

        _signingInProfile = profileName;
        Rebuild();
    }

    /// <summary>Loads again every node that failed, for example after an AWS SSO sign-in.</summary>
    public void RetryFailed()
    {
        var failed = _errors.Keys.ToList();
        _errors.Clear();
        foreach (var key in failed)
        {
            if (!_byKey.TryGetValue(key, out var row))
            {
                continue;
            }

            StartLoad(row);
        }

        Rebuild();
    }

    /// <summary>"Retry" on an error row: loads its parent again.</summary>
    [RelayCommand]
    public void Retry(ExplorerErrorRow? row)
    {
        if (row is null || !_byKey.TryGetValue(row.ParentKey!, out var parent))
        {
            return;
        }

        _errors.Remove(parent.Key);
        if (parent is ConnectionRow c && !c.Item.IsActive)
        {
            _connections.Activate(c.Item);
            return;
        }

        StartLoad(parent);
        Rebuild();
    }

    [RelayCommand]
#pragma warning disable CA1822 // A command on the view model, bound from the row template.
    public void ToggleDetails(ExplorerErrorRow? row)
#pragma warning restore CA1822
    {
        if (row is not null)
        {
            row.IsDetailsOpen = !row.IsDetailsOpen;
        }
    }

    /// <summary>Delete: asks, inline, to delete the selected connection. Other rows ignore it.</summary>
    public bool DeleteSelected()
    {
        if (Selected is ConnectionRow { Item.IsConfirmingDelete: false } row)
        {
            row.Item.RequestDeleteCommand.Execute(null);
            return true;
        }

        return false;
    }

    /// <summary>F2: opens the selected connection in the editor.</summary>
    public bool EditSelected()
    {
        if (Selected is ConnectionRow row)
        {
            row.Item.EditCommand.Execute(null);
            return true;
        }

        return false;
    }

    /// <summary>Shift+Enter: shows or hides the details of the selected error row.</summary>
    public bool ToggleSelectedDetails()
    {
        if (Selected is ExplorerErrorRow row)
        {
            ToggleDetails(row);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        _disposed = true;
        _connections.Items.CollectionChanged -= OnItemsChanged;
        _catalogs.Changed -= OnCatalogChanged;
        foreach (var item in _watchedItems)
        {
            item.PropertyChanged -= OnItemChanged;
        }

        _watchedItems.Clear();
        CancelFilterLoad();
    }

    partial void OnFilterTextChanged(string value)
    {
        if (HasFilter)
        {
            StartFilterLoad();
        }
        else
        {
            CancelFilterLoad();
        }

        Rebuild();
    }

    // Loading ----------------------------------------------------------------------------------------

    private void StartLoad(ExplorerRow row)
    {
        if (ConnectionOf(row) is not { } connection)
        {
            return;
        }

        switch (row)
        {
            case ConnectionRow:
                LoadSchemas(connection, row.Key);
                break;
            case SchemaRow s:
                Track(row.Key, _catalogs.Get(connection).GetTablesAsync(s.Schema.Name, CancellationToken.None));
                break;
            case TableRow t:
                Track(row.Key, _catalogs.Get(connection).GetSchemaDetailAsync(t.Table.Schema, CancellationToken.None));
                break;
            default:
                break;
        }
    }

    private void LoadSchemas(ConnectionProfile connection, string key) =>
        Track(key, _catalogs.Get(connection).GetSchemasAsync(CancellationToken.None));

    /// <summary>Records a failure against the node that asked; success shows through <see cref="SchemaCatalog.Changed"/>.</summary>
    private void Track(string key, Task load) => _ = TrackAsync(key, load);

    private async Task TrackAsync(string key, Task load)
    {
        try
        {
            await load.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Switched connection, or the catalog was retired.
        }
        catch (Exception ex) when (ex is IntrospectionException or AuthException)
        {
            _dispatcher.Post(() =>
            {
                _errors[key] = ex;
                Rebuild();
            });
        }
    }

    private async Task RefreshAsync(SchemaCatalog catalog)
    {
        IsRefreshing = true;
        RefreshError = null;
        try
        {
            await catalog.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled because the catalogue was invalidated or retired.
        }
        catch (Exception ex) when (ex is IntrospectionException or AuthException)
        {
            _dispatcher.Post(() => RefreshError = "Refresh incomplete: " + Display.Failure(ex));
        }
        finally
        {
            _dispatcher.Post(() =>
            {
                IsRefreshing = false;
                Rebuild();
            });
        }
    }

    /// <summary>
    /// The filter searches the whole catalogue, so the active connection's tables (one round trip) and then each
    /// schema's columns are introspected in the background; matches appear as they arrive.
    /// </summary>
    private void StartFilterLoad()
    {
        if (_connections.Active is not { } active || _filterLoad is not null)
        {
            return;
        }

        var catalog = _catalogs.Get(active.Connection);
        if (!catalog.CanLoad)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _filterLoad = cts;
        _filterSearching = true;
        FilterLoadTask = RunFilterLoadAsync(catalog, cts);
    }

    private async Task RunFilterLoadAsync(SchemaCatalog catalog, CancellationTokenSource cts)
    {
        await LoadForFilterAsync(catalog, cts.Token).ConfigureAwait(false);
        _dispatcher.Post(() =>
        {
            if (_disposed || !ReferenceEquals(_filterLoad, cts))
            {
                return;
            }

            _filterLoad = null;
            _filterSearching = false;
            cts.Dispose();
            Rebuild();
        });
    }

    private static async Task LoadForFilterAsync(SchemaCatalog catalog, CancellationToken cancellationToken)
    {
        try
        {
            var schemas = await catalog.GetSchemasAsync(cancellationToken).ConfigureAwait(false);
            await catalog.LoadAllTablesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var schema in schemas.Where(s => s.HasUsage && s.TableCount > 0))
            {
                try
                {
                    await catalog.GetSchemaDetailAsync(schema.Name, cancellationToken).ConfigureAwait(false);
                }
                catch (IntrospectionException)
                {
                    // That schema's columns stay unsearchable; its tables are still matched by name.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Filter changed or cleared while background loading was in flight.
        }
        catch (Exception ex) when (ex is IntrospectionException or AuthException)
        {
            // The tree shows the failure when that node is opened; the filter matches what it has.
        }
    }

    private void CancelFilterLoad()
    {
        if (_filterLoad is { } cts)
        {
            cts.Cancel();
            cts.Dispose();
            _filterLoad = null;
        }

        _filterSearching = false;
    }

    private void ClearErrorsUnder(string key)
    {
        foreach (var k in _errors.Keys.Where(k => k.StartsWith(key, StringComparison.Ordinal)).ToList())
        {
            _errors.Remove(k);
        }
    }

    // Change notifications ---------------------------------------------------------------------------

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var item in e.OldItems?.OfType<ConnectionItemViewModel>() ?? [])
        {
            item.PropertyChanged -= OnItemChanged;
            _watchedItems.Remove(item);
            _catalogs.Remove(item.Connection.Id);
            _expanded.RemoveWhere(k => k.StartsWith(ConnectionRow.KeyOf(item), StringComparison.Ordinal));
        }

        foreach (var item in e.NewItems?.OfType<ConnectionItemViewModel>() ?? [])
        {
            item.PropertyChanged += OnItemChanged;
            _watchedItems.Add(item);
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var item in _watchedItems)
            {
                item.PropertyChanged -= OnItemChanged;
            }

            _watchedItems.Clear();
            foreach (var item in _connections.Items)
            {
                item.PropertyChanged += OnItemChanged;
                _watchedItems.Add(item);
            }
        }

        Rebuild();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionItemViewModel.IsConfirmingDelete) or nameof(ConnectionItemViewModel.Connection)
            or nameof(ConnectionItemViewModel.IsActive))
        {
            Rebuild();
        }
    }

    private void OnCatalogChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // Coalesce bursts (loading started, finished) into one rebuild on the UI thread.
        if (Interlocked.Exchange(ref _rebuildPosted, 1) == 0)
        {
            _dispatcher.Post(() =>
            {
                Volatile.Write(ref _rebuildPosted, 0);
                if (!_disposed)
                {
                    Rebuild();
                }
            });
        }
    }

    // Rows -------------------------------------------------------------------------------------------

    private ConnectionProfile? ConnectionOf(ExplorerRow row)
    {
        for (ExplorerRow? r = row; r is not null; r = r.ParentKey is { } p ? _byKey.GetValueOrDefault(p) : null)
        {
            if (r is ConnectionRow c)
            {
                return c.Item.Connection;
            }
        }

        return null;
    }

    private static bool MatchesDocker(DockerPostgresContainer c, string filter) =>
        filter.Length == 0
        || c.ContainerName.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || c.Image.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || c.Host.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || c.Port.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(filter, StringComparison.OrdinalIgnoreCase)
        || c.Database.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || c.Username.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || "local".Contains(filter, StringComparison.OrdinalIgnoreCase)
        || "docker".Contains(filter, StringComparison.OrdinalIgnoreCase);

    private void Rebuild()
    {
        var selectedKey = Selected?.Key;
        var selectedIndex = Selected is { } sel ? Rows.IndexOf(sel) : -1;
        var rows = new List<ExplorerRow>();
        var filter = FilterText.Trim();
        var dsqlItems = _connections.Items.Where(i => !i.IsLocalPostgres).ToList();
        var localItems = _connections.Items.Where(i => i.IsLocalPostgres).ToList();
        var unsavedDocker = _discoveredDocker
            .Where(c => _connections.FindLocal(c.Host, c.Port, c.Database, c.Username) is null && MatchesDocker(c, filter))
            .ToList();
        var showSections = localItems.Count > 0 || unsavedDocker.Count > 0;

        if (!showSections)
        {
            foreach (var item in _connections.Items)
            {
                if (filter.Length > 0)
                {
                    AddFiltered(rows, item, filter);
                }
                else
                {
                    AddTree(rows, item);
                }
            }
        }
        else
        {
            if (dsqlItems.Count > 0)
            {
                rows.Add(new ExplorerSectionHeaderRow("sec:dsql", "Aurora DSQL"));
                foreach (var item in dsqlItems)
                {
                    if (filter.Length > 0)
                    {
                        AddFiltered(rows, item, filter);
                    }
                    else
                    {
                        AddTree(rows, item);
                    }
                }
            }

            rows.Add(new ExplorerSectionHeaderRow("sec:local", "Local PostgreSQL"));
            foreach (var item in localItems)
            {
                if (filter.Length > 0)
                {
                    AddFiltered(rows, item, filter);
                }
                else
                {
                    AddTree(rows, item);
                }
            }

            foreach (var container in unsavedDocker)
            {
                rows.Add(new DiscoveredDockerRow(container, filter.Length > 0 ? filter : null));
            }
        }

        _byKey.Clear();
        foreach (var r in rows)
        {
            _byKey[r.Key] = r;
        }

        Rows.ReplaceAll(rows);
        Selected = selectedKey is not null && _byKey.TryGetValue(selectedKey, out var same) ? same
            : selectedIndex >= 0 && Rows.Count > 0 ? Rows.Skip(Math.Min(selectedIndex, Rows.Count - 1)).FirstOrDefault(r => r.IsSelectable)
                ?? Rows.LastOrDefault(r => r.IsSelectable)
            : null;
    }

    private SchemaCatalog? CatalogFor(ConnectionItemViewModel item) =>
        _catalogs.Find(item.Connection.Id) is { } c && SchemaCatalogs.SameTarget(c.Connection, item.Connection) ? c : null;

    private void AddTree(List<ExplorerRow> rows, ConnectionItemViewModel item)
    {
        var key = ConnectionRow.KeyOf(item);
        var open = _expanded.Contains(key);
        rows.Add(new ConnectionRow(item, null) { IsExpanded = open });
        if (item.IsConfirmingDelete)
        {
            rows.Add(new DeleteConfirmRow(item));
        }

        if (!open)
        {
            return;
        }

        var catalog = CatalogFor(item);
        if (AddError(rows, key, 1, item.Connection.AwsProfile))
        {
            return;
        }

        if (catalog?.Schemas is not { } schemas)
        {
            rows.Add(Loading(key, 1));
            return;
        }

        if (schemas.Count == 0)
        {
            rows.Add(new ExplorerMessageRow(key + "/~", 1, key, ExplorerMessageKind.Empty, "No schemas"));
        }

        foreach (var schema in schemas)
        {
            var sKey = $"{key}/s:{schema.Name}";
            var sOpen = _expanded.Contains(sKey);
            rows.Add(new SchemaRow(sKey, key, schema, null) { IsExpanded = sOpen });
            if (!sOpen || AddError(rows, sKey, 2, item.Connection.AwsProfile))
            {
                continue;
            }

            if (catalog.TablesOf(schema.Name) is not { } tables)
            {
                rows.Add(Loading(sKey, 2));
                continue;
            }

            if (tables.Count == 0)
            {
                rows.Add(new ExplorerMessageRow(sKey + "/~", 2, sKey, ExplorerMessageKind.Empty, "No tables"));
            }

            foreach (var table in tables)
            {
                AddTable(rows, catalog, sKey, table, item.Connection.AwsProfile);
            }
        }
    }

    private void AddTable(List<ExplorerRow> rows, SchemaCatalog catalog, string sKey, TableSummary table, string awsProfile)
    {
        var tKey = $"{sKey}/t:{table.Name}";
        var tOpen = _expanded.Contains(tKey);
        rows.Add(new TableRow(tKey, sKey, table, null) { IsExpanded = tOpen });
        if (!tOpen || AddError(rows, tKey, 3, awsProfile))
        {
            return;
        }

        if (catalog.DetailOf(table.Schema) is not { } detail)
        {
            rows.Add(Loading(tKey, 3));
            return;
        }

        if (!detail.Tables.TryGetValue(table.Name, out var t) || t.Columns.Count == 0)
        {
            rows.Add(new ExplorerMessageRow(tKey + "/~", 3, tKey, ExplorerMessageKind.Empty, "No columns visible"));
            return;
        }

        foreach (var column in t.Columns)
        {
            rows.Add(new ColumnRow($"{tKey}/col:{column.Name}", tKey, column, null));
        }

        var iKey = tKey + "/indexes";
        var iOpen = _expanded.Contains(iKey) && t.Indexes.Count > 0;
        rows.Add(new IndexFolderRow(iKey, tKey, t.Indexes.Count) { IsExpanded = iOpen });
        if (iOpen)
        {
            foreach (var index in t.Indexes)
            {
                rows.Add(new IndexRow($"{iKey}/i:{index.Name}", iKey, index));
            }
        }
    }

    private void AddFiltered(List<ExplorerRow> rows, ConnectionItemViewModel item, string filter)
    {
        var key = ConnectionRow.KeyOf(item);
        var catalog = CatalogFor(item);
        var start = rows.Count;
        var schemas = catalog?.Schemas ?? [];
        foreach (var schema in schemas)
        {
            var tables = catalog!.TablesOf(schema.Name);
            if (tables is null)
            {
                continue;
            }

            var sKey = $"{key}/s:{schema.Name}";
            var schemaAdded = false;
            foreach (var table in tables)
            {
                // Runs per keystroke over every cached table: no allocation unless something matches.
                var columns = catalog.DetailOf(table.Schema, table.Name)?.Columns ?? [];
                var tableMatches = QualifiedNameContains(table, filter);
                var anyColumn = false;
                foreach (var c in columns)
                {
                    if (c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        anyColumn = true;
                        break;
                    }
                }

                if (!tableMatches && !anyColumn)
                {
                    continue;
                }

                var matchingColumns = anyColumn
                    ? columns.Where(c => c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList()
                    : [];

                if (!schemaAdded)
                {
                    rows.Add(new SchemaRow(sKey, key, schema, filter) { IsExpanded = true });
                    schemaAdded = true;
                }

                var tKey = $"{sKey}/t:{table.Name}";
                rows.Add(new TableRow(tKey, sKey, table, filter) { IsExpanded = matchingColumns.Count > 0 });
                foreach (var column in matchingColumns)
                {
                    rows.Add(new ColumnRow($"{tKey}/col:{column.Name}", tKey, column, filter));
                }
            }
        }

        var searching = item.IsActive && _filterSearching;
        var anyMatch = rows.Count > start;
        if (!anyMatch && !searching)
        {
            return;
        }

        rows.Insert(start, new ConnectionRow(item, filter) { IsExpanded = true });
        if (searching)
        {
            rows.Add(new ExplorerMessageRow(key + "/searching", 1, key, ExplorerMessageKind.Loading, "Introspecting…"));
        }
    }

    // "schema.table" contains the filter, without building the string: either part holds it, or it spans the separator
    // (tried at every dot of the filter, since a name may itself contain dots).
    private static bool QualifiedNameContains(TableSummary table, string filter)
    {
        if (table.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || table.Schema.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dot = filter.IndexOf('.', StringComparison.Ordinal);
        while (dot >= 0)
        {
            var before = filter.AsSpan(0, dot);
            var after = filter.AsSpan(dot + 1);
            if (table.Schema.AsSpan().EndsWith(before, StringComparison.OrdinalIgnoreCase)
                && table.Name.AsSpan().StartsWith(after, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            dot = filter.IndexOf('.', dot + 1);
        }

        return false;
    }


    private bool AddError(List<ExplorerRow> rows, string key, int depth, string awsProfile)
    {
        if (!_errors.TryGetValue(key, out var ex))
        {
            return false;
        }

        if (ex is AuthException { Kind: AuthFailureKind.SsoExpired }
            && _signingInProfile is not null
            && string.Equals(awsProfile, _signingInProfile, StringComparison.Ordinal))
        {
            rows.Add(new ExplorerMessageRow(key + "/…", depth, key, ExplorerMessageKind.Loading, "Signing in with AWS SSO…"));
            return true;
        }

        rows.Add(ex switch
        {
            IntrospectionException i => new ExplorerErrorRow(key + "/!", depth, key, i.Code, i.Message, i.Hint),
            AuthException a => new ExplorerErrorRow(key + "/!", depth, key, a.Code, a.Message,
                a.Kind == AuthFailureKind.SsoExpired ? "Sign in from the bar at the bottom of the window, then retry." : null),
            _ => new ExplorerErrorRow(key + "/!", depth, key, ex.GetType().Name, ex.Message, null),
        });
        return true;
    }

    private static ExplorerMessageRow Loading(string parentKey, int depth) =>
        new(parentKey + "/…", depth, parentKey, ExplorerMessageKind.Loading, "Introspecting…");
}
