using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Input;
using Stoat.App.Services;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;

namespace Stoat.App.ViewModels;

/// <summary>A cluster the user picked in the switcher, with the profile and region it was listed under.</summary>
public sealed record ClusterChoice(AwsProfile Profile, string Region, ClusterInfo Cluster);

/// <summary>
/// The explorer's AWS context switcher: discovered profiles with auth badges, a filter, and the DSQL clusters of
/// the expanded profile listed inline. Follows <see cref="IAwsConfigSource.Changed"/> live.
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
    private AwsConfigSnapshot _snapshot;
    private CancellationTokenSource? _clusterLoad;

    // State of the expanded profile.
    private string? _expanded;
    private string? _region;
    private bool _loading;
    private string? _clusterError;
    private IReadOnlyList<ClusterInfo>? _clusters;
    private string? _selectedClusterId;
    private string? _highlightKey;

    public ProfileSwitcherViewModel(IAwsConfigSource source, IClusterCatalog catalog, IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _source = source;
        _catalog = catalog;
        _dispatcher = dispatcher;
        _snapshot = source.Current;
        _source.Changed += OnSourceChanged;
        Rebuild();
    }

    /// <summary>Raised when the user picks a cluster (click or Enter), not when one auto-selects.</summary>
    public event EventHandler<ClusterChoice>? ClusterChosen;

    /// <summary>Raised by the "New connection" action.</summary>
    public event EventHandler? NewConnectionRequested;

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
        SetHighlight(selectable[index]);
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
            case ActionRow { Action: SwitcherAction.Reload }:
                _ = ReloadAsync();
                break;
            case ActionRow { Action: SwitcherAction.NewConnection }:
                Close();
                NewConnectionRequested?.Invoke(this, EventArgs.Empty);
                break;
            default:
                break;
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
        _clusterError = null;
        _selectedClusterId = null;
        SelectedCluster = null;
        if (string.IsNullOrWhiteSpace(_region))
        {
            CancelClusterLoad();
            Rebuild();
            return;
        }

        StartClusterLoad();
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
        _clusterError = null;
        _selectedClusterId = null;
        SelectedCluster = null;
        StartClusterLoad();
    }

    /// <summary>"Re-read ~/.aws files".</summary>
    [RelayCommand]
    public async Task ReloadAsync()
    {
        IsReloading = true;
        ReloadError = null;
        try
        {
            var snapshot = await Task.Run(() => _source.ReloadAsync(CancellationToken.None));
            Apply(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            ReloadError = Display.Failure(ex);
        }
        finally
        {
            IsReloading = false;
        }
    }

    public void Dispose()
    {
        _source.Changed -= OnSourceChanged;
        CancelClusterLoad();
    }

    partial void OnFilterTextChanged(string value) => Rebuild();

    private void OnSourceChanged(object? sender, AwsConfigSnapshot snapshot) => _dispatcher.Post(() => Apply(snapshot));

    /// <summary>Takes a new snapshot, keeping the expanded profile and its clusters when it still exists.</summary>
    internal void Apply(AwsConfigSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (_expanded is not null && snapshot.Find(_expanded) is null)
        {
            CancelClusterLoad();
            _expanded = null;
            _clusters = null;
            _clusterError = null;
            _selectedClusterId = null;
            SelectedCluster = null;
        }

        OnPropertyChanged(nameof(Snapshot));
        Rebuild();
    }

    private void StartClusterLoad()
    {
        CancelClusterLoad();
        var cts = new CancellationTokenSource();
        _clusterLoad = cts;
        _loading = true;
        Rebuild();
        ClusterLoadTask = LoadClustersAsync(_expanded!, _region!, cts);
    }

    private async Task LoadClustersAsync(string profile, string region, CancellationTokenSource cts)
    {
        try
        {
            var clusters = await Task.Run(() => _catalog.ListAsync(profile, region, cts.Token), cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _clusters = clusters;
            _clusterError = null;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // Any listing failure is shown inline with its real code, never as a dialog.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _clusters = null;
            _clusterError = Display.Failure(ex);
        }

        _loading = false;
        if (_clusters is { Count: 1 } && _snapshot.Find(profile) is { } p)
        {
            // One cluster auto-selects.
            _selectedClusterId = _clusters[0].Id;
            SelectedCluster = new ClusterChoice(p, region, _clusters[0]);
        }

        Rebuild();
    }

    private void CancelClusterLoad()
    {
        if (_clusterLoad is { } cts)
        {
            cts.Cancel();
            cts.Dispose();
            _clusterLoad = null;
        }

        _loading = false;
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

    private void Rebuild()
    {
        var all = _snapshot.Profiles;
        var visible = all.Where(Matches).ToList();
        ProfileCount = all.Count;
        OnPropertyChanged(nameof(HasProfiles));
        Caption = $"Profiles · {visible.Count} of {all.Count}";
        DiagnosticText = _snapshot.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } d
            ? $"{Path.GetFileName(d.File)} line {d.Line}: {d.Message}"
            : null;

        var rows = new List<SwitcherRow>();
        foreach (var p in visible)
        {
            var expanded = p.Name == _expanded;
            rows.Add(new ProfileRow(p) { IsExpanded = expanded });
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
            else if (_clusterError is not null)
            {
                rows.Add(new MessageRow(SwitcherMessageKind.Error, _clusterError));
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
                all.Count == 0 ? "No profiles found in ~/.aws/config or ~/.aws/credentials" : $"No profile matches \"{FilterText.Trim()}\"",
                indented: false));
        }

        rows.Add(new SeparatorRow());
        rows.Add(new ActionRow(SwitcherAction.NewConnection, "New connection", NewConnectionKeys));
        rows.Add(new ActionRow(SwitcherAction.Reload, "Re-read ~/.aws files", null));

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
