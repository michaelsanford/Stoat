using CommunityToolkit.Mvvm.ComponentModel;
using Stoat.App.Controls;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;

namespace Stoat.App.ViewModels;

/// <summary>A row in the profile switcher list.</summary>
public abstract partial class SwitcherRow : ObservableObject
{
    /// <summary>Keyboard highlight (Up/Down). Drawn with the selection surface.</summary>
    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }

    /// <summary>Whether Up/Down stops on this row and Enter activates it.</summary>
    public virtual bool IsSelectable => true;

    /// <summary>Stable identity across rebuilds, so the highlight survives filtering and reloads.</summary>
    public abstract string Key { get; }

    /// <summary>What a screen reader hears when the arrows reach this row.</summary>
    public virtual string SpokenName => string.Empty;
}

/// <summary>A profile discovered in the AWS files.</summary>
public sealed partial class ProfileRow(AwsProfile profile) : SwitcherRow
{
    public AwsProfile Profile { get; } = profile;

    public string Name => Profile.Name;

    public string RegionText => Profile.Region ?? "no region";

    public string? AccountId => Profile.AccountId;

    public bool HasAccount => !string.IsNullOrEmpty(Profile.AccountId);

    public string Badge => Display.AuthBadge(Profile.Auth);

    public bool HasBadge => Badge.Length > 0;

    /// <summary>Long-lived static keys: badge in status-warning with a nudge toward SSO.</summary>
    public bool IsKeys => Profile.Auth == AuthKind.Keys;

    public string? BadgeToolTip => IsKeys ? Display.KeysNudge : null;

    public string AutomationName =>
        $"{Name}, {(HasBadge ? Badge + " " : string.Empty)}profile, {RegionText}"
        + (HasAccount ? $", account {AccountId}" : string.Empty)
        + (IsKeys ? $". {Display.KeysNudge}" : string.Empty)
        + (IsHidden ? ", hidden" : string.Empty);

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public override string SpokenName => AutomationName + (IsExpanded ? ", expanded" : ", collapsed");

    /// <summary>Hidden by the user; listed only while hidden profiles are shown, muted.</summary>
    public bool IsHidden { get; init; }

    /// <summary>Tooltip and accessible name of the row's hide or show button.</summary>
    public string HideActionName => IsHidden ? $"Show {Name} in the profile list" : $"Hide {Name} from the profile list";

    public override string Key => "p:" + Name;
}

/// <summary>A cluster listed under the expanded profile.</summary>
public sealed partial class ClusterRow(ClusterInfo cluster) : SwitcherRow
{
    public ClusterInfo Cluster { get; } = cluster;

    public string Id => Cluster.Id;

    /// <summary>The Name tag when there is one, else the id.</summary>
    public string Title => NameTag ?? Cluster.Id;

    /// <summary>The id, shown muted beside a Name tag.</summary>
    public string? IdMeta => NameTag is null ? null : Cluster.Id;

    /// <summary>The cluster's Name tag when it differs from the id.</summary>
    public string? NameTag => string.IsNullOrWhiteSpace(Cluster.Name) || Cluster.Name == Cluster.Id ? null : Cluster.Name;

    public bool HasNameTag => NameTag is not null;

    public string? PeerText => Cluster.MultiRegionPeers.Count == 0 ? null : "↔ " + string.Join(", ", Cluster.MultiRegionPeers);

    public bool HasPeer => PeerText is not null;

    public string Status => Cluster.Status;

    public StatusDotKind Dot => Cluster.Status.ToUpperInvariant() switch
    {
        "ACTIVE" => StatusDotKind.Connected,
        "CREATING" or "UPDATING" or "PENDING_SETUP" or "IDLE" => StatusDotKind.Warning,
        "FAILED" or "DELETING" or "DELETED" or "INACTIVE" => StatusDotKind.Error,
        _ => StatusDotKind.Idle,
    };

    public string AutomationName =>
        $"Cluster {Id}" + (HasNameTag ? $" ({NameTag})" : string.Empty) + $", {Status}"
        + (Cluster.MultiRegionPeers.Count == 0 ? string.Empty : ", Multi-Region peer " + string.Join(", ", Cluster.MultiRegionPeers));

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public override string SpokenName => AutomationName + (IsSelected ? ", selected" : string.Empty);

    public override string Key => "c:" + Id;
}

/// <summary>What a message row says.</summary>
public enum SwitcherMessageKind
{
    Loading,
    Error,
    Empty,
    Warning,
    NoMatch,
}

/// <summary>An inline, non-interactive line: spinner, error with its real code, empty list or warning.</summary>
public sealed class MessageRow(SwitcherMessageKind kind, string text, bool indented = true) : SwitcherRow
{
    public SwitcherMessageKind Kind { get; } = kind;

    public string Text { get; } = text;

    public bool IsIndented { get; } = indented;

    public bool IsLoading => Kind == SwitcherMessageKind.Loading;

    public bool IsError => Kind == SwitcherMessageKind.Error;

    public bool IsWarning => Kind == SwitcherMessageKind.Warning;

    public bool IsMuted => Kind is SwitcherMessageKind.Loading or SwitcherMessageKind.Empty or SwitcherMessageKind.NoMatch;

    public override bool IsSelectable => false;

    public override string Key => "m:" + Kind + ":" + Text;
}

/// <summary>Region choice for a profile without a region, or to look elsewhere when a region has no clusters.</summary>
public sealed class RegionRow(ProfileSwitcherViewModel owner, string? region) : SwitcherRow
{
    private string? _region = region;

    public static IReadOnlyList<string> Regions => ProfileSwitcherViewModel.DsqlRegions;

    public string? Region
    {
        get => _region;
        set
        {
            if (SetProperty(ref _region, value) && !string.IsNullOrWhiteSpace(value))
            {
                owner.ChooseRegion(value);
            }
        }
    }

    public override bool IsSelectable => false;

    public override string Key => "r:";
}

/// <summary>A command at the foot of the list.</summary>
public enum SwitcherAction
{
    NewConnection,
    Reload,
    ToggleHidden,
}

/// <summary>
/// "New connection" and "Re-read ~/.aws files", always present whatever the filter, and "Show hidden profiles" while
/// any profile is hidden.
/// </summary>
public sealed class ActionRow(SwitcherAction action, string label, string? keys) : SwitcherRow
{
    public SwitcherAction Action { get; } = action;

    public string Label { get; } = label;

    public string? Keys { get; } = keys;

    public bool HasKeys => Keys is not null;

    public bool IsReload => Action == SwitcherAction.Reload;

    public bool IsToggleHidden => Action == SwitcherAction.ToggleHidden;

    public bool IsNewConnection => Action == SwitcherAction.NewConnection;

    public override string SpokenName => Keys is { Length: > 0 } k ? $"{Label}, {k}" : Label;

    public override string Key => "a:" + Action;
}

/// <summary>The hairline between sections or profiles and actions.</summary>
public sealed class SeparatorRow(string key = "s:") : SwitcherRow
{
    public override bool IsSelectable => false;

    public override string Key => key;
}

/// <summary>A section caption inside the switcher list, e.g. "Local PostgreSQL".</summary>
public sealed class SectionHeaderRow(string key, string title) : SwitcherRow
{
    public string Title { get; } = title;

    public override bool IsSelectable => false;

    public override string Key => "h:" + key;
}

/// <summary>A running local Docker PostgreSQL container discovered via the Docker CLI.</summary>
public sealed class DockerContainerRow(DockerPostgresContainer container) : SwitcherRow
{
    public DockerPostgresContainer Container { get; } = container;

    public string Name => Container.ContainerName;

    public string Detail => $"{Container.Host}:{Container.Port} · {Container.Database}";

    public string Image => Container.Image;

    public bool TrustAuth => Container.TrustAuth;

    public string ToolTip => TrustAuth ? $"{Image} · trust auth" : Image;

    public static StatusDotKind Dot => StatusDotKind.Connected;

    public string AutomationName =>
        $"{Name}, local PostgreSQL, {Container.Host}:{Container.Port}, database {Container.Database}, user {Container.Username}";

    public override string SpokenName => AutomationName;

    public override string Key => "d:" + Container.ContainerId;
}
