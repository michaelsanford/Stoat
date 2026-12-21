using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;

namespace Stoat.App.ViewModels;

/// <summary>
/// An AWS profile in the form's profile list: "acme-prod · SSO", or "acme-prod · SSO · cluster account" when it is in
/// the account of a pasted cluster ARN.
/// </summary>
public sealed record ProfileOption(AwsProfile Profile)
{
    public string Name => Profile.Name;

    /// <summary>The profile is in the account that owns the pasted cluster ARN.</summary>
    public bool MatchesAccount { get; init; }

    public string Label =>
        (Display.AuthBadge(Profile.Auth) is { Length: > 0 } badge ? $"{Profile.Name} · {badge}" : Profile.Name)
        + (MatchesAccount ? " · cluster account" : string.Empty);

    public override string ToString() => Label;
}

/// <summary>A cluster choice, or the "Enter identifier manually" entry when <see cref="Cluster"/> is null.</summary>
public sealed record ClusterOption(ClusterInfo? Cluster, string Label)
{
    public const string ManualLabel = "Enter identifier manually";

    public static ClusterOption Manual { get; } = new(null, ManualLabel);

    public bool IsManual => Cluster is null;

    public static ClusterOption For(ClusterInfo cluster)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        var label = string.IsNullOrWhiteSpace(cluster.Name) || cluster.Name == cluster.Id ? cluster.Id : $"{cluster.Name} ({cluster.Id})";
        return new ClusterOption(cluster, label);
    }

    public override string ToString() => Label;
}

/// <summary>A database role choice.</summary>
public sealed record RoleOption(DbRoleKind Kind, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A token lifetime choice.</summary>
public sealed record LifetimeOption(TimeSpan Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A discovered Docker PostgreSQL container, or the manual entry option when <see cref="Container"/> is null.</summary>
public sealed record DockerContainerOption(DockerPostgresContainer? Container, string Label)
{
    public const string ManualLabel = "Enter connection details manually";

    public static DockerContainerOption Manual { get; } = new(null, ManualLabel);

    public bool IsManual => Container is null;

    public static DockerContainerOption For(DockerPostgresContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        var auth = container.TrustAuth ? " · trust" : string.Empty;
        return new DockerContainerOption(container, $"{container.ContainerName} ({container.Host}:{container.Port} · {container.Database}{auth})");
    }

    public override string ToString() => Label;
}

/// <summary>Values to start a new connection from, e.g. the cluster picked in the profile switcher.</summary>
/// <param name="AwsProfile">The profile to select; with <paramref name="Arn"/>, chosen over the account match.</param>
/// <param name="Region">The region; ignored with <paramref name="Arn"/>, which carries its own.</param>
/// <param name="Cluster">The cluster to select.</param>
/// <param name="Arn">A pasted cluster ARN: fills region and cluster, and lists profiles in its account first.</param>
/// <param name="Kind">Initial connection kind for a new connection.</param>
/// <param name="DockerContainer">A discovered Docker PostgreSQL container to pre-fill the form from.</param>
public sealed record ConnectionFormSeed(
    string? AwsProfile,
    string? Region,
    ClusterInfo? Cluster,
    ClusterArn? Arn = null,
    ConnectionKind Kind = ConnectionKind.Dsql,
    DockerPostgresContainer? DockerContainer = null);

/// <summary>Where "Test connection" is.</summary>
public enum ConnectionTestState
{
    Idle,
    Running,
    Succeeded,
    Failed,
}

/// <summary>Progress of one test stage.</summary>
public enum StageState
{
    Pending,
    Running,
    Done,
    Failed,
}

/// <summary>One line of the inline test progress.</summary>
public sealed partial class TestStageViewModel(ConnectionTestStage stage, string label) : ObservableObject
{
    public ConnectionTestStage Stage { get; } = stage;

    public string Label { get; } = label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending), nameof(IsRunning), nameof(IsDone), nameof(IsFailed))]
    public partial StageState State { get; set; }

    public bool IsPending => State == StageState.Pending;

    public bool IsRunning => State == StageState.Running;

    public bool IsDone => State == StageState.Done;

    public bool IsFailed => State == StageState.Failed;
}

/// <summary>
/// The new / edit connection dialog. Holds metadata only: a profile name, region and cluster, never credentials.
/// Validates on Test and Save through <see cref="IConnectionValidator"/>.
/// </summary>
public sealed partial class ConnectionFormViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan[] LifetimeChoices =
    [
        ConnectionProfile.DefaultTokenLifetime,
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(12),
        TimeSpan.FromDays(1),
        ConnectionProfile.MaxTokenLifetime,
    ];

    private readonly IClusterCatalog _catalog;
    private readonly IConnectionValidator _validator;
    private readonly IConnectionTester _tester;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDockerPostgresDiscovery _docker;
    private readonly ILocalPasswordStore _localPasswords;
    private readonly IReadOnlyList<ConnectionProfile> _others;
    private readonly ConnectionProfile? _existing;
    private readonly Guid _id;
    private readonly TaskCompletionSource<ConnectionProfile?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _clusterLoad;
    private CancellationTokenSource? _dockerLoad;
    private CancellationTokenSource? _test;
    private string? _wantedClusterId;
    private string? _wantedDockerContainerId;
    private string? _autoFilledName;
    private readonly bool _initialising = true;

    /// <summary>Set while <see cref="ApplyArn"/> fills several fields: it starts the one cluster listing itself.</summary>
    private bool _applyingArn;
    private readonly IReadOnlyList<AwsProfile> _allProfiles;
    private ClusterArn? _arn;

    public ConnectionFormViewModel(
        AwsConfigSnapshot snapshot,
        IClusterCatalog catalog,
        IConnectionValidator validator,
        IConnectionTester tester,
        IUiDispatcher dispatcher,
        IReadOnlyList<ConnectionProfile> others,
        ConnectionProfile? existing = null,
        ConnectionFormSeed? seed = null,
        IDockerPostgresDiscovery? docker = null,
        ILocalPasswordStore? localPasswords = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(tester);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(others);
        _catalog = catalog;
        _validator = validator;
        _tester = tester;
        _dispatcher = dispatcher;
        _docker = docker ?? NullDockerPostgresDiscovery.Instance;
        _localPasswords = localPasswords ?? new InMemoryLocalPasswordStore();
        _existing = existing;
        _others = existing is null ? others : others.Where(o => o.Id != existing.Id).ToList();
        _id = existing?.Id ?? Guid.NewGuid();

        _allProfiles = snapshot.Profiles;
        Profiles = snapshot.Profiles.Select(p => new ProfileOption(p)).ToList();
        RoleOptions = [new(DbRoleKind.Admin, "admin (DbConnectAdmin)"), new(DbRoleKind.Custom, "Custom role (DbConnect)")];
        var lifetimes = LifetimeChoices.Select(t => new LifetimeOption(t, LifetimeLabel(t))).ToList();
        if (existing is not null && !existing.IsLocalPostgres && lifetimes.All(l => l.Value != existing.TokenLifetime))
        {
            lifetimes.Add(new LifetimeOption(existing.TokenLifetime, Display.Lifetime(existing.TokenLifetime)));
        }

        LifetimeOptions = lifetimes;

        if (existing is not null)
        {
            Title = "Edit connection";
            Kind = existing.Kind;
            Name = existing.Name;
            Environment = existing.Environment;
            ReadOnly = existing.ReadOnly;
            ConfirmWrites = existing.ConfirmWrites;
            SelectedRole = RoleOptions.First(r => r.Kind == existing.RoleKind);
            SelectedLifetime = LifetimeOptions.FirstOrDefault(l => l.Value == existing.TokenLifetime) ?? LifetimeOptions[0];

            if (existing.IsLocalPostgres)
            {
                LocalHost = existing.Endpoint ?? ConnectionProfile.DefaultLocalHost;
                LocalPortText = existing.EffectivePort.ToString(CultureInfo.InvariantCulture);
                LocalDatabase = existing.EffectiveDatabase;
                LocalUsername = existing.DbUser;
                LocalPassword = _localPasswords.GetPassword(existing.Id) ?? string.Empty;
                AutoSsoSignIn = false;
            }
            else
            {
                SelectedProfile = Profiles.FirstOrDefault(p => p.Name == existing.AwsProfile);
                Region = existing.Region;
                _wantedClusterId = existing.ClusterId;
                CustomRole = existing.CustomRole ?? string.Empty;
                AutoSsoSignIn = existing.AutoSsoSignIn;
                if (existing.ClusterId.Length > 0)
                {
                    var known = new ClusterInfo(existing.ClusterId, string.Empty, existing.Region, string.Empty, existing.Endpoint, null, []);
                    ClusterOptions.Add(ClusterOption.For(known));
                    ClusterOptions.Add(ClusterOption.Manual);
                    SelectedClusterOption = ClusterOptions[0];
                }
            }
        }
        else
        {
            Title = "New connection";
            Kind = seed?.DockerContainer is not null ? ConnectionKind.LocalPostgres : seed?.Kind ?? ConnectionKind.Dsql;
            Environment = EnvironmentKind.Dev;
            SelectedRole = RoleOptions[0];
            SelectedLifetime = LifetimeOptions[0];
            AutoSsoSignIn = !IsLocalPostgres;
            SelectedProfile = (seed?.AwsProfile is { } name ? Profiles.FirstOrDefault(p => p.Name == name) : null)
                ?? Profiles.FirstOrDefault(p => p.Name == "default")
                ?? (Profiles.Count > 0 ? Profiles[0] : null);
            Region = seed?.Region ?? SelectedProfile?.Profile.Region ?? string.Empty;
            if (seed?.DockerContainer is { } container)
            {
                _wantedDockerContainerId = container.ContainerId;
                Name = container.ContainerName;
                _autoFilledName = container.ContainerName;
                LocalHost = container.Host;
                LocalPortText = container.Port.ToString(CultureInfo.InvariantCulture);
                LocalDatabase = container.Database;
                LocalUsername = container.Username;
                LocalPassword = container.Password ?? string.Empty;
            }
            else if (IsDsql && seed?.Cluster is { } cluster)
            {
                _wantedClusterId = cluster.Id;
                ClusterOptions.Add(ClusterOption.For(cluster));
                ClusterOptions.Add(ClusterOption.Manual);
                SelectedClusterOption = ClusterOptions[0];
                Name = cluster.Name is { Length: > 0 } n ? n : cluster.Id;
            }
        }

        RebuildStages();
        _initialising = false;
        if (IsLocalPostgres)
        {
            StartDockerLoad();
        }
        else
        {
            UpdateProfileHint();
            UpdateEndpoint();
            if (existing is null && seed?.Arn is { } seededArn)
            {
                ApplyArn(seededArn, seed.AwsProfile);
                ArnText = seededArn.ToString();
            }
            else
            {
                StartClusterLoad();
            }
        }
    }

    public static string SaveKeys { get; } = KeyCaps.Command("Enter");

    public string Title { get; }

    /// <summary>Completes with the saved connection, or null when cancelled.</summary>
    public Task<ConnectionProfile?> Completion => _completion.Task;

    public bool IsClosed => _completion.Task.IsCompleted;

    // Connection kind ----------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDsql), nameof(IsLocalPostgres), nameof(ShowArnField))]
    public partial ConnectionKind Kind { get; set; }

    public bool IsDsql
    {
        get => Kind == ConnectionKind.Dsql;
        set
        {
            if (value)
            {
                Kind = ConnectionKind.Dsql;
            }
        }
    }

    public bool IsLocalPostgres
    {
        get => Kind == ConnectionKind.LocalPostgres;
        set
        {
            if (value)
            {
                Kind = ConnectionKind.LocalPostgres;
            }
        }
    }

    public bool CanChangeKind => _existing is null;

    // Local PostgreSQL / Docker discovery --------------------------------------------------------

    public ObservableCollection<DockerContainerOption> DockerContainers { get; } = [];

    [ObservableProperty]
    public partial DockerContainerOption? SelectedDockerContainer { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingDocker { get; private set; }

    [ObservableProperty]
    public partial string DockerHint { get; private set; } = string.Empty;

    public Task DockerLoadTask { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    public partial string LocalHost { get; set; } = ConnectionProfile.DefaultLocalHost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEndpointError))]
    public partial string? EndpointError { get; private set; }

    public bool HasEndpointError => EndpointError is not null;

    [ObservableProperty]
    public partial string LocalPortText { get; set; } = ConnectionProfile.DefaultPort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPortError))]
    public partial string? PortError { get; private set; }

    public bool HasPortError => PortError is not null;

    [ObservableProperty]
    public partial string LocalDatabase { get; set; } = ConnectionProfile.DefaultDatabase;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDatabaseError))]
    public partial string? DatabaseError { get; private set; }

    public bool HasDatabaseError => DatabaseError is not null;

    [ObservableProperty]
    public partial string LocalUsername { get; set; } = ConnectionProfile.DefaultLocalUser;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUsernameError))]
    public partial string? UsernameError { get; private set; }

    public bool HasUsernameError => UsernameError is not null;

    [ObservableProperty]
    public partial string LocalPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RevealPasswordLabel))]
    public partial bool RevealPassword { get; set; }

    public string RevealPasswordLabel => RevealPassword ? "Hide password" : "Show password";

    // Name ---------------------------------------------------------------------------------------

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNameError))]
    public partial string? NameError { get; private set; }

    public bool HasNameError => NameError is not null;

    // Environment --------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProd), nameof(IsStaging), nameof(IsDev))]
    public partial EnvironmentKind Environment { get; set; }

    public bool IsProd
    {
        get => Environment == EnvironmentKind.Prod;
        set
        {
            if (value)
            {
                Environment = EnvironmentKind.Prod;
            }
        }
    }

    public bool IsStaging
    {
        get => Environment == EnvironmentKind.Staging;
        set
        {
            if (value)
            {
                Environment = EnvironmentKind.Staging;
            }
        }
    }

    public bool IsDev
    {
        get => Environment == EnvironmentKind.Dev;
        set
        {
            if (value)
            {
                Environment = EnvironmentKind.Dev;
            }
        }
    }

    // Cluster ARN --------------------------------------------------------------------------------

    /// <summary>The quick path for a new connection: paste a cluster ARN to fill in the region and cluster.</summary>
    public bool ShowArnField => _existing is null && IsDsql;

    [ObservableProperty]
    public partial string ArnText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArnError))]
    public partial string? ArnError { get; private set; }

    public bool HasArnError => ArnError is not null;

    /// <summary>What the pasted ARN filled in, or how to use the field.</summary>
    [ObservableProperty]
    public partial string ArnHint { get; private set; } = "Paste one to fill in the region and cluster, and list profiles in its account first";

    // Profile ------------------------------------------------------------------------------------

    /// <summary>Every profile; profiles in the account of a pasted cluster ARN come first, but any can be chosen.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ProfileOption> Profiles { get; private set; }

    [ObservableProperty]
    public partial ProfileOption? SelectedProfile { get; set; }

    [ObservableProperty]
    public partial string ProfileHint { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool ProfileHintIsWarning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileError))]
    public partial string? ProfileError { get; private set; }

    public bool HasProfileError => ProfileError is not null;

    // Region -------------------------------------------------------------------------------------

    [ObservableProperty]
    public partial string Region { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRegionError))]
    public partial string? RegionError { get; private set; }

    public bool HasRegionError => RegionError is not null;

    // Cluster ------------------------------------------------------------------------------------

    public ObservableCollection<ClusterOption> ClusterOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManualCluster))]
    public partial ClusterOption? SelectedClusterOption { get; set; }

    public bool IsManualCluster => SelectedClusterOption?.IsManual ?? false;

    [ObservableProperty]
    public partial string ManualClusterId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoadingClusters { get; private set; }

    /// <summary>Why the cluster list could not be loaded, with the real code.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClusterLoadError))]
    public partial string? ClusterLoadError { get; private set; }

    public bool HasClusterLoadError => ClusterLoadError is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClusterError))]
    public partial string? ClusterError { get; private set; }

    public bool HasClusterError => ClusterError is not null;

    public Task ClusterLoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>Read-only: the cluster's reported endpoint, else derived from id and region.</summary>
    [ObservableProperty]
    public partial string Endpoint { get; private set; } = string.Empty;

    // Role ---------------------------------------------------------------------------------------

    public IReadOnlyList<RoleOption> RoleOptions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomRole), nameof(RoleNameText), nameof(RoleHint), nameof(RoleNameHint))]
    public partial RoleOption SelectedRole { get; set; }

    public bool IsCustomRole => SelectedRole.Kind == DbRoleKind.Custom;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoleNameText))]
    public partial string CustomRole { get; set; } = string.Empty;

    /// <summary>The role name box: the custom role, or "admin" (read-only) for the admin role.</summary>
    public string RoleNameText
    {
        get => IsCustomRole ? CustomRole : ConnectionProfile.AdminRole;
        set
        {
            if (IsCustomRole)
            {
                CustomRole = value;
            }
        }
    }

    public string RoleHint => IsCustomRole ? "Needs dsql:DbConnect" : "Needs dsql:DbConnectAdmin";

    public string RoleNameHint => IsCustomRole ? "Mapped with AWS IAM GRANT" : "Built-in admin role";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomRoleError))]
    public partial string? CustomRoleError { get; private set; }

    public bool HasCustomRoleError => CustomRoleError is not null;

    // Lifetime and safety ------------------------------------------------------------------------

    public IReadOnlyList<LifetimeOption> LifetimeOptions { get; }

    [ObservableProperty]
    public partial LifetimeOption SelectedLifetime { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLifetimeError))]
    public partial string? LifetimeError { get; private set; }

    public bool HasLifetimeError => LifetimeError is not null;

    [ObservableProperty]
    public partial bool ReadOnly { get; set; }

    [ObservableProperty]
    public partial bool ConfirmWrites { get; set; }

    [ObservableProperty]
    public partial bool AutoSsoSignIn { get; set; } = true;

    /// <summary>Errors the validator reported against no visible field.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFormError))]
    public partial string? FormError { get; private set; }

    public bool HasFormError => FormError is not null;

    /// <summary>The first field with an error after the last validation, for focus.</summary>
    [ObservableProperty]
    public partial string? FirstInvalidField { get; private set; }

    // Test ---------------------------------------------------------------------------------------

    public ObservableCollection<TestStageViewModel> Stages { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTesting), nameof(HasTestPanel), nameof(TestSucceeded), nameof(TestFailed), nameof(ShowStages))]
    public partial ConnectionTestState TestState { get; private set; }

    public bool IsTesting => TestState == ConnectionTestState.Running;

    public bool HasTestPanel => TestState != ConnectionTestState.Idle;

    public bool TestSucceeded => TestState == ConnectionTestState.Succeeded;

    public bool TestFailed => TestState == ConnectionTestState.Failed;

    /// <summary>The stage list shows while testing and stays after a failure, with the failed stage marked.</summary>
    public bool ShowStages => IsTesting || TestFailed;

    [ObservableProperty]
    public partial string TestLead { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string TestDetail { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestHint))]
    public partial string? TestHint { get; private set; }

    public bool HasTestHint => !string.IsNullOrEmpty(TestHint);

    public Task TestTask { get; private set; } = Task.CompletedTask;

    // Commands -----------------------------------------------------------------------------------

    /// <summary>"Test connection": validates, then runs the tester showing each stage inline.</summary>
    [RelayCommand]
    public Task Test()
    {
        if (IsTesting || IsClosed || !Validate())
        {
            return Task.CompletedTask;
        }

        TestTask = RunTestAsync(BuildCandidate());
        return TestTask;
    }

    /// <summary>"Save" (Ctrl+Enter / Cmd+Enter): validates and completes with the connection.</summary>
    [RelayCommand]
    public void Save()
    {
        if (IsClosed || !Validate())
        {
            return;
        }

        CancelTest();
        CancelClusterLoad();
        CancelDockerLoad();
        var candidate = BuildCandidate();
        if (candidate.IsLocalPostgres)
        {
            _localPasswords.SetPassword(candidate.Id, LocalPassword);
        }

        _completion.TrySetResult(candidate);
        OnPropertyChanged(nameof(IsClosed));
    }

    /// <summary>"Cancel" (Esc): closes without saving.</summary>
    [RelayCommand]
    public void Cancel()
    {
        CancelTest();
        CancelClusterLoad();
        CancelDockerLoad();
        _completion.TrySetResult(null);
        OnPropertyChanged(nameof(IsClosed));
    }

    [RelayCommand]
    public void ReloadClusters() => StartClusterLoad();

    [RelayCommand]
    public void ReloadDocker() => StartDockerLoad();

    [RelayCommand]
    public void ToggleRevealPassword() => RevealPassword = !RevealPassword;

    public void Dispose()
    {
        CancelTest();
        CancelClusterLoad();
        CancelDockerLoad();
    }

    /// <summary>The connection as currently entered.</summary>
    public ConnectionProfile BuildCandidate()
    {
        if (IsLocalPostgres)
        {
            var parsedPort = int.TryParse(LocalPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
            return new ConnectionProfile
            {
                Id = _id,
                Kind = ConnectionKind.LocalPostgres,
                Name = Name.Trim(),
                Environment = Environment,
                Endpoint = LocalHost.Trim(),
                Port = parsedPort,
                Database = LocalDatabase.Trim(),
                Username = LocalUsername.Trim(),
                ReadOnly = ReadOnly,
                ConfirmWrites = ConfirmWrites,
                AutoSsoSignIn = false,
            };
        }

        return new ConnectionProfile
        {
            Id = _id,
            Kind = ConnectionKind.Dsql,
            Name = Name.Trim(),
            Environment = Environment,
            AwsProfile = SelectedProfile?.Name ?? string.Empty,
            Region = Region.Trim(),
            ClusterId = EffectiveClusterId,
            Endpoint = IsManualCluster ? null : SelectedClusterOption?.Cluster?.Endpoint,
            RoleKind = SelectedRole.Kind,
            CustomRole = IsCustomRole ? CustomRole.Trim() : null,
            TokenLifetime = SelectedLifetime.Value,
            ReadOnly = ReadOnly,
            ConfirmWrites = ConfirmWrites,
            AutoSsoSignIn = AutoSsoSignIn,
        };
    }

    /// <summary>Runs the validator and shows each error under its field. True when valid.</summary>
    public bool Validate()
    {
        var errors = _validator.Validate(BuildCandidate(), _others);
        string? For(string field) => errors.FirstOrDefault(e => e.Field == field)?.Message;
        NameError = For(ConnectionFields.Name);
        ProfileError = For(ConnectionFields.AwsProfile);
        RegionError = For(ConnectionFields.Region);
        ClusterError = For(ConnectionFields.ClusterId);
        CustomRoleError = For(ConnectionFields.CustomRole);
        LifetimeError = For(ConnectionFields.TokenLifetime);
        EndpointError = For(ConnectionFields.Endpoint);
        PortError = For(ConnectionFields.Port);
        DatabaseError = For(ConnectionFields.Database);
        UsernameError = For(ConnectionFields.Username);
        string[] known =
        [
            ConnectionFields.Name, ConnectionFields.AwsProfile, ConnectionFields.Region,
            ConnectionFields.ClusterId, ConnectionFields.CustomRole, ConnectionFields.TokenLifetime,
            ConnectionFields.Endpoint, ConnectionFields.Port, ConnectionFields.Database, ConnectionFields.Username,
        ];
        var other = errors.Where(e => !known.Contains(e.Field)).Select(e => e.Message).ToList();
        FormError = other.Count == 0 ? null : string.Join(" ", other);
        string[] order = IsLocalPostgres
            ? [ConnectionFields.Name, ConnectionFields.Endpoint, ConnectionFields.Port, ConnectionFields.Database, ConnectionFields.Username]
            : [ConnectionFields.Name, ConnectionFields.AwsProfile, ConnectionFields.Region, ConnectionFields.ClusterId, ConnectionFields.CustomRole, ConnectionFields.TokenLifetime];
        FirstInvalidField = null;
        FirstInvalidField = order.FirstOrDefault(f => errors.Any(e => e.Field == f));
        return errors.Count == 0;
    }

    private string EffectiveClusterId =>
        IsManualCluster ? ManualClusterId.Trim() : SelectedClusterOption?.Cluster?.Id ?? string.Empty;

    private static string LifetimeLabel(TimeSpan t)
    {
        if (t == ConnectionProfile.DefaultTokenLifetime)
        {
            return Display.Lifetime(t) + " (default)";
        }

        return t == ConnectionProfile.MaxTokenLifetime ? Display.Lifetime(t) + " (maximum)" : Display.Lifetime(t);
    }

    [GeneratedRegex(@"^[a-z]{2}(-[a-z]+)+-\d{1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex RegionShape();

    partial void OnKindChanged(ConnectionKind value)
    {
        if (_initialising)
        {
            return;
        }

        ClearErrors();
        CancelTest();
        ResetTest();
        RebuildStages();
        if (value == ConnectionKind.LocalPostgres)
        {
            CancelClusterLoad();
            AutoSsoSignIn = false;
            StartDockerLoad();
        }
        else
        {
            CancelDockerLoad();
            AutoSsoSignIn = true;
            UpdateProfileHint();
            UpdateEndpoint();
            StartClusterLoad();
        }
    }

    partial void OnSelectedDockerContainerChanged(DockerContainerOption? value)
    {
        if (value?.Container is not { } container)
        {
            return;
        }

        LocalHost = container.Host;
        LocalPortText = container.Port.ToString(CultureInfo.InvariantCulture);
        LocalDatabase = container.Database;
        LocalUsername = container.Username;
        if (!string.IsNullOrEmpty(container.Password))
        {
            LocalPassword = container.Password;
        }
        else if (container.TrustAuth)
        {
            LocalPassword = string.Empty;
        }
        if (string.IsNullOrWhiteSpace(Name) || string.Equals(Name, _autoFilledName, StringComparison.Ordinal))
        {
            Name = container.ContainerName;
            _autoFilledName = container.ContainerName;
        }

        EndpointError = null;
        PortError = null;
        DatabaseError = null;
        UsernameError = null;
        ResetTest();
    }

    partial void OnLocalHostChanged(string value)
    {
        EndpointError = null;
        if (!_initialising)
        {
            ResetTest();
        }
    }

    partial void OnLocalPortTextChanged(string value)
    {
        PortError = null;
        if (!_initialising)
        {
            ResetTest();
        }
    }

    partial void OnLocalDatabaseChanged(string value)
    {
        DatabaseError = null;
        if (!_initialising)
        {
            ResetTest();
        }
    }

    partial void OnLocalUsernameChanged(string value)
    {
        UsernameError = null;
        if (!_initialising)
        {
            ResetTest();
        }
    }

    partial void OnLocalPasswordChanged(string value)
    {
        if (!_initialising)
        {
            ResetTest();
        }
    }

    private void ClearErrors()
    {
        NameError = null;
        ProfileError = null;
        RegionError = null;
        ClusterError = null;
        CustomRoleError = null;
        LifetimeError = null;
        EndpointError = null;
        PortError = null;
        DatabaseError = null;
        UsernameError = null;
        FormError = null;
    }

    private void RebuildStages()
    {
        Stages.Clear();
        if (IsLocalPostgres)
        {
            Stages.Add(new(ConnectionTestStage.Connecting, "Connect to PostgreSQL (TLS preferred)"));
            Stages.Add(new(ConnectionTestStage.Querying, "Run SELECT 1"));
        }
        else
        {
            Stages.Add(new(ConnectionTestStage.ResolvingCredentials, "Resolve credentials"));
            Stages.Add(new(ConnectionTestStage.GeneratingToken, "Generate auth token"));
            Stages.Add(new(ConnectionTestStage.Connecting, "Connect with TLS (verify-full)"));
            Stages.Add(new(ConnectionTestStage.Querying, "Run SELECT 1"));
        }
    }

    private void StartDockerLoad()
    {
        CancelDockerLoad();
        var cts = new CancellationTokenSource();
        _dockerLoad = cts;
        IsLoadingDocker = true;
        DockerHint = "Scanning running Docker containers…";
        DockerLoadTask = LoadDockerAsync(cts);
    }

    private async Task LoadDockerAsync(CancellationTokenSource cts)
    {
        try
        {
            using (cts)
            {
                DockerDiscoveryResult result;
                try
                {
                    result = await Task.Run(() => _docker.DiscoverAsync(cts.Token), cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return;
                }
#pragma warning disable CA1031 // Discovery failures are shown inline as a hint.
                catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
                {
                    if (cts.IsCancellationRequested || !ReferenceEquals(_dockerLoad, cts))
                    {
                        return;
                    }

                    _dockerLoad = null;
                    IsLoadingDocker = false;
                    DockerContainers.Clear();
                    DockerContainers.Add(DockerContainerOption.Manual);
                    SelectedDockerContainer = DockerContainerOption.Manual;
                    DockerHint = Display.FailureMessage(ex);
                    return;
                }

                if (cts.IsCancellationRequested || !ReferenceEquals(_dockerLoad, cts))
                {
                    return;
                }

                _dockerLoad = null;
                IsLoadingDocker = false;
                DockerContainers.Clear();
                foreach (var c in result.Containers)
                {
                    DockerContainers.Add(DockerContainerOption.For(c));
                }

                DockerContainers.Add(DockerContainerOption.Manual);
                if (_wantedDockerContainerId is not null
                    && DockerContainers.FirstOrDefault(o => o.Container?.ContainerId == _wantedDockerContainerId) is { } match)
                {
                    SelectedDockerContainer = match;
                    _wantedDockerContainerId = null;
                }
                DockerHint = result.Status switch
                {
                    DockerDiscoveryStatus.NotInstalled => "Docker CLI not found. Enter connection details manually.",
                    DockerDiscoveryStatus.DaemonUnavailable => "Docker is not running. Start Docker and reload, or enter details manually.",
                    DockerDiscoveryStatus.Failed => result.Message ?? "Could not scan Docker containers. Enter details manually.",
                    _ when result.Containers.Count == 0 => "No running PostgreSQL containers found.",
                    _ when result.Containers.Count == 1 => "Found 1 running PostgreSQL container.",
                    _ => string.Create(CultureInfo.InvariantCulture, $"Found {result.Containers.Count} running PostgreSQL containers."),
                };
            }
        }
        finally
        {
            if (ReferenceEquals(_dockerLoad, cts))
            {
                _dockerLoad = null;
            }
        }
    }

    private void CancelDockerLoad()
    {
        if (_dockerLoad is { } cts)
        {
            cts.Cancel();
            _dockerLoad = null;
        }

        IsLoadingDocker = false;
    }

    partial void OnNameChanged(string value) => NameError = null;

    partial void OnArnTextChanged(string value)
    {
        if (ClusterArn.TryParse(value, out var arn))
        {
            ArnError = null;
            if (arn != _arn)
            {
                ApplyArn(arn, explicitProfile: null);
            }
        }
        else
        {
            ArnError = ClusterArn.LooksLikeArn(value)
                ? "Not a DSQL cluster ARN. Expected arn:aws:dsql:<region>:<account>:cluster/<id>"
                : null;
        }
    }

    /// <summary>
    /// Fills the form from a cluster ARN: its region and cluster, a profile in its account when there is one (else the
    /// current one), and those profiles listed first. Any profile stays selectable: access can also be granted across
    /// accounts, for example through AWS RAM or a resource policy.
    /// </summary>
    private void ApplyArn(ClusterArn arn, string? explicitProfile)
    {
        _arn = arn;
        var current = SelectedProfile?.Name;
        var options = _allProfiles
            .Select(p => new ProfileOption(p) { MatchesAccount = p.AccountId == arn.AccountId })
            .OrderByDescending(o => o.MatchesAccount)
            .ToList();
        Profiles = options;

        var pick = (explicitProfile is null ? null : options.FirstOrDefault(o => o.Name == explicitProfile))
            ?? options.FirstOrDefault(o => o.MatchesAccount && o.Name == current)
            ?? options.FirstOrDefault(o => o.MatchesAccount)
            ?? options.FirstOrDefault(o => o.Name == current)
            ?? (options.Count > 0 ? options[0] : null);
        CancelClusterLoad();
        _applyingArn = true;
        try
        {
            SelectedProfile = pick;
            Region = arn.Region;
        }
        finally
        {
            _applyingArn = false;
        }

        // Shown as chosen now; the listing, when it arrives, selects the same cluster or keeps the identifier typed.
        _wantedClusterId = arn.ClusterId;
        var cluster = new ClusterInfo(arn.ClusterId, arn.ToString(), arn.Region, string.Empty, null, null, []);
        ClusterOptions.Clear();
        ClusterOptions.Add(ClusterOption.For(cluster));
        ClusterOptions.Add(ClusterOption.Manual);
        SelectedClusterOption = ClusterOptions[0];
        if (string.IsNullOrWhiteSpace(Name))
        {
            Name = arn.ClusterId;
        }

        var matches = options.Count(o => o.MatchesAccount);
        ArnHint = matches switch
        {
            0 => $"Account {arn.AccountId} · {arn.Region}. No profile is in that account; any profile granted access can connect.",
            1 => $"Account {arn.AccountId} · {arn.Region}. One profile is in that account and is listed first.",
            _ => $"Account {arn.AccountId} · {arn.Region}. {matches} profiles are in that account and are listed first.",
        };
        UpdateProfileHint();
        UpdateEndpoint();
        ResetTest();
        StartClusterLoad();
    }

    partial void OnEnvironmentChanged(EnvironmentKind value)
    {
        if (_initialising)
        {
            return;
        }

        // PROD turns on read-only and write confirmation by default.
        ReadOnly = value == EnvironmentKind.Prod;
        ConfirmWrites = value == EnvironmentKind.Prod;
        ResetTest();
    }

    partial void OnSelectedProfileChanged(ProfileOption? value)
    {
        if (_initialising)
        {
            return;
        }

        ProfileError = null;
        UpdateProfileHint();
        ForgetCluster();
        if (value?.Profile.Region is { Length: > 0 } region)
        {
            Region = region;
        }

        ResetTest();
        if (!_applyingArn)
        {
            StartClusterLoad();
        }
    }

    partial void OnRegionChanged(string value)
    {
        RegionError = null;
        if (_initialising)
        {
            return;
        }

        ForgetCluster();
        UpdateEndpoint();
        ResetTest();
        if (!_applyingArn && RegionShape().IsMatch(value.Trim()))
        {
            StartClusterLoad();
        }
    }

    partial void OnSelectedClusterOptionChanged(ClusterOption? value)
    {
        ClusterError = null;
        if (value?.Cluster is { } c)
        {
            _wantedClusterId = c.Id;
        }

        UpdateEndpoint();
        if (!_initialising)
        {
            ResetTest();
        }
    }

    partial void OnManualClusterIdChanged(string value)
    {
        ClusterError = null;
        UpdateEndpoint();
    }

    partial void OnSelectedRoleChanged(RoleOption value)
    {
        CustomRoleError = null;
        if (!_initialising)
        {
            ResetTest();
        }
    }

    partial void OnCustomRoleChanged(string value) => CustomRoleError = null;

    partial void OnSelectedLifetimeChanged(LifetimeOption value) => LifetimeError = null;

    private void UpdateProfileHint()
    {
        var p = SelectedProfile?.Profile;
        ProfileHintIsWarning = p?.Auth == AuthKind.Keys;
        if (_arn is { } arn && p is not null && p.Auth != AuthKind.Keys && p.AccountId != arn.AccountId)
        {
            ProfileHint = p.AccountId is { } a
                ? $"Account {a}, not the cluster's {arn.AccountId}: connects only if granted access"
                : $"Account unknown: connects only if it can reach account {arn.AccountId}";
            return;
        }

        ProfileHint = p switch
        {
            null => Profiles.Count == 0 ? "No profiles found in ~/.aws" : string.Empty,
            { Auth: AuthKind.Keys } => Display.KeysNudge,
            _ => string.Join(" · ", new[] { p.AccountId is { } a ? "Account " + a : null, p.RoleName }.Where(s => s is not null))
                is { Length: > 0 } text ? text : Display.AuthBadge(p.Auth) + " profile",
        };
    }

    private void UpdateEndpoint()
    {
        var id = EffectiveClusterId;
        var region = Region.Trim();
        Endpoint = !IsManualCluster && SelectedClusterOption?.Cluster?.Endpoint is { Length: > 0 } ep
            ? ep
            : id.Length > 0 && region.Length > 0 ? ConnectionProfile.DeriveEndpoint(id, region) : string.Empty;
    }

    private void StartClusterLoad()
    {
        CancelClusterLoad();
        var profile = SelectedProfile?.Name;
        var region = Region.Trim();
        if (profile is null || !RegionShape().IsMatch(region))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _clusterLoad = cts;
        IsLoadingClusters = true;
        ClusterLoadError = null;
        ClusterLoadTask = LoadClustersAsync(profile, region, cts);
    }

    private async Task LoadClustersAsync(string profile, string region, CancellationTokenSource cts)
    {
        try
        {
            using (cts)
            {
                IReadOnlyList<ClusterInfo> clusters;
                try
                {
                    clusters = await Task.Run(() => _catalog.ListAsync(profile, region, cts.Token), cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return;
                }
#pragma warning disable CA1031 // Listing failures are shown inline under the field with their real code.
                catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
                {
                    if (cts.IsCancellationRequested || !ReferenceEquals(_clusterLoad, cts))
                    {
                        return;
                    }

                    _clusterLoad = null;
                    IsLoadingClusters = false;
                    ClusterLoadError = Display.Failure(ex);
                    EnsureManualOption();
                    return;
                }

                if (cts.IsCancellationRequested || !ReferenceEquals(_clusterLoad, cts))
                {
                    return;
                }

                _clusterLoad = null;
                IsLoadingClusters = false;
                var wanted = _wantedClusterId;
                var manual = IsManualCluster ? ManualClusterId : null;
                var previous = SelectedClusterOption?.Cluster;
                ClusterOptions.Clear();
                foreach (var c in clusters)
                {
                    ClusterOptions.Add(ClusterOption.For(c));
                }

                ClusterOptions.Add(ClusterOption.Manual);

                if (manual is not null)
                {
                    SelectedClusterOption = ClusterOption.Manual;
                }
                else if (wanted is not null && ClusterOptions.FirstOrDefault(o => o.Cluster?.Id == wanted) is { } match)
                {
                    SelectedClusterOption = match;
                }
                else if (wanted is not null && previous is not null && previous.Id == wanted)
                {
                    // Saved or seeded cluster not listed here (other region, or no list permission): keep it typed.
                    SelectedClusterOption = ClusterOption.Manual;
                    ManualClusterId = wanted;
                }
                else if (clusters.Count == 1)
                {
                    SelectedClusterOption = ClusterOptions[0];
                }
                else
                {
                    SelectedClusterOption = null;
                }

                UpdateEndpoint();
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

    /// <summary>A different profile or region lists different clusters: drop the listed choice, keep a typed id.</summary>
    private void ForgetCluster()
    {
        _wantedClusterId = null;
        if (IsManualCluster)
        {
            return;
        }

        SelectedClusterOption = null;
        ClusterOptions.Clear();
        ClusterOptions.Add(ClusterOption.Manual);
    }

    private void EnsureManualOption()
    {
        if (!ClusterOptions.Contains(ClusterOption.Manual))
        {
            ClusterOptions.Add(ClusterOption.Manual);
        }
    }

    private void CancelClusterLoad()
    {
        if (_clusterLoad is { } cts)
        {
            cts.Cancel();
            _clusterLoad = null;
        }

        IsLoadingClusters = false;
    }

    private async Task RunTestAsync(ConnectionProfile candidate)
    {
        CancelTest();
        using var cts = new CancellationTokenSource();
        _test = cts;
        foreach (var s in Stages)
        {
            s.State = StageState.Pending;
        }

        TestLead = "Testing";
        TestDetail = string.Empty;
        TestHint = null;
        TestState = ConnectionTestState.Running;
        var progress = new DispatcherProgress(this, cts);

        ConnectionTestResult result;
        try
        {
            var password = candidate.IsLocalPostgres ? LocalPassword : null;
            result = await Task.Run(() => _tester.TestAsync(candidate, password, progress, cts.Token), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (ReferenceEquals(_test, cts))
            {
                _test = null;
                TestState = ConnectionTestState.Idle;
            }

            return;
        }
        catch (AuthException ex)
        {
            result = new ConnectionTestResult(false, null, ex.Code, ex.Message, null);
        }
#pragma warning disable CA1031 // The test reports any failure inline with its type as the code.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            result = new ConnectionTestResult(false, null, Display.FailureCode(ex), Display.FailureMessage(ex), null);
        }

        if (cts.IsCancellationRequested || !ReferenceEquals(_test, cts))
        {
            return;
        }

        _test = null;
        ShowResult(result);
    }

    private void ReportStage(ConnectionTestStage stage)
    {
        if (TestState != ConnectionTestState.Running)
        {
            return;
        }

        foreach (var s in Stages)
        {
            s.State = s.Stage < stage ? StageState.Done : s.Stage == stage ? StageState.Running : StageState.Pending;
        }
    }

    private void ShowResult(ConnectionTestResult result)
    {
        if (result.Success)
        {
            foreach (var s in Stages)
            {
                s.State = StageState.Done;
            }

            TestLead = "Connected";
            var parts = new List<string>();
            if (result.Latency is { } latency)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{Math.Round(latency.TotalMilliseconds)} ms"));
            }

            if (!string.IsNullOrWhiteSpace(result.ServerVersion))
            {
                parts.Add(result.ServerVersion!);
            }

            parts.Add(IsLocalPostgres
                ? "user " + LocalUsername.Trim()
                : "role " + (IsCustomRole ? CustomRole.Trim() : ConnectionProfile.AdminRole));
            if (result.SessionReadOnlyVerified == true)
            {
                parts.Add("read-only verified");
            }

            TestDetail = string.Join(" · ", parts);
            TestHint = null;
            TestState = ConnectionTestState.Succeeded;
        }
        else
        {
            foreach (var s in Stages.Where(s => s.State == StageState.Running))
            {
                s.State = StageState.Failed;
            }

            TestLead = string.IsNullOrWhiteSpace(result.Code) ? "Test failed" : result.Code!;
            TestDetail = result.Message ?? string.Empty;
            TestHint = result.Hint;
            TestState = ConnectionTestState.Failed;
        }
    }

    private void ResetTest()
    {
        if (TestState is ConnectionTestState.Succeeded or ConnectionTestState.Failed)
        {
            TestState = ConnectionTestState.Idle;
        }
    }

    private void CancelTest()
    {
        if (_test is { } cts)
        {
            cts.Cancel();
            _test = null;
        }

        if (TestState == ConnectionTestState.Running)
        {
            TestState = ConnectionTestState.Idle;
        }
    }

    /// <summary>Forwards stage reports from the tester's thread to the UI thread.</summary>
    private sealed class DispatcherProgress(ConnectionFormViewModel owner, CancellationTokenSource cts) : IProgress<ConnectionTestStage>
    {
        public void Report(ConnectionTestStage value) => owner._dispatcher.Post(() =>
        {
            if (ReferenceEquals(owner._test, cts) && !cts.IsCancellationRequested)
            {
                owner.ReportStage(value);
            }
        });
    }
}
