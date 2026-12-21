using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;
using Stoat.Core.Settings;

namespace Stoat.App.ViewModels;

/// <summary>A cluster the user picked in the switcher, with the profile and region it was listed under.</summary>
public sealed record ClusterChoice(AwsProfile Profile, string Region, ClusterInfo Cluster);

/// <summary>Clusters could not be listed because the profile's AWS SSO session has expired.</summary>
/// <param name="ProfileName">The profile that needs signing in.</param>
/// <param name="UserInitiated">The user picked the profile or region just now, rather than a retry after sign-in.</param>
public sealed record SignInRequest(string ProfileName, bool UserInitiated);

/// <summary>
/// The explorer's AWS context switcher: discovered profiles with auth badges, a filter, and the DSQL clusters of
/// the expanded profile listed inline. Follows <see cref="IAwsConfigSource.Changed"/> live. Profiles the user hides
/// (saved in <see cref="UserSettings.HiddenProfiles"/>) are left out until "Show hidden profiles".
/// </summary>
public sealed partial class ProfileSwitcherViewModel : ObservableObject, IDisposable
{
    /// <summary>Regions offered when a profile has none. Typing any region code is also accepted.</summary>
    public static readonly IReadOnlyList<string> DsqlRegions =
    [
        "us-east-1", "us-east-2", "us-west-2",
        "ca-central-1",
        "eu-west-1", "eu-west-2", "eu-west-3", "eu-central-1",
        "ap-northeast-1", "ap-northeast-2", "ap-northeast-3", "ap-southeast-1", "ap-southeast-2",
    ];

    private readonly IAwsConfigSource _source;
    private readonly IClusterCatalog _catalog;
    private readonly IUiDispatcher _dispatcher;
    private readonly SettingsService _settings;
    private readonly IDockerPostgresDiscovery _docker;
    private HashSet<string> _hidden;
    private AwsConfigSnapshot _snapshot;
    private CancellationTokenSource? _clusterLoad;
    private CancellationTokenSource? _dockerLoad;
    private IReadOnlyList<DockerPostgresContainer> _dockerContainers = [];
    private DockerDiscoveryStatus? _dockerStatus;
    private bool _loadingDocker;

    // State of the expanded profile.
    private string? _expanded;
    private string? _region;
    private bool _loading;
    private Exception? _clusterFailure;
    private IReadOnlyList<ClusterInfo>? _clusters;
    private string? _selectedClusterId;
    private string? _highlightKey;
    private string? _signingInProfile;
    private volatile bool _disposed;

    public ProfileSwitcherViewModel(
        IAwsConfigSource source,
        IClusterCatalog catalog,
        IUiDispatcher dispatcher,
        SettingsService settings,
        IDockerPostgresDiscovery? docker = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(settings);
        _source = source;
        _catalog = catalog;
        _dispatcher = dispatcher;
        _settings = settings;
        _docker = docker ?? NullDockerPostgresDiscovery.Instance;
        _snapshot = source.Current;
        _hidden = HiddenSet(settings.Current);
        _source.Changed += OnSourceChanged;
        _settings.Changed += OnSettingsChanged;
        Rebuild();
    }

    /// <summary>Raised when the user picks a cluster (click or Enter), not when one auto-selects.</summary>
    public event EventHandler<ClusterChoice>? ClusterChosen;

    /// <summary>Raised when the user picks a discovered local Docker PostgreSQL container.</summary>
    public event EventHandler<DockerPostgresContainer>? DockerContainerChosen;

    /// <summary>Raised when the discovered Docker container list changes.</summary>
    public event EventHandler? DockerContainersChanged;

    /// <summary>The most recently discovered running local Docker PostgreSQL containers.</summary>
    public IReadOnlyList<DockerPostgresContainer> DockerContainers => _dockerContainers;

    /// <summary>Outcome of the most recent local Docker scan, or null before scanning.</summary>
    public DockerDiscoveryStatus? DockerStatus => _dockerStatus;

    /// <summary>The task of the Docker scan in progress, for tests and callers that need to wait.</summary>
    public Task DockerLoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>Raised by the "New connection" action.</summary>
    public event EventHandler? NewConnectionRequested;

    /// <summary>Raised with the profile name when listing clusters failed because its AWS SSO session has expired.</summary>
    public event EventHandler<SignInRequest>? SignInNeeded;

    public static string NewConnectionKeys { get; } = KeyCaps.Command("Shift+N");

    /// <summary>Every row, in display order: caption-less profiles with clusters inline, then the actions.</summary>
    public ObservableCollection<SwitcherRow> Rows { get; } = [];

    public AwsConfigSnapshot Snapshot => _snapshot;

    /// <summary>"Profiles · 3 of 4".</summary>
    [ObservableProperty]
    public partial string Caption { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial int ProfileCount { get; private set; }

    public bool HasProfiles => ProfileCount > 0;

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    /// <summary>Lists hidden profiles too, muted, each with a button to show it again.</summary>
    [ObservableProperty]
    public partial bool ShowHidden { get; set; }

    /// <summary>How many discovered profiles are hidden.</summary>
    [ObservableProperty]
    public partial int HiddenCount { get; private set; }

    /// <summary>The expanded profile while its clusters cannot be listed because its SSO session has expired.</summary>
    [ObservableProperty]
    public partial string? SignInProfile { get; private set; }

    [ObservableProperty]
    public partial bool IsReloading { get; private set; }

    /// <summary>Failure of the last "Re-read ~/.aws files", with its real code.</summary>
    [ObservableProperty]
    public partial string? ReloadError { get; private set; }

    /// <summary>The first error found in the AWS files, with file and line.</summary>
    [ObservableProperty]
    public partial string? DiagnosticText { get; private set; }

    /// <summary>The cluster picked or auto-selected under the expanded profile.</summary>
    [ObservableProperty]
    public partial ClusterChoice? SelectedCluster { get; private set; }

    public SwitcherRow? Highlighted => Rows.FirstOrDefault(r => r.IsHighlighted);

    /// <summary>The task of the cluster listing in progress, for tests and callers that need to wait.</summary>
    public Task ClusterLoadTask { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    public void Open()
    {
        IsOpen = true;
        if (Highlighted is null)
        {
            var target = Rows.OfType<ProfileRow>().FirstOrDefault(r => r.IsExpanded) ?? Rows.FirstOrDefault(r => r.IsSelectable);
            SetHighlight(target);
        }
    }

    [RelayCommand]
    public void Close() => IsOpen = false;

    [RelayCommand]
    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    /// <summary>Up/Down: moves the highlight over selectable rows, wrapping round.</summary>
    public void MoveHighlight(int delta)
    {
        var selectable = Rows.Where(r => r.IsSelectable).ToList();
        if (selectable.Count == 0)
        {
            return;
        }

        var index = Highlighted is { } h ? selectable.IndexOf(h) : -1;
        index = index < 0 ? (delta > 0 ? 0 : selectable.Count - 1) : (index + delta + selectable.Count) % selectable.Count;
        var row = selectable[index];
        SetHighlight(row);
        HighlightAnnouncement = Display.Position(row.SpokenName, index, selectable.Count);
    }

    /// <summary>
    /// The highlighted row and its place, e.g. "acme-dev, SSO profile, ca-central-1, expanded, 2 of 6", for a polite
    /// live region (focus stays in the filter box). Set when Up/Down move the highlight; cleared on close.
    /// </summary>
    [ObservableProperty]
    public partial string HighlightAnnouncement { get; private set; } = string.Empty;

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            HighlightAnnouncement = string.Empty;
        }
    }

    /// <summary>Enter: activates the highlighted row.</summary>
    public void ActivateHighlighted()
    {
        if (Highlighted is { } row)
        {
            Activate(row);
        }
    }

    /// <summary>Click or Enter on a row.</summary>
    [RelayCommand]
    public void Activate(SwitcherRow? row)
    {
        switch (row)
        {
            case ProfileRow p:
                SetHighlight(p);
                SelectProfile(p.Profile);
                break;
            case ClusterRow c:
                SetHighlight(c);
                PickCluster(c.Cluster, raise: true);
                break;
            case DockerContainerRow d:
                SetHighlight(d);
                Close();
                DockerContainerChosen?.Invoke(this, d.Container);
                break;
            case ActionRow { Action: SwitcherAction.Reload }:
                _ = ReloadAsync();
                break;
            case ActionRow { Action: SwitcherAction.NewConnection }:
                Close();
                NewConnectionRequested?.Invoke(this, EventArgs.Empty);
                break;
            case ActionRow { Action: SwitcherAction.ToggleHidden }:
                ShowHidden = !ShowHidden;
                break;
            default:
                break;
        }
    }

    /// <summary>Hides a profile from the list, or shows a hidden one again. Saved with the user's settings.</summary>
    public void SetHidden(string profileName, bool hidden)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        _settings.Update(s =>
        {
            var names = HiddenSet(s);
            var changed = hidden ? names.Add(profileName) : names.Remove(profileName);
            return changed ? s with { HiddenProfiles = names.Count == 0 ? null : [.. names.Order(StringComparer.Ordinal)] } : s;
        });
    }

    /// <summary>The row's hide or show button.</summary>
    [RelayCommand]
    public void ToggleProfileHidden(ProfileRow? row)
    {
        if (row is not null)
        {
            SetHidden(row.Name, !row.IsHidden);
        }
    }

    /// <summary>Shows a calm loading message instead of the expired-SSO error while <paramref name="profileName"/> signs in.</summary>
    public void SetSigningInProfile(string? profileName)
    {
        if (string.Equals(_signingInProfile, profileName, StringComparison.Ordinal))
        {
            return;
        }

        _signingInProfile = profileName;
        Rebuild();
    }

    /// <summary>Lists the expanded profile's clusters again if the last attempt failed, for example after signing in.</summary>
    public void RetryClusters()
    {
        if (_expanded is not null && !string.IsNullOrWhiteSpace(_region) && _clusterFailure is not null && !_loading)
        {
            StartClusterLoad(userInitiated: false);
        }
    }

    /// <summary>Expands a profile and lists its clusters in its region (or asks for one).</summary>
    public void SelectProfile(AwsProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (_expanded == profile.Name && (_loading || _clusters is not null))
        {
            return;
        }

        _expanded = profile.Name;
        _region = profile.Region;
        _clusters = null;
        _clusterFailure = null;
        _selectedClusterId = null;
        SelectedCluster = null;
        if (string.IsNullOrWhiteSpace(_region))
        {
            CancelClusterLoad();
            Rebuild();
            return;
        }

        StartClusterLoad(userInitiated: true);
    }

    /// <summary>Lists clusters for the expanded profile in <paramref name="region"/>.</summary>
    public void ChooseRegion(string region)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        if (_expanded is null)
        {
            return;
        }

        _region = region.Trim();
        _clusters = null;
        _clusterFailure = null;
        _selectedClusterId = null;
        SelectedCluster = null;
        StartClusterLoad(userInitiated: true);
    }

    /// <summary>"Re-read ~/.aws files" and rescan local Docker containers.</summary>
    [RelayCommand]
    public async Task ReloadAsync()
    {
        IsReloading = true;
        ReloadError = null;

        // Both scans run in parallel, but their results are applied one after the other on this
        // flow so two continuations never rebuild Rows at the same time.
        var dockerLoad = BeginDockerLoad();
        var dockerTask = dockerLoad is null ? null : ScanDockerAsync(dockerLoad);
        try
        {
            var snapshot = await Task.Run(() => _source.ReloadAsync(CancellationToken.None));
            Apply(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            ReloadError = Display.Failure(ex);
        }
        catch (ObjectDisposedException)
        {
            // Closing: the config source is gone.
        }
        finally
        {
            IsReloading = false;
        }

        if (dockerTask is not null)
        {
            await CompleteDockerLoadAsync(dockerLoad!, dockerTask);
        }
    }

    /// <summary>Scans running local Docker PostgreSQL containers in the background.</summary>
    [RelayCommand]
    public async Task ReloadDockerAsync()
    {
        if (BeginDockerLoad() is not { } cts)
        {
            return;
        }

        await CompleteDockerLoadAsync(cts, ScanDockerAsync(cts));
    }

    private CancellationTokenSource? BeginDockerLoad()
    {
        CancelDockerLoad();
        if (_disposed)
        {
            return null;
        }

        var cts = new CancellationTokenSource();
        _dockerLoad = cts;
        _loadingDocker = true;
        Rebuild();
        return cts;
    }

    /// <summary>Runs discovery off the UI thread; null when cancelled. Never touches Rows.</summary>
    private async Task<DockerDiscoveryResult?> ScanDockerAsync(CancellationTokenSource cts)
    {
        try
        {
            return await Task.Run(() => _docker.DiscoverAsync(cts.Token), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return null;
        }
#pragma warning disable CA1031 // Docker discovery failures are surfaced inline without disrupting AWS profiles.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return new DockerDiscoveryResult(DockerDiscoveryStatus.Failed, [], Display.FailureMessage(ex));
        }
    }

    private async Task CompleteDockerLoadAsync(CancellationTokenSource cts, Task<DockerDiscoveryResult?> scan)
    {
        using (cts)
        {
            try
            {
                if (await scan is not { } result
                    || cts.IsCancellationRequested || !ReferenceEquals(_dockerLoad, cts) || _disposed)
                {
                    return;
                }

                _dockerLoad = null;
                _loadingDocker = false;
                _dockerStatus = result.Status;
                _dockerContainers = result.Containers;
                _dispatcher.Post(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    Rebuild();
                    DockerContainersChanged?.Invoke(this, EventArgs.Empty);
                });
            }
            finally
            {
                if (ReferenceEquals(_dockerLoad, cts))
                {
                    _dockerLoad = null;
                }
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _source.Changed -= OnSourceChanged;
        _settings.Changed -= OnSettingsChanged;
        CancelClusterLoad();
        CancelDockerLoad();
    }

    partial void OnFilterTextChanged(string value) => Rebuild();

    partial void OnShowHiddenChanged(bool value)
    {
        CollapseIfHidden();
        Rebuild();
    }

    private static HashSet<string> HiddenSet(UserSettings settings) =>
        new(settings.HiddenProfiles ?? [], StringComparer.Ordinal);

    private void OnSettingsChanged(object? sender, UserSettings settings)
    {
        _hidden = HiddenSet(settings);
        CollapseIfHidden();
        Rebuild();
    }

    /// <summary>A hidden profile does not stay expanded or selected while hidden profiles are left out.</summary>
    private void CollapseIfHidden()
    {
        if (!ShowHidden && _expanded is not null && _hidden.Contains(_expanded))
        {
            Collapse();
        }
    }

    private void Collapse()
    {
        CancelClusterLoad();
        _expanded = null;
        _clusters = null;
        _clusterFailure = null;
        _selectedClusterId = null;
        SelectedCluster = null;
    }

    private void OnSourceChanged(object? sender, AwsConfigSnapshot snapshot) => _dispatcher.Post(() =>
    {
        if (!_disposed)
        {
            Apply(snapshot);
        }
    });

    /// <summary>Takes a new snapshot, keeping the expanded profile and its clusters when it still exists.</summary>
    internal void Apply(AwsConfigSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (_expanded is not null && snapshot.Find(_expanded) is null)
        {
            Collapse();
        }

        OnPropertyChanged(nameof(Snapshot));
        Rebuild();
    }

    private void StartClusterLoad(bool userInitiated)
    {
        CancelClusterLoad();
        var cts = new CancellationTokenSource();
        _clusterLoad = cts;
        _loading = true;
        Rebuild();
        ClusterLoadTask = LoadClustersAsync(_expanded!, _region!, userInitiated, cts);
    }

    private async Task LoadClustersAsync(string profile, string region, bool userInitiated, CancellationTokenSource cts)
    {
        try
        {
            using (cts)
            {
                try
                {
                    var clusters = await Task.Run(() => _catalog.ListAsync(profile, region, cts.Token), cts.Token);
                    if (cts.IsCancellationRequested || !ReferenceEquals(_clusterLoad, cts) || _disposed)
                    {
                        return;
                    }

                    _clusters = clusters;
                    _clusterFailure = null;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return;
                }
#pragma warning disable CA1031 // Any listing failure is shown inline with its real code, never as a dialog.
                catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
                {
                    if (cts.IsCancellationRequested || !ReferenceEquals(_clusterLoad, cts) || _disposed)
                    {
                        return;
                    }

                    _clusters = null;
                    _clusterFailure = ex;
                }

                _clusterLoad = null;
                _loading = false;
                if (IsSsoExpired)
                {
                    Rebuild();
                    SignInNeeded?.Invoke(this, new SignInRequest(profile, userInitiated));
                    return;
                }

                if (_clusters is { Count: 1 } && _snapshot.Find(profile) is { } p)
                {
                    // One cluster auto-selects.
                    _selectedClusterId = _clusters[0].Id;
                    SelectedCluster = new ClusterChoice(p, region, _clusters[0]);
                }

                Rebuild();
            }
        }
        finally
        {
            if (ReferenceEquals(_clusterLoad, cts))
            {
                _clusterLoad = null;
            }
        }
    }

    private void CancelClusterLoad()
    {
        if (_clusterLoad is { } cts)
        {
            cts.Cancel();
            _clusterLoad = null;
        }

        _loading = false;
    }

    private void CancelDockerLoad()
    {
        if (_dockerLoad is { } cts)
        {
            cts.Cancel();
            _dockerLoad = null;
        }

        _loadingDocker = false;
    }

    private void PickCluster(ClusterInfo cluster, bool raise)
    {
        if (_expanded is null || _region is null || _snapshot.Find(_expanded) is not { } profile)
        {
            return;
        }

        _selectedClusterId = cluster.Id;
        var choice = new ClusterChoice(profile, _region, cluster);
        SelectedCluster = choice;
        Rebuild();
        if (raise)
        {
            Close();
            ClusterChosen?.Invoke(this, choice);
        }
    }

    private void SetHighlight(SwitcherRow? row)
    {
        foreach (var r in Rows)
        {
            r.IsHighlighted = ReferenceEquals(r, row);
        }

        _highlightKey = row?.Key;
        OnPropertyChanged(nameof(Highlighted));
    }

    private bool Matches(AwsProfile p)
    {
        var q = FilterText.Trim();
        return q.Length == 0
            || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (p.Region?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || Display.AuthBadge(p.Auth).Contains(q, StringComparison.OrdinalIgnoreCase)
            || p.Auth.ToString().Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool Matches(DockerPostgresContainer c)
    {
        var q = FilterText.Trim();
        return q.Length == 0
            || c.ContainerName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || c.Image.Contains(q, StringComparison.OrdinalIgnoreCase)
            || c.Host.Contains(q, StringComparison.OrdinalIgnoreCase)
            || c.Port.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(q, StringComparison.OrdinalIgnoreCase)
            || c.Database.Contains(q, StringComparison.OrdinalIgnoreCase)
            || c.Username.Contains(q, StringComparison.OrdinalIgnoreCase)
            || "local".Contains(q, StringComparison.OrdinalIgnoreCase)
            || "docker".Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsSsoExpired => _clusterFailure is AuthException { Kind: AuthFailureKind.SsoExpired };

    private void Rebuild()
    {
        var all = _snapshot.Profiles;
        var hiddenCount = all.Count(p => _hidden.Contains(p.Name));
        var visible = all.Where(p => (ShowHidden || !_hidden.Contains(p.Name)) && Matches(p)).ToList();
        ProfileCount = all.Count;
        HiddenCount = hiddenCount;
        OnPropertyChanged(nameof(HasProfiles));
        Caption = $"Profiles · {visible.Count} of {all.Count}" + (hiddenCount > 0 && !ShowHidden ? $" · {hiddenCount} hidden" : string.Empty);
        SignInProfile = _expanded is not null && IsSsoExpired ? _expanded : null;
        DiagnosticText = _snapshot.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } d
            ? $"{Path.GetFileName(d.File)} line {d.Line}: {d.Message}"
            : null;

        var rows = new List<SwitcherRow>();
        foreach (var p in visible)
        {
            var expanded = p.Name == _expanded;
            rows.Add(new ProfileRow(p) { IsExpanded = expanded, IsHidden = _hidden.Contains(p.Name) });
            if (!expanded)
            {
                continue;
            }

            if (p.Auth == AuthKind.Keys)
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Warning, "Static access keys in ~/.aws/credentials. Prefer SSO."));
            }

            if (string.IsNullOrWhiteSpace(_region))
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Empty, "No region in this profile. Choose one:"));
                rows.Add(new RegionRow(this, null));
            }
            else if (_loading)
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Loading, $"Listing DSQL clusters in {_region}"));
            }
            else if (IsSsoExpired && string.Equals(_signingInProfile, p.Name, StringComparison.Ordinal))
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Loading, "Signing in with AWS SSO…"));
            }
            else if (IsSsoExpired)
            {
                // The full error, the sign-in button and the CLI command are in the auth bar at the bottom.
                rows.Add(new MessageRow(SwitcherMessageKind.Error, "SSO session expired. Sign in from the bar at the bottom of the window."));
            }
            else if (_clusterFailure is not null)
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Error, Display.Failure(_clusterFailure)));
                rows.Add(new RegionRow(this, _region));
            }
            else if (_clusters is { Count: 0 })
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Empty, $"No clusters in {_region}. Try another region:"));
                rows.Add(new RegionRow(this, _region));
            }
            else if (_clusters is not null)
            {
                foreach (var c in _clusters)
                {
                    rows.Add(new ClusterRow(c) { IsSelected = c.Id == _selectedClusterId });
                }
            }
        }

        if (visible.Count == 0)
        {
            rows.Add(new MessageRow(
                SwitcherMessageKind.NoMatch,
                all.Count == 0 ? "No profiles found in ~/.aws/config or ~/.aws/credentials"
                : FilterText.Trim().Length == 0 ? "Every profile is hidden"
                : $"No profile matches \"{FilterText.Trim()}\"",
                indented: false));
        }

        var showLocalSection = _loadingDocker
            || _dockerContainers.Count > 0
            || _dockerStatus is DockerDiscoveryStatus.Available or DockerDiscoveryStatus.DaemonUnavailable;
        if (showLocalSection)
        {
            var matchedDocker = _dockerContainers.Where(Matches).ToList();
            rows.Add(new SeparatorRow("s:local"));
            rows.Add(new SectionHeaderRow(
                "local",
                matchedDocker.Count > 0 ? $"Local PostgreSQL · {matchedDocker.Count}" : "Local PostgreSQL"));

            if (_loadingDocker && _dockerContainers.Count == 0)
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Loading, "Scanning local Docker containers…", indented: false));
            }
            else if (matchedDocker.Count > 0)
            {
                foreach (var container in matchedDocker)
                {
                    rows.Add(new DockerContainerRow(container));
                }
            }
            else if (_dockerContainers.Count > 0)
            {
                rows.Add(new MessageRow(
                    SwitcherMessageKind.NoMatch,
                    $"No local container matches \"{FilterText.Trim()}\"",
                    indented: false));
            }
            else if (_dockerStatus == DockerDiscoveryStatus.DaemonUnavailable)
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Empty, "Docker daemon is not running", indented: false));
            }
            else
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Empty, "No running local PostgreSQL containers", indented: false));
            }
        }

        rows.Add(new SeparatorRow());
        rows.Add(new ActionRow(SwitcherAction.NewConnection, "New connection", NewConnectionKeys));
        rows.Add(new ActionRow(SwitcherAction.Reload, "Re-read ~/.aws files", null));
        if (hiddenCount > 0)
        {
            rows.Add(new ActionRow(
                SwitcherAction.ToggleHidden,
                ShowHidden ? "Leave out hidden profiles" : $"Show hidden profiles ({hiddenCount})",
                null));
        }

        Rows.Clear();
        foreach (var r in rows)
        {
            Rows.Add(r);
        }

        var keep = _highlightKey is null ? null : Rows.FirstOrDefault(r => r.Key == _highlightKey && r.IsSelectable);
        if (keep is null && IsOpen)
        {
            keep = Rows.FirstOrDefault(r => r.IsSelectable);
        }

        SetHighlight(keep);
    }
}
