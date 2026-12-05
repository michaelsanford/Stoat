using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Controls;
using Stoat.App.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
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
    private ITokenSession? _session;
    private SchemaCatalog? _attached;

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
        ISchemaIntrospectorFactory introspectors)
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

        Themes.PropertyChanged += OnThemesChanged;
        Profiles.ClusterChosen += OnClusterChosen;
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
        Explorer.OpenTableRequested += (_, e) => Queries.OpenTable(e.Connection, e.Table);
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

    /// <summary>Name of the active theme, shown on the status bar button that cycles themes.</summary>
    public string ThemeName => Themes.Current.Name;

    public static string CursorText => "Ln 1, Col 1";

    public static string RunKeys { get; } = KeyCaps.Command("Enter");

    public static string ExplainKeys { get; } = KeyCaps.Command("Shift+E");

    public static string CompleteKeys { get; } = KeyCaps.Control("Space");

    public static string PaletteKeys { get; } = KeyCaps.Command("K");

    public static string PaletteToolTip { get; } = $"Command palette ({PaletteKeys})";

    public static string NewConnectionKeys => ProfileSwitcherViewModel.NewConnectionKeys;

    public static string NewConnectionToolTip { get; } = $"New connection ({ProfileSwitcherViewModel.NewConnectionKeys})";

    /// <summary>The connection dialog while open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDialogOpen))]
    public partial ConnectionFormViewModel? Dialog { get; private set; }

    public bool IsDialogOpen => Dialog is not null;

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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActivationError))]
    public partial string? ActivationError { get; private set; }

    public bool HasActivationError => ActivationError is not null;

    /// <summary>Selected tab in the results pane: 0 Results, 1 Messages, 2 Plan, 3 History.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResultsTab), nameof(IsMessagesTab), nameof(IsPlanTab), nameof(IsHistoryTab))]
    public partial int ResultsTabIndex { get; set; }

    public bool IsResultsTab => ResultsTabIndex == 0;

    public bool IsMessagesTab => ResultsTabIndex == 1;

    public bool IsPlanTab => ResultsTabIndex == 2;

    public bool IsHistoryTab => ResultsTabIndex == 3;

    /// <summary>How many times the command palette was requested; the palette itself arrives in M3.</summary>
    public int PaletteRequestCount { get; private set; }

    /// <summary>Loads saved connections off the UI thread.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // The AWS files are read once here; after that the config source's watcher keeps the list current.
        await Task.WhenAll(Connections.LoadAsync(cancellationToken), Profiles.ReloadAsync());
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

    [RelayCommand]
    private void CycleTheme() => Themes.ApplyNext();

    /// <summary>Placeholder: the command palette arrives in M3.</summary>
    [RelayCommand]
    private void OpenCommandPalette()
    {
        if (!IsDialogOpen)
        {
            PaletteRequestCount++;
        }
    }

    /// <summary>Ends the active token session; called on exit.</summary>
    public async Task ShutdownAsync()
    {
        Auth.Attach(null);
        _attached?.Attach(null);
        _attached = null;
        if (_session is { } s)
        {
            _session = null;
            await s.DisposeAsync().ConfigureAwait(false);
        }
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
        if (e.PropertyName == nameof(AuthStatusViewModel.State) && Connections.Active is { } active)
        {
            active.Status = Auth.State switch
            {
                TokenState.Valid => StatusDotKind.Connected,
                TokenState.Expiring => StatusDotKind.Warning,
                TokenState.Refreshing => StatusDotKind.Info,
                TokenState.SsoExpired => StatusDotKind.Error,
                _ => StatusDotKind.Idle,
            };
            OnPropertyChanged(nameof(ContextDot));
        }
    }

    private void StartSession(ConnectionProfile? connection)
    {
        var old = _session;
        _session = connection is null ? null : _sessions.Create(connection);
        Auth.Attach(_session);
        ActivationError = null;

        // The active connection's catalogue reads through this session; the previous one keeps its cache only.
        _attached?.Attach(null);
        _attached = null;
        if (connection is not null && _session is not null)
        {
            _attached = _catalogs.Get(connection);
            _attached.Attach(_introspectors.Create(_session));
        }

        Explorer.ActiveConnectionChanged();
        if (old is not null)
        {
            _ = DisposeQuietlyAsync(old);
        }

        if (_session is { } session)
        {
            // A token per new connection; failures surface through the session status and the banner.
            _ = WarmUpAsync(session);
        }
    }

    private async Task WarmUpAsync(ITokenSession session)
    {
        try
        {
            await Task.Run(() => session.GetTokenAsync(CancellationToken.None));
        }
        catch (AuthException ex)
        {
            Trace.TraceInformation("Token generation failed: {0}", ex.Code);
            if (ex.Kind == AuthFailureKind.SsoExpired && ReferenceEquals(session, _session))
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

    private static async Task DisposeQuietlyAsync(ITokenSession session)
    {
        try
        {
            await Task.Run(async () => await session.DisposeAsync());
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RaiseContextChanged()
    {
        OnPropertyChanged(nameof(ContextTitle));
        OnPropertyChanged(nameof(ContextDetail));
        OnPropertyChanged(nameof(ContextEnvironment));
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
        }
    }
}
