using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Core.Sql;

namespace Stoat.App.ViewModels;

/// <summary>One suggestion as the popover shows it: glyph, label with the typed part bold, detail.</summary>
public sealed partial class CompletionRow(CompletionItem item) : ObservableObject
{
    public CompletionItem Item { get; } = item;

    public string Glyph => Item.Glyph;

    public bool IsTable => Item.Kind is CompletionKind.Table or CompletionKind.View;

    public bool IsColumn => Item.Kind == CompletionKind.Column;

    public bool IsSchema => Item.Kind == CompletionKind.Schema;

    public bool IsFunction => Item.Kind == CompletionKind.Function;

    public bool IsKeyword => Item.Kind == CompletionKind.Keyword;

    public string LabelBefore => Item.MatchStart < 0 ? Item.Label : Item.Label[..Item.MatchStart];

    public string LabelMatch => Item.MatchStart < 0 ? string.Empty : Item.Label.Substring(Item.MatchStart, Item.MatchLength);

    public string LabelAfter => Item.MatchStart < 0 ? string.Empty : Item.Label[(Item.MatchStart + Item.MatchLength)..];

    public string Detail => Item.Detail;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string AutomationName => $"{Item.Kind} {Item.Label}" + (Item.Detail.Length > 0 ? $", {Item.Detail}" : string.Empty);
}

/// <summary>The text edit that applying a suggestion makes.</summary>
public sealed record CompletionEdit(int Start, int Length, string Text);

/// <summary>
/// The completion popover. The editor asks for suggestions as the user types; answers come from the cached catalogue
/// at once. When the position needs schemas or columns not loaded yet, it shows keywords with a spinner line, loads
/// them in the background and updates the list when they arrive. Typing is never blocked.
/// </summary>
public sealed partial class CompletionViewModel : ObservableObject, IDisposable
{
    private readonly SchemaCatalogs _catalogs;
    private readonly IUiDispatcher _dispatcher;
    private ConnectionProfile? _connection;
    private string _text = string.Empty;
    private int _caret;
    private CompletionResult _result = CompletionResult.Empty(0);
    private int _generation;
    private bool _explicit;
    private int _changePosted;
    private volatile bool _disposed;

    public CompletionViewModel(SchemaCatalogs catalogs, IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(catalogs);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _catalogs = catalogs;
        _dispatcher = dispatcher;
        _catalogs.Changed += OnCatalogsChanged;
    }

    public void Dispose()
    {
        _disposed = true;
        _catalogs.Changed -= OnCatalogsChanged;
    }

    private void OnCatalogsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _changePosted, 1) == 0)
        {
            _dispatcher.Post(() =>
            {
                Volatile.Write(ref _changePosted, 0);
                if (!_disposed)
                {
                    CatalogueChanged?.Invoke(this, EventArgs.Empty);
                }
            });
        }
    }

    /// <summary>A catalogue gained or lost names; raised on the UI thread, so the editor can recolour.</summary>
    public event EventHandler? CatalogueChanged;

    /// <summary>Schema and table names cached for <paramref name="connection"/>, for highlighting. Loads nothing.</summary>
    public IReadOnlySet<string> RelationNames(ConnectionProfile? connection)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (connection is null || _catalogs.Find(connection.Id) is not { } catalog)
        {
            return names;
        }

        foreach (var schema in catalog.Schemas ?? [])
        {
            names.Add(schema.Name);
            foreach (var table in catalog.TablesOf(schema.Name) ?? [])
            {
                names.Add(table.Name);
            }
        }

        return names;
    }

    public ObservableCollection<CompletionRow> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    /// <summary>At least one suggestion is listed.</summary>
    [ObservableProperty]
    public partial bool HasItems { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Doc), nameof(HasDoc))]
    public partial CompletionRow? Selected { get; private set; }

    /// <summary>Waiting for the catalogue: keywords only, with a spinner line.</summary>
    [ObservableProperty]
    public partial bool IsIntrospecting { get; private set; }

    /// <summary>Nothing matched: <see cref="EmptyText"/> says what was searched, with Refresh.</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    [ObservableProperty]
    public partial string EmptyText { get; private set; } = string.Empty;

    public string Doc => Selected?.Item.Doc ?? string.Empty;

    public bool HasDoc => Doc.Length > 0;

    /// <summary>The background catalogue load started by the last request, for tests.</summary>
    public Task LoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Suggestions for the caret. <paramref name="explicitRequest"/> is Ctrl+Space; otherwise the popover opens only
    /// while a word or a dot is being typed, and closes when there is nothing to offer.
    /// </summary>
    public void Request(ConnectionProfile? connection, string text, int caret, bool explicitRequest)
    {
        ArgumentNullException.ThrowIfNull(text);
        _connection = connection;
        _text = text;
        _caret = caret;
        _explicit = explicitRequest || (_explicit && IsOpen);
        var generation = ++_generation;
        var catalog = _catalogs.Peek(connection);
        var result = SqlCompletion.Complete(text, caret, catalog);
        if (result.Context == CompletionContext.None
            || (!_explicit && result.Prefix.Length == 0 && result.Context == CompletionContext.General))
        {
            Close();
            return;
        }

        Show(result, catalog);
        if (result.IsIntrospecting && catalog is { CanLoad: true })
        {
            LoadTask = LoadAsync(catalog, result, generation);
        }
    }

    /// <summary>
    /// Called as the user keeps typing or moves the caret while the popover is open. A popover opened by typing closes
    /// once no word is being typed; one opened with Ctrl+Space stays until Esc or there is nothing to offer.
    /// </summary>
    public void Update(string text, int caret)
    {
        if (IsOpen)
        {
            Request(_connection, text, caret, explicitRequest: false);
        }
    }

    public void Move(int delta)
    {
        if (Items.Count == 0)
        {
            return;
        }

        var index = Math.Clamp((Selected is { } s ? Items.IndexOf(s) : -1) + delta, 0, Items.Count - 1);
        var row = Items[index];
        Select(row);
        HighlightAnnouncement = Display.Position(row.AutomationName, index, Items.Count);
    }

    /// <summary>
    /// The selected suggestion and its place, e.g. "Table orders, sales, 3 of 12", for a polite live region (focus
    /// stays in the editor). Set when the arrows move the selection; cleared when the list changes or closes.
    /// </summary>
    [ObservableProperty]
    public partial string HighlightAnnouncement { get; private set; } = string.Empty;

    /// <summary>Enter or Tab: the edit for the selected suggestion, and closes.</summary>
    public CompletionEdit? Accept(CompletionRow? row = null)
    {
        row ??= Selected;
        if (!IsOpen || row is null)
        {
            return null;
        }

        var edit = new CompletionEdit(_result.ReplaceStart, _result.ReplaceLength, row.Item.InsertText);
        Close();
        return edit;
    }

    [RelayCommand]
    public void Close()
    {
        _generation++;
        _explicit = false;
        IsOpen = false;
        IsIntrospecting = false;
        IsEmpty = false;
        Items.Clear();
        HasItems = false;
        HighlightAnnouncement = string.Empty;
        Selected = null;
    }

    /// <summary>"Refresh" in the empty state: the catalogue may be stale.</summary>
    [RelayCommand]
    public void RefreshCatalogue()
    {
        if (_connection is null)
        {
            return;
        }

        var catalog = _catalogs.Peek(_connection);
        if (catalog is not { CanLoad: true })
        {
            return;
        }

        IsIntrospecting = true;
        IsEmpty = false;
        var generation = _generation;
        LoadTask = RunThenRecomputeAsync(() => catalog.RefreshAsync(CancellationToken.None), generation);
    }

    private void Select(CompletionRow? row)
    {
        if (Selected is { } old)
        {
            old.IsSelected = false;
        }

        Selected = row;
        if (row is not null)
        {
            row.IsSelected = true;
        }
    }

    private void Show(CompletionResult result, SchemaCatalog? catalog)
    {
        _result = result;
        HighlightAnnouncement = string.Empty;
        Items.Clear();
        foreach (var item in result.Items.Take(200))
        {
            Items.Add(new CompletionRow(item));
        }

        HasItems = Items.Count > 0;

        // Spinner only while something can actually be loaded.
        IsIntrospecting = result.IsIntrospecting && catalog is { CanLoad: true };
        IsEmpty = Items.Count == 0 && !IsIntrospecting;
        EmptyText = result.Prefix.Length > 0
            ? $"No {result.Searched} match \"{result.Prefix}\""
            : $"No {result.Searched}";
        Select(Items.FirstOrDefault());
        IsOpen = true;
    }

    private Task LoadAsync(SchemaCatalog catalog, CompletionResult result, int generation, int attempt = 1)
    {
        async Task Load()
        {
            if (result.NeedsSchemaList)
            {
                await catalog.GetSchemasAsync(CancellationToken.None).ConfigureAwait(false);
            }

            foreach (var schema in result.MissingSchemas)
            {
                await catalog.GetTablesAsync(schema, CancellationToken.None).ConfigureAwait(false);
                if (result.Context != CompletionContext.Relation)
                {
                    await catalog.GetSchemaDetailAsync(schema, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        return RunThenRecomputeAsync(Load, generation, attempt);
    }

    /// <summary>Runs a load, then recomputes the open list; a position needing more (schemas, then columns) loads again, a few times at most.</summary>
    private async Task RunThenRecomputeAsync(Func<Task> load, int generation, int attempt = 1)
    {
        var failed = false;
        try
        {
            await load().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IntrospectionException or AuthException)
        {
            // The explorer shows the failure; completion falls back to what it has.
            failed = true;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed || generation != _generation || !IsOpen)
            {
                return;
            }

            var catalog = _catalogs.Peek(_connection);
            var result = SqlCompletion.Complete(_text, _caret, catalog);
            Show(result, failed ? null : catalog);
            if (failed)
            {
                IsIntrospecting = false;
            }
            else if (result.IsIntrospecting && catalog is { CanLoad: true } && attempt < 3)
            {
                LoadTask = LoadAsync(catalog, result, generation, attempt + 1);
            }
            else if (result.IsIntrospecting)
            {
                IsIntrospecting = false;
            }
        });
    }
}
