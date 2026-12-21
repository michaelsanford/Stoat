using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Controls;
using Stoat.App.Input;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Core.Schema;

namespace Stoat.App.ViewModels;

/// <summary>
/// The three-pane shell: AWS context and saved connections in the explorer, the connection dialog, and the
/// token state in the status bar and auth banner. Auth problems never tear the shell down. When the user picks a
/// profile or connection whose AWS SSO session has expired, sign-in starts by itself (the browser opens on the
/// verification page); when a session expires in the background, the banner offers it instead.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly ConnectionFormFactory _forms;
    private readonly ITokenSessionFactory _sessions;
    private readonly SchemaCatalogs _catalogs;
    private readonly ISchemaIntrospectorFactory _introspectors;
    private readonly IUiDispatcher _dispatcher;
    private int _paletteRefreshPosted;
    private readonly IQueryExecutorFactory _executors;
    private readonly SettingsService _settings;
    private readonly CodeFontService _fonts;
    private readonly ILocalPasswordStore? _localPasswords;
    private ITokenSession? _session;
    private QueryHost? _host;
    private SchemaCatalog? _attached;
    private QueryTabViewModel? _watchedTab;

    public MainWindowViewModel(
        ThemeService themes,
        ProfileSwitcherViewModel profiles,
        ConnectionsViewModel connections,
        AuthStatusViewModel auth,
        ConnectionFormFactory forms,
        ITokenSessionFactory sessions,
        ExplorerViewModel explorer,
        QueryTabsViewModel queries,
        SchemaCatalogs catalogs,
        ISchemaIntrospectorFactory introspectors,
        CommandPaletteViewModel palette,
        ExecutionViewModel execution,
        IQueryExecutorFactory executors,
        IUiDispatcher dispatcher,
        CrashNoticeViewModel crash,
        SettingsService settings,
        CodeFontService fonts,
        ILocalPasswordStore? localPasswords = null)
    {
        ArgumentNullException.ThrowIfNull(themes);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(explorer);
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentNullException.ThrowIfNull(catalogs);
        ArgumentNullException.ThrowIfNull(introspectors);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(executors);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(crash);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(fonts);
        Themes = themes;
        Profiles = profiles;
        Connections = connections;
        Auth = auth;
        _forms = forms;
        _sessions = sessions;
        Explorer = explorer;
        Queries = queries;
        _catalogs = catalogs;
        _introspectors = introspectors;
        Palette = palette;
        Execution = execution;
        _executors = executors;
        _dispatcher = dispatcher;
        Crash = crash;
        _settings = settings;
        _fonts = fonts;
        _localPasswords = localPasswords;

        Themes.PropertyChanged += OnThemesChanged;
        Profiles.ClusterChosen += OnClusterChosen;
        Profiles.DockerContainerChosen += OnDockerContainerChosen;
        Profiles.DockerContainersChanged += OnDockerContainersChanged;
        Profiles.NewConnectionRequested += (_, _) => NewConnection();
        Profiles.PropertyChanged += OnContextSourceChanged;
        Profiles.SignInNeeded += (_, e) => Auth.RequestSignIn(e.ProfileName, start: e.UserInitiated);
        Connections.EditRequested += (_, c) => _ = OpenFormAsync(c, null);
        Connections.PropertyChanged += OnConnectionsChanged;
        Auth.PropertyChanged += OnAuthChanged;
        Auth.SignedIn += (_, _) =>
        {
            Profiles.RetryClusters();
            Explorer.RetryFailed();
        };
        Auth.PasswordProvided += (_, _) =>
        {
            if (Connections.Active is { } active)
            {
                StartSession(active.Connection);
            }
        };
        Explorer.OpenTableRequested += (_, e) => Queries.OpenTable(e.Connection, e.Table);
        Explorer.DockerContainerRequested += OnDockerContainerChosen;
        Queries.PropertyChanged += OnQueriesChanged;
        Execution.ChooseConnectionRequested += (_, _) => ChooseConnection();
        Execution.ResultsTabRequested += (_, tab) => ResultsTabIndex = (int)tab;
        Execution.EditConnectionRequested += (_, c) =>
        {
            if (Connections.Items.FirstOrDefault(i => i.Connection.Id == c.Id) is { } item)
            {
                DialogTask = OpenFormAsync(item.Connection, null);
            }
        };
        Execution.ShowTableRequested += (_, table) =>
        {
            Explorer.FilterText = table.Contains('.', StringComparison.Ordinal) ? table[(table.LastIndexOf('.') + 1)..] : table;
            FocusExplorerRequested?.Invoke(this, EventArgs.Empty);
        };

        // An auth error's fix: the user clicked it, so sign-in may open the browser.
        Execution.SignInRequested += (_, _) => _ = Auth.SignIn();
        Execution.RefreshTokenRequested += (_, _) => _ = Auth.RefreshNow();
        Palette.Configure(BuildCommands(), PaletteObjects, OpenPaletteObject);
        Palette.Opened += (_, _) => LoadForPalette();
        _catalogs.Changed += (_, _) =>
        {
            // Raised on any thread: read the palette's state only on the UI thread.
            if (Interlocked.Exchange(ref _paletteRefreshPosted, 1) == 0)
            {
                _dispatcher.Post(() =>
                {
                    Volatile.Write(ref _paletteRefreshPosted, 0);
                    if (Palette.IsOpen)
                    {
                        Palette.Refresh();
                    }
                });
            }
        };
    }

    /// <summary>Raised when the explorer trigger is used while the explorer itself lists the profiles.</summary>
    public event EventHandler? FocusProfilesRequested;

    public ThemeService Themes { get; }

    public ProfileSwitcherViewModel Profiles { get; }

    public ConnectionsViewModel Connections { get; }

    public AuthStatusViewModel Auth { get; }

    /// <summary>The object tree: connections, schemas, tables, columns and indexes.</summary>
    public ExplorerViewModel Explorer { get; }

    /// <summary>The editor tabs.</summary>
    public QueryTabsViewModel Queries { get; }

    /// <summary>The command palette.</summary>
    public CommandPaletteViewModel Palette { get; }

    /// <summary>Run, Explain and Cancel, the results and the history.</summary>
    public ExecutionViewModel Execution { get; }

    /// <summary>The "Stoat closed unexpectedly" banner after a crash.</summary>
    public CrashNoticeViewModel Crash { get; }

    /// <summary>Raised to move focus to the explorer's filter box (Ctrl+Shift+F).</summary>
    public event EventHandler? FocusExplorerFilterRequested;

    /// <summary>Raised to move focus to the object tree.</summary>
    public event EventHandler? FocusExplorerRequested;

    /// <summary>Raised to move focus to the next (+1) or previous (-1) pane: F6 and Shift+F6, or the palette.</summary>
    public event EventHandler<int>? CyclePaneRequested;

    public static string NextPaneKeys => "F6";

    public static string PreviousPaneKeys => "Shift+F6";

    /// <summary>Name of the active theme, shown on the status bar button that opens the theme picker.</summary>
    public string ThemeName => Themes.Current.Name;

    /// <summary>Every theme, for the status bar's theme picker.</summary>
    public static IReadOnlyList<StoatTheme> ThemeChoices => ThemeService.Themes;

    /// <summary>
    /// The theme highlighted in the picker. Moving through the list previews each theme; <see cref="CommitThemePick"/>
    /// keeps the highlighted one and <see cref="EndThemePick"/> goes back to the theme in use when the picker opened.
    /// </summary>
    public StoatTheme SelectedTheme
    {
        get => Themes.Current;
        set
        {
            if (value is not null && _themeBeforePick is not null)
            {
                Themes.Preview(value);
            }
        }
    }

    private StoatTheme? _themeBeforePick;

    /// <summary>The picker opened: remember the theme to return to if nothing is chosen.</summary>
    public void BeginThemePick() => _themeBeforePick = Themes.Current;

    /// <summary>Keeps (and saves) the highlighted theme.</summary>
    public void CommitThemePick()
    {
        _themeBeforePick = null;
        Themes.Apply(Themes.Current);
    }

    /// <summary>The picker closed: without a choice, the theme in use when it opened comes back.</summary>
    public void EndThemePick()
    {
        if (_themeBeforePick is { } before)
        {
            _themeBeforePick = null;
            Themes.Preview(before);
        }
    }

    /// <summary>The selected tab's caret, for the status bar.</summary>
    public string CursorText => Queries.Selected?.CursorText ?? "Ln 1, Col 1";

    public static string NewTabKeys { get; } = KeyCaps.Command("T");

    public static string CloseTabKeys { get; } = KeyCaps.Command("W");

    public static string SaveKeys { get; } = KeyCaps.Command("S");

    public static string FormatKeys { get; } = "Shift+Alt+F";

    public static string FilterKeys { get; } = KeyCaps.Command("Shift+F");

    public static string FormatToolTip { get; } = $"Format SQL ({FormatKeys})";

    public static string NewTabToolTip { get; } = $"New tab ({NewTabKeys})";

    public static string NoTabsText { get; } = $"Open a table from the explorer, or press {NewTabKeys} for a new query.";

    public static string RunKeys { get; } = KeyCaps.Command("Enter");

    public static string ExplainKeys { get; } = KeyCaps.Command("Shift+E");

    public static string RunToolTip { get; } = $"Run the selection, or the statement at the cursor ({RunKeys})";

    public static string ExplainToolTip { get; } = $"EXPLAIN ANALYZE the statement at the cursor, rolled back ({ExplainKeys})";

    public static string CompleteKeys { get; } = KeyCaps.Control("Space");

    public static string PaletteKeys { get; } = KeyCaps.Command("K");

    public static string PaletteToolTip { get; } = $"Command palette ({PaletteKeys})";

    public static string NewConnectionKeys => ProfileSwitcherViewModel.NewConnectionKeys;

    public static string NewConnectionToolTip { get; } = $"New connection ({ProfileSwitcherViewModel.NewConnectionKeys})";

    /// <summary>The connection dialog while open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDialogOpen))]
    public partial ConnectionFormViewModel? Dialog { get; private set; }

    public bool IsDialogOpen => Dialog is not null || SettingsDialog is not null;

    /// <summary>The Settings dialog while open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDialogOpen), nameof(IsSettingsOpen))]
    public partial SettingsViewModel? SettingsDialog { get; private set; }

    public bool IsSettingsOpen => SettingsDialog is not null;

    public static string SettingsKeys => SettingsViewModel.OpenKeys;

    /// <summary>No saved connections yet: the explorer lists discovered profiles instead of an empty wizard.</summary>
    public bool ShowZeroConfig => Connections.IsEmpty;

    // Explorer header (profile switcher trigger) ------------------------------------------------

    public string ContextTitle =>
        Connections.Active?.Name ?? Profiles.SelectedCluster?.Cluster.Id ?? "No connection";

    public string ContextDetail =>
        Connections.Active is { } a ? a.Detail
        : Profiles.SelectedCluster is { } s ? $"{s.Profile.Name} · {s.Region}"
        : Profiles.HasProfiles ? "Choose a profile" : "No profile";

    public EnvironmentKind? ContextEnvironment => Connections.Active?.Environment;

    public bool IsContextLocal => Connections.Active?.IsLocalPostgres == true;

    public StatusDotKind ContextDot => Connections.Active?.Status ?? StatusDotKind.Idle;

    public string ContextAutomationName => $"AWS context: {ContextTitle}, {ContextDetail}. Choose a profile and cluster";

    /// <summary>
    /// The switcher popover. Never while the explorer already lists the profiles inline (no saved connections), where
    /// it would repeat the same list.
    /// </summary>
    public bool IsSwitcherPopupOpen => Profiles.IsOpen && !ShowZeroConfig;

    /// <summary>The explorer trigger: opens or closes the switcher, or moves to the inline list when that is showing.</summary>
    [RelayCommand]
    public void ToggleSwitcher()
    {
        if (ShowZeroConfig)
        {
            Profiles.Close();
            FocusProfilesRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        Profiles.Toggle();
    }

    /// <summary>The task of the most recent dialog, for tests.</summary>
    public Task DialogTask { get; private set; } = Task.CompletedTask;

    /// <summary>Selected tab in the results pane: 0 Results, 1 Messages, 2 Plan, 3 History.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResultsTab), nameof(IsMessagesTab), nameof(IsPlanTab), nameof(IsHistoryTab))]
    public partial int ResultsTabIndex { get; set; }

    public bool IsResultsTab => ResultsTabIndex == 0;

    public bool IsMessagesTab => ResultsTabIndex == 1;

    public bool IsPlanTab => ResultsTabIndex == 2;

    public bool IsHistoryTab => ResultsTabIndex == 3;

    /// <summary>Loads saved connections off the UI thread.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // The AWS files are read once here; after that the config source's watcher keeps the list current.
        await Task.WhenAll(Connections.LoadAsync(cancellationToken), Profiles.ReloadAsync());
        SeedDiscoveredDockerPasswords();
        RaiseContextChanged();
    }

    /// <summary>Opens the new-connection dialog, seeded with the cluster chosen in the switcher, if any.</summary>
    [RelayCommand]
    public void NewConnection()
    {
        if (IsDialogOpen)
        {
            return;
        }

        Profiles.Close();
        var seed = Profiles.SelectedCluster is { } s ? new ConnectionFormSeed(s.Profile.Name, s.Region, s.Cluster) : null;
        DialogTask = OpenFormAsync(null, seed);
    }

    /// <summary>Opens the new-connection dialog in Local PostgreSQL mode.</summary>
    [RelayCommand]
    public void NewLocalConnection()
    {
        if (IsDialogOpen)
        {
            return;
        }

        Profiles.Close();
        DialogTask = OpenFormAsync(null, new ConnectionFormSeed(null, null, null, Kind: ConnectionKind.LocalPostgres));
    }

    /// <summary>Ctrl+, / Cmd+, and the palette's Settings command. Changes apply as they are made.</summary>
    [RelayCommand]
    public void OpenSettings()
    {
        if (IsDialogOpen)
        {
            return;
        }

        Profiles.Close();
        Queries.Completion.Close();
        Palette.Close();
        var settings = new SettingsViewModel(_settings, Themes, _fonts, _dispatcher);
        settings.Closed += (_, _) =>
        {
            if (ReferenceEquals(SettingsDialog, settings))
            {
                SettingsDialog = null;
            }

            settings.Dispose();
        };
        SettingsDialog = settings;
    }

    /// <summary>Ctrl+K / Cmd+K.</summary>
    [RelayCommand]
    private void OpenCommandPalette()
    {
        if (!IsDialogOpen && !Palette.IsOpen)
        {
            Profiles.Close();
            Queries.Completion.Close();
            Palette.Open();
        }
    }

    /// <summary>Ctrl+T: a blank tab on the active connection.</summary>
    [RelayCommand]
    public void NewTab()
    {
        if (!IsDialogOpen)
        {
            Queries.NewTab(Connections.Active?.Connection).RequestFocus();
        }
    }

    /// <summary>Ctrl+W.</summary>
    [RelayCommand]
    public void CloseTab()
    {
        if (IsDialogOpen)
        {
            return;
        }

        Queries.Close(null);
    }

    /// <summary>Shift+Alt+F: formats the selection, or the whole tab.</summary>
    [RelayCommand]
    public void Format()
    {
        if (IsDialogOpen)
        {
            return;
        }

        Queries.Selected?.Format();
    }

    [RelayCommand]
    private Task<bool> SaveTab() => IsDialogOpen ? Task.FromResult(false) : Queries.SaveAsync();

    [RelayCommand]
    private void FocusExplorerFilter()
    {
        if (IsDialogOpen)
        {
            return;
        }

        FocusExplorerFilterRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Asks, inline in the explorer, whether to delete the active connection.</summary>
    private void DeleteActiveConnection()
    {
        if (Connections.Active is { } active)
        {
            active.RequestDeleteCommand.Execute(null);
            FocusExplorerRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Shows the History tab and asks, inline, whether to clear it.</summary>
    private void ClearHistory()
    {
        ResultsTabIndex = (int)ResultsTab.History;
        Execution.RequestClearHistory();
    }

    /// <summary>The "Choose connection" action on a run notice: the saved connections live in the explorer; with none saved, the switcher.</summary>
    private void ChooseConnection()
    {
        if (Connections.HasItems)
        {
            FocusExplorerRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (!Profiles.IsOpen)
        {
            ToggleSwitcher();
        }
    }

    private IReadOnlyList<PaletteCommand> BuildCommands()
    {
        bool HasTab() => Queries.HasTabs;
        bool HasActive() => Connections.Active is not null;
        bool CanExport() => Execution.ShowData && Execution.ResultSet is { IsExporting: false };
        return
        [
            new(CommandGroup.Query, "New tab", NewTabKeys, "IconPlus", NewTab),
            new(CommandGroup.Query, "Run", RunKeys, "IconPlay", Execution.Run, () => Execution.CanRun),
            new(CommandGroup.Query, "Explain", ExplainKeys, "IconExplain", Execution.Explain, () => Execution.CanRun),
            new(CommandGroup.Query, "Cancel", "Esc", "IconStop", Execution.Cancel, () => Execution.CanCancel),
            new(CommandGroup.Query, "Close tab", CloseTabKeys, "IconClose", CloseTab, HasTab),
            new(CommandGroup.Query, "Next tab", KeyCaps.Control("Tab"), "IconChevron", () => Queries.SelectNext(1), () => Queries.Tabs.Count > 1),
            new(CommandGroup.Query, "Previous tab", KeyCaps.Control("Shift+Tab"), "IconChevron", () => Queries.SelectNext(-1), () => Queries.Tabs.Count > 1),
            new(CommandGroup.Query, "Format SQL", FormatKeys, "IconFormat", Format, HasTab),
            new(CommandGroup.Query, "Save", SaveKeys, "IconCheck", () => _ = Queries.SaveAsync(), HasTab),
            new(CommandGroup.Connection, "New connection", NewConnectionKeys, "IconPlus", NewConnection),
            new(CommandGroup.Connection, "New local PostgreSQL connection", string.Empty, "IconTerminal", NewLocalConnection),
            new(CommandGroup.Connection, "Switch AWS profile or cluster", string.Empty, "IconUser", ToggleSwitcher),
            new(CommandGroup.Connection, "Edit connection", string.Empty, "IconEdit", () => Connections.RequestEdit(Connections.Active!), HasActive),
            new(CommandGroup.Connection, "Refresh schema", string.Empty, "IconRefresh", Explorer.Refresh, HasActive),
            new(CommandGroup.Connection, "Delete connection", string.Empty, "IconTrash", DeleteActiveConnection, HasActive),
            new(CommandGroup.Connection, "Re-read AWS files", string.Empty, "IconRefresh", () => _ = Profiles.ReloadAsync(), () => !Profiles.IsReloading),
            new(CommandGroup.Connection, "Rescan local Docker containers", string.Empty, "IconRefresh", () => _ = Profiles.ReloadDockerAsync()),
            new(CommandGroup.Connection, "Sign in with AWS SSO", string.Empty, "IconUser", () => Auth.SignInCommand.Execute(null), () => Auth.CanStartSignIn),
            new(CommandGroup.Connection, "Refresh token", string.Empty, "IconRefresh", () => _ = Auth.RefreshNow(), () => Auth.ShowRefreshNow),
            new(CommandGroup.View, "Settings", SettingsKeys, "IconGear", OpenSettings),
            .. ThemeService.Themes.Select(t =>
                new PaletteCommand(CommandGroup.View, $"Theme: {t.Name}", string.Empty, "IconSun", () => Themes.Apply(t))),
            new(CommandGroup.View, "Filter objects", FilterKeys, "IconSearch", FocusExplorerFilter),
            new(CommandGroup.View, "Focus explorer", string.Empty, "IconSchema", () => FocusExplorerRequested?.Invoke(this, EventArgs.Empty)),
            new(CommandGroup.View, "Focus editor", string.Empty, "IconTerminal", () => Queries.Selected?.RequestFocus(), HasTab),
            new(CommandGroup.View, "Next pane", NextPaneKeys, "IconChevron", () => CyclePaneRequested?.Invoke(this, 1)),
            new(CommandGroup.View, "Previous pane", PreviousPaneKeys, "IconChevron", () => CyclePaneRequested?.Invoke(this, -1)),
            new(CommandGroup.View, "Collapse explorer", string.Empty, "IconFolder", Explorer.CollapseAll),
            new(CommandGroup.View, "Open crash reports folder", string.Empty, "IconFolder", () => _ = Crash.OpenFolderOnlyAsync()),
            new(CommandGroup.Results, "Show results", string.Empty, "IconTable", () => ResultsTabIndex = 0),
            new(CommandGroup.Results, "Show messages", string.Empty, "IconInfo", () => ResultsTabIndex = 1),
            new(CommandGroup.Results, "Show plan", string.Empty, "IconExplain", () => ResultsTabIndex = 2),
            new(CommandGroup.Results, "Show history", string.Empty, "IconHistory", () => ResultsTabIndex = 3),
            new(CommandGroup.Results, "Export CSV", string.Empty, "IconExternal", () => Execution.ResultSet?.ExportCsvCommand.Execute(null), CanExport),
            new(CommandGroup.Results, "Export JSON", string.Empty, "IconExternal", () => Execution.ResultSet?.ExportJsonCommand.Execute(null), CanExport),
            new(CommandGroup.Results, "Export Markdown", string.Empty, "IconExternal", () => Execution.ResultSet?.ExportMarkdownCommand.Execute(null), CanExport),
            new(CommandGroup.Results, "Copy cell", string.Empty, "IconCopy", () => _ = Execution.ResultSet?.CopyCellAsync(), () => Execution.ShowData && Execution.ResultSet is { HasSelection: true }),
            new(CommandGroup.History, "Clear history", string.Empty, "IconTrash", ClearHistory, () => Execution.HasHistory),
        ];
    }

    /// <summary>Tables and columns introspected so far for the active connection.</summary>
    private IEnumerable<PaletteObject> PaletteObjects()
    {
        if (Connections.Active is not { } active || _catalogs.Find(active.Connection.Id) is not { } catalog)
        {
            yield break;
        }

        foreach (var schema in catalog.Schemas ?? [])
        {
            foreach (var table in catalog.TablesOf(schema.Name) ?? [])
            {
                yield return new PaletteObject(table, null);
                foreach (var column in catalog.DetailOf(table.Schema, table.Name)?.Columns ?? [])
                {
                    yield return new PaletteObject(table, column);
                }
            }
        }
    }

    /// <summary>@ searches the whole catalogue: list every table in the background (one round trip).</summary>
    private void LoadForPalette()
    {
        if (Connections.Active is { } active && _catalogs.Get(active.Connection) is { CanLoad: true } catalog)
        {
            _ = LoadQuietlyAsync(catalog);
        }
    }

    private static async Task LoadQuietlyAsync(SchemaCatalog catalog)
    {
        try
        {
            await catalog.GetSchemasAsync(CancellationToken.None).ConfigureAwait(false);
            await catalog.LoadAllTablesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IntrospectionException or AuthException or OperationCanceledException)
        {
            // The explorer shows catalogue failures; the palette searches what it has.
        }
    }

    /// <summary>A table opens in a new tab; a column is inserted at the caret, or opens its table when no tab is open.</summary>
    private void OpenPaletteObject(PaletteObject target)
    {
        if (Connections.Active is not { } active)
        {
            return;
        }

        if (target.Column is { } column && Queries.Selected is { } tab)
        {
            tab.InsertText(SqlIdentifier.Quote(column.Name));
            tab.RequestFocus();
            return;
        }

        Queries.OpenTable(active.Connection, target.Table).RequestFocus();
    }

    private void OnQueriesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(QueryTabsViewModel.Selected))
        {
            return;
        }

        OnPropertyChanged(nameof(CursorText));
        if (_watchedTab is not null)
        {
            _watchedTab.PropertyChanged -= OnSelectedTabChanged;
        }

        _watchedTab = Queries.Selected;
        if (_watchedTab is { } tab)
        {
            tab.PropertyChanged += OnSelectedTabChanged;

            // A tab is bound to its connection: selecting it makes that connection the active one.
            if (tab.Connection is { } connection && Connections.Active?.Connection.Id != connection.Id
                && Connections.Items.FirstOrDefault(i => i.Connection.Id == connection.Id) is { } item)
            {
                Connections.Activate(item);
            }
        }
    }

    private void OnSelectedTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, Queries.Selected) && e.PropertyName == nameof(QueryTabViewModel.CursorText))
        {
            OnPropertyChanged(nameof(CursorText));
        }
    }

    /// <summary>Ends the active token session; called on exit.</summary>
    public async Task ShutdownAsync()
    {
        if (_watchedTab is not null)
        {
            _watchedTab.PropertyChanged -= OnSelectedTabChanged;
            _watchedTab = null;
        }

        Themes.PropertyChanged -= OnThemesChanged;
        Profiles.ClusterChosen -= OnClusterChosen;
        Profiles.DockerContainerChosen -= OnDockerContainerChosen;
        Profiles.DockerContainersChanged -= OnDockerContainersChanged;
        Profiles.PropertyChanged -= OnContextSourceChanged;
        Connections.PropertyChanged -= OnConnectionsChanged;
        Auth.PropertyChanged -= OnAuthChanged;
        Queries.PropertyChanged -= OnQueriesChanged;
        Explorer.DockerContainerRequested -= OnDockerContainerChosen;

        if (Dialog is { } dialog)
        {
            dialog.CancelCommand.Execute(null);
            Dialog = null;
        }

        if (SettingsDialog is { } settings)
        {
            settings.CloseCommand.Execute(null);
            SettingsDialog = null;
        }

        Auth.Attach(null);
        _attached?.Attach(null);
        _attached = null;
        Execution.SetHost(null);
        Execution.Dispose();
        Queries.Completion.Dispose();
        _session = null;
        if (_host is { } host)
        {
            _host = null;
            await host.RetireAsync().ConfigureAwait(false);
        }

        await _catalogs.DisposeAsync().ConfigureAwait(false);
    }

    private async Task OpenFormAsync(ConnectionProfile? existing, ConnectionFormSeed? seed)
    {
        if (IsDialogOpen)
        {
            return;
        }

        using var form = _forms.Create(Connections.Profiles, existing, seed);
        Dialog = form;
        var result = await form.Completion;
        Dialog = null;
        if (result is null)
        {
            return;
        }

        var wasActive = Connections.Active?.Connection.Id == result.Id;
        var item = await Connections.SaveAsync(result);
        foreach (var tab in Queries.Tabs.Where(t => t.Connection?.Id == result.Id))
        {
            tab.UpdateConnection(item.Connection);
        }

        Execution.OnConnectionUpdated(item.Connection);
        if (existing is null || wasActive)
        {
            // New connections become active; an edited active connection restarts its token session.
            Connections.Activate(item);
            if (wasActive)
            {
                StartSession(item.Connection);
                RaiseContextChanged();
            }
        }
    }

    private void OnClusterChosen(object? sender, ClusterChoice choice)
    {
        if (Connections.Find(choice.Profile.Name, choice.Region, choice.Cluster.Id) is { } saved)
        {
            Connections.Activate(saved);
        }
        else
        {
            DialogTask = OpenFormAsync(null, new ConnectionFormSeed(choice.Profile.Name, choice.Region, choice.Cluster));
        }
    }

    private void OnDockerContainerChosen(object? sender, DockerPostgresContainer container)
    {
        if (Connections.FindLocal(container.Host, container.Port, container.Database, container.Username) is { } saved)
        {
            Connections.Activate(saved);
        }
        else
        {
            DialogTask = OpenFormAsync(null, new ConnectionFormSeed(null, null, null, Kind: ConnectionKind.LocalPostgres, DockerContainer: container));
        }
    }

    private void OnDockerContainersChanged(object? sender, EventArgs e)
    {
        Explorer.SetDiscoveredDocker(Profiles.DockerContainers);
        SeedDiscoveredDockerPasswords();
    }

    private void SeedDiscoveredDockerPasswords()
    {
        if (_localPasswords is null)
        {
            return;
        }

        foreach (var container in Profiles.DockerContainers)
        {
            if (string.IsNullOrEmpty(container.Password))
            {
                continue;
            }

            if (Connections.FindLocal(container.Host, container.Port, container.Database, container.Username) is { } saved
                && _localPasswords.GetPassword(saved.Connection.Id) is null)
            {
                _localPasswords.SetPassword(saved.Connection.Id, container.Password);
                if (Connections.Active?.Connection.Id == saved.Connection.Id
                    && _session?.Status.State == TokenState.PasswordRequired)
                {
                    StartSession(saved.Connection);
                }
            }
        }
    }

    private void OnConnectionsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ConnectionsViewModel.Active):
                StartSession(Connections.Active?.Connection);
                RaiseContextChanged();
                break;
            case nameof(ConnectionsViewModel.IsEmpty):
                OnPropertyChanged(nameof(ShowZeroConfig));
                OnPropertyChanged(nameof(IsSwitcherPopupOpen));
                break;
            default:
                break;
        }
    }

    private void OnContextSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ProfileSwitcherViewModel.SelectedCluster) or nameof(ProfileSwitcherViewModel.HasProfiles):
                RaiseContextChanged();
                break;
            case nameof(ProfileSwitcherViewModel.IsOpen):
                OnPropertyChanged(nameof(IsSwitcherPopupOpen));
                break;
            case nameof(ProfileSwitcherViewModel.SignInProfile) when Profiles.SignInProfile is null:
                // Moved on to another profile, or the listing now works: the switcher's sign-in banner goes.
                Auth.ClearSignInRequest();
                break;
            default:
                break;
        }
    }

    private void OnAuthChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AuthStatusViewModel.State) or nameof(AuthStatusViewModel.IsSigningIn))
        {
            UpdateActiveStatusDot();
        }

        if (e.PropertyName is nameof(AuthStatusViewModel.IsSigningIn) or nameof(AuthStatusViewModel.SignInProfileName))
        {
            var signingInProfile = Auth.IsSigningIn ? Auth.SignInProfileName : null;
            Explorer.SetSigningInProfile(signingInProfile);
            Profiles.SetSigningInProfile(signingInProfile);
        }
    }

    private void UpdateActiveStatusDot()
    {
        if (Connections.Active is not { } active)
        {
            return;
        }

        active.Status = Auth.IsSigningIn
            ? StatusDotKind.Info
            : Auth.State switch
            {
                TokenState.Valid => StatusDotKind.Connected,
                TokenState.Expiring => StatusDotKind.Warning,
                TokenState.Refreshing => StatusDotKind.Info,
                TokenState.SsoExpired or TokenState.PasswordRequired => StatusDotKind.Error,
                _ => StatusDotKind.Idle,
            };
        OnPropertyChanged(nameof(ContextDot));
    }

    private void StartSession(ConnectionProfile? connection)
    {
        var old = _host;

        // The active connection's catalogue reads through this session; the previous one keeps its cache only.
        _attached?.Attach(null);
        _attached = null;

        if (connection is not null)
        {
            var session = _sessions.Create(connection);
            var host = new QueryHost(session, _executors.Create(session));
            _session = session;
            _host = host;
            Execution.SetHost(host);
            Auth.Attach(session);
            _attached = _catalogs.Get(connection);
            _attached.Attach(_introspectors.Create(session));
        }
        else
        {
            _session = null;
            _host = null;
            Execution.SetHost(null);
            Auth.Attach(null);
        }

        UpdateActiveStatusDot();

        Explorer.ActiveConnectionChanged();
        if (old is not null)
        {
            // Queries still running on the old connection finish first.
            _ = RetireQuietlyAsync(old);
        }

        if (_session is { } activeSession)
        {
            // A token per new connection; failures surface through the session status and the banner.
            _ = WarmUpAsync(activeSession);
        }
    }

    private async Task WarmUpAsync(ITokenSession session)
    {
        if (session.Connection.IsLocalPostgres)
        {
            return;
        }

        try
        {
            await Task.Run(() => session.GetTokenAsync(CancellationToken.None));
        }
        catch (AuthException ex)
        {
            Trace.TraceInformation("Token generation failed: {0}", ex.Code);
            if (ex.Kind == AuthFailureKind.SsoExpired
                && session.Connection.AutoSsoSignIn
                && ReferenceEquals(session, _session))
            {
                // The user just chose this connection: sign in rather than wait for them to find the button.
                await Auth.SignIn();
            }
        }
        catch (ObjectDisposedException)
        {
            // Switched connection before the token arrived.
        }
    }

    private static async Task RetireQuietlyAsync(QueryHost host)
    {
        try
        {
            await Task.Run(host.RetireAsync);
        }
        catch (ObjectDisposedException)
        {
            // Host was already retired or disposed during shutdown.
        }
    }

    private void RaiseContextChanged()
    {
        OnPropertyChanged(nameof(ContextTitle));
        OnPropertyChanged(nameof(ContextDetail));
        OnPropertyChanged(nameof(ContextEnvironment));
        OnPropertyChanged(nameof(IsContextLocal));
        OnPropertyChanged(nameof(ContextDot));
        OnPropertyChanged(nameof(ContextAutomationName));
        OnPropertyChanged(nameof(ShowZeroConfig));
        OnPropertyChanged(nameof(IsSwitcherPopupOpen));
    }

    private void OnThemesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ThemeService.Current))
        {
            OnPropertyChanged(nameof(ThemeName));
            OnPropertyChanged(nameof(SelectedTheme));
        }
    }
}
