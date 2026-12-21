using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Controls;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.App.ViewModels;

/// <summary>Tone of the auth banner: drives the lead colour and icon.</summary>
public enum BannerKind
{
    None,
    Warning,
    Info,
    Error,
}

/// <summary>
/// Token state for the status bar and the bottom auth banner, driven by the active
/// <see cref="ITokenSession.StatusChanged"/>, plus AWS SSO sign-in for a profile whose clusters could not be listed
/// (<see cref="RequestSignIn"/>). Never a dialog; never tears down tabs or results.
/// </summary>
public sealed partial class AuthStatusViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time;
    private readonly IUiDispatcher _dispatcher;
    private readonly ISsoSignIn _sso;
    private readonly ITextClipboard _clipboard;
    private volatile ITokenSession? _session;
    private ITimer? _ticker;
    private CancellationTokenSource? _action;
    private TokenState? _dismissed;
    private string? _pendingSignIn;
    private string? _signingInProfile;
    private int _signInGeneration;
    private bool _attaching;
    private bool _refreshAnnounced;
    private volatile bool _disposed;

    public AuthStatusViewModel(TimeProvider time, IUiDispatcher dispatcher, ISsoSignIn sso, SsoSignInPromptViewModel prompt, ITextClipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(sso);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(clipboard);
        _time = time;
        _dispatcher = dispatcher;
        _sso = sso;
        _clipboard = clipboard;
        Prompt = prompt;
    }

    /// <summary>Raised on the UI thread with the profile name after an SSO sign-in succeeds.</summary>
    public event EventHandler<string>? SignedIn;

    /// <summary>Raised on the UI thread after the user submits a password for a local PostgreSQL connection.</summary>
    public event EventHandler? PasswordProvided;

    /// <summary>Device code and verification URL while SSO sign-in runs.</summary>
    public SsoSignInPromptViewModel Prompt { get; }

    public ITokenSession? Session => _session;

    public ConnectionProfile? Connection => _session?.Connection;

    // Status bar ---------------------------------------------------------------------------------

    public bool HasConnection => Connection is not null;

    public bool IsLocalConnection => Connection?.IsLocalPostgres == true;

    public string ProfileText => IsLocalConnection
        ? $"{Connection!.Host}:{Connection.EffectivePort}"
        : Connection?.AwsProfile ?? "No profile";

    public string RegionText => IsLocalConnection
        ? Connection!.EffectiveDatabase
        : Connection?.Region ?? "No region";

    public string ClusterText => IsLocalConnection
        ? Connection!.Name
        : Connection?.ClusterId ?? "Not connected";

    public EnvironmentKind? Environment => Connection?.Environment;

    public string? RoleText => Connection is null ? null
        : IsLocalConnection ? "user " + Connection.DbUser
        : "role " + Connection.DbUser;

    /// <summary>The status bar's connection segment as one spoken line.</summary>
    public string StatusAutomationName
    {
        get
        {
            var env = Environment switch
            {
                EnvironmentKind.Prod => ", production",
                EnvironmentKind.Staging => ", staging",
                EnvironmentKind.Dev => ", development",
                _ => string.Empty,
            };
            return IsLocalConnection
                ? $"Local PostgreSQL {ProfileText}, database {RegionText}, {ClusterText}{env}" + (RoleText is { } localRole ? ", " + localRole : string.Empty)
                : $"Profile {ProfileText}, region {RegionText}, cluster {ClusterText}{env}" + (RoleText is { } role ? ", " + role : string.Empty);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToken), nameof(TokenTone), nameof(IsRefreshing), nameof(IsTokenBusy), nameof(IsBannerBusy), nameof(IsTokenWarning), nameof(IsTokenError), nameof(TokenAutomationName))]
    public partial TokenState State { get; private set; }

    [ObservableProperty]
    public partial DateTimeOffset? ExpiresAt { get; private set; }

    [ObservableProperty]
    public partial AuthException? LastError { get; private set; }

    /// <summary>Time left on the token, "m:ss".</summary>
    [ObservableProperty]
    public partial string Remaining { get; private set; } = string.Empty;

    /// <summary>"Token 12:41", "Refreshing", "Token expired", "SSO session expired"; empty with no token.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TokenAutomationName))]
    public partial string TokenText { get; private set; } = string.Empty;

    public bool HasToken => IsLocalConnection
        ? State == TokenState.PasswordRequired
        : State != TokenState.None || (IsSigningIn && HasConnection);

    public bool IsRefreshing => State == TokenState.Refreshing;

    public bool IsTokenBusy => State == TokenState.Refreshing || (IsSigningIn && HasConnection);

    public bool IsTokenWarning => !IsSigningIn && State == TokenState.Expiring;

    public bool IsTokenError => !IsSigningIn && State is TokenState.Expired or TokenState.SsoExpired or TokenState.PasswordRequired;

    /// <summary>Colour of the token segment: muted when valid, else the status colour, always with a word.</summary>
    public StatusDotKind TokenTone =>
        IsSigningIn && HasConnection
            ? StatusDotKind.Info
            : State switch
            {
                TokenState.Expiring => StatusDotKind.Warning,
                TokenState.Refreshing => StatusDotKind.Info,
                TokenState.Expired or TokenState.SsoExpired or TokenState.PasswordRequired => StatusDotKind.Error,
                TokenState.Valid => StatusDotKind.Connected,
                _ => StatusDotKind.Idle,
            };

    public string TokenAutomationName => HasToken ? "Token state: " + TokenText : "No token";

    /// <summary>
    /// The status bar's live region for credentials: set when the token state changes in a way worth hearing (expiring,
    /// expired, a refresh after a problem and its result, SSO expired, signing in, signed in, an action failing). The
    /// countdown never changes it, and a silent scheduled refresh of a healthy token says nothing.
    /// </summary>
    [ObservableProperty]
    public partial string Announcement { get; private set; } = string.Empty;

    // Banner -------------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBannerVisible), nameof(IsWarningBanner), nameof(IsInfoBanner), nameof(IsErrorBanner), nameof(IsBannerBusy))]
    public partial BannerKind Banner { get; private set; }

    public bool IsBannerVisible => Banner != BannerKind.None;

    public bool IsWarningBanner => Banner == BannerKind.Warning;

    public bool IsInfoBanner => Banner == BannerKind.Info;

    public bool IsErrorBanner => Banner == BannerKind.Error;

    public bool IsBannerBusy => IsInfoBanner && (IsRefreshing || IsSigningIn);

    [ObservableProperty]
    public partial string BannerLead { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string BannerDetail { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowRefreshNow { get; private set; }

    /// <summary>"Refresh now" while expiring, "Reconnect" once expired.</summary>
    [ObservableProperty]
    public partial string RefreshLabel { get; private set; } = "Refresh now";

    [ObservableProperty]
    public partial bool ShowDismiss { get; private set; }

    [ObservableProperty]
    public partial bool ShowSignIn { get; private set; }

    [ObservableProperty]
    public partial bool ShowPasswordPrompt { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitPasswordCommand))]
    public partial string PendingPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RevealPendingPasswordLabel))]
    public partial bool RevealPendingPassword { get; set; }

    public string RevealPendingPasswordLabel => RevealPendingPassword ? "Hide password" : "Show password";

    public bool CanSubmitPassword => ShowPasswordPrompt && !string.IsNullOrEmpty(PendingPassword);

    /// <summary>
    /// The profile "Sign in with AWS SSO" signs in: the active connection's once its SSO session expired, otherwise the
    /// profile from <see cref="RequestSignIn"/>.
    /// </summary>
    public string? SignInProfileName =>
        _signingInProfile
        ?? (State == TokenState.SsoExpired && Connection is { } c ? c.AwsProfile : _pendingSignIn ?? Connection?.AwsProfile);

    /// <summary>The CLI equivalent of "Sign in with AWS SSO".</summary>
    public string CliCommand => SignInProfileName is { } p && QuoteCliArg(p) is { } quoted
        ? $"aws sso login --profile {quoted}"
        : string.Empty;

    internal static string? QuoteCliArg(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                return null;
            }
        }

        if (value.Length == 0 || value[0] == '-')
        {
            return QuoteForShell(value);
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '@' or '/' or '-'))
            {
                return QuoteForShell(value);
            }
        }

        return value;
    }

    private static string QuoteForShell(string value) =>
        OperatingSystem.IsWindows()
            ? "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\""
            : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSignIn), nameof(HasToken), nameof(TokenTone), nameof(IsTokenBusy), nameof(IsBannerBusy), nameof(IsTokenWarning), nameof(IsTokenError), nameof(TokenAutomationName))]
    public partial bool IsSigningIn { get; private set; }

    public bool CanStartSignIn => ShowSignIn && !IsSigningIn;

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    /// <summary>Failure of the last banner action (refresh or sign-in), with its real code.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    public partial string? ActionError { get; private set; }

    public bool HasActionError => ActionError is not null;

    [ObservableProperty]
    public partial string CopyLabel { get; private set; } = "Copy";

    /// <summary>Follows <paramref name="session"/>; null clears the status bar and hides the banner.</summary>
    public void Attach(ITokenSession? session)
    {
        if (ReferenceEquals(session, _session))
        {
            return;
        }

        if (_session is not null)
        {
            _session.StatusChanged -= OnStatusChanged;
        }

        if (!IsSigningIn)
        {
            // A sign-in in progress is for a profile, not a connection: it carries on across the switch.
            CancelAction();
            Prompt.Hide();
            ActionError = null;
        }

        _dismissed = null;
        PendingPassword = string.Empty;
        RevealPendingPassword = false;
        _session = session;
        OnPropertyChanged(nameof(Session));
        OnPropertyChanged(nameof(Connection));
        OnPropertyChanged(nameof(HasConnection));
        OnPropertyChanged(nameof(IsLocalConnection));
        OnPropertyChanged(nameof(ProfileText));
        OnPropertyChanged(nameof(RegionText));
        OnPropertyChanged(nameof(ClusterText));
        OnPropertyChanged(nameof(Environment));
        OnPropertyChanged(nameof(RoleText));
        OnPropertyChanged(nameof(StatusAutomationName));
        OnPropertyChanged(nameof(HasToken));
        OnPropertyChanged(nameof(IsTokenBusy));
        OnPropertyChanged(nameof(TokenTone));
        OnPropertyChanged(nameof(TokenAutomationName));
        OnPropertyChanged(nameof(SignInProfileName));
        OnPropertyChanged(nameof(CliCommand));
        if (session is null)
        {
            Apply(new TokenStatus(TokenState.None, null, null));
            return;
        }

        session.StatusChanged += OnStatusChanged;
        _attaching = true;
        try
        {
            Apply(session.Status);
        }
        finally
        {
            _attaching = false;
        }
    }

    /// <summary>Applies a status on the UI thread.</summary>
    public void Apply(TokenStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var previous = State;
        if (status.State != State)
        {
            _dismissed = null;
        }

        State = status.State;
        ExpiresAt = status.ExpiresAt;
        LastError = status.LastError;
        if (status.State is not TokenState.SsoExpired && !IsSigningIn)
        {
            Prompt.Hide();
        }

        UpdateTicker();
        Refresh();
        if (_attaching)
        {
            // A different connection: its state is news, but not as a change from the last connection's.
            _refreshAnnounced = false;
            previous = TokenState.None;
        }

        if (status.State != previous)
        {
            AnnounceTransition(previous, status.State);
        }
    }

    /// <summary>Recomputes the countdown; called once per second while a token is live.</summary>
    public void Tick() => Refresh();

    /// <summary>
    /// "Refresh now" / "Reconnect": regenerates the token now. Does nothing while an SSO sign-in is in progress, which
    /// it would otherwise cancel (a Refresh token fix on a results tab can be clicked then).
    /// </summary>
    [RelayCommand]
    public Task RefreshNow() =>
        _session is { } session && !IsSigningIn ? RunActionAsync(async ct => await session.RefreshNowAsync(ct)) : Task.CompletedTask;

    /// <summary>
    /// Shows the SSO banner for <paramref name="profileName"/>, whose clusters could not be listed because its SSO
    /// session has expired. With <paramref name="start"/> (the user just picked that profile) the sign-in starts at
    /// once: the browser opens on the verification page, where the user approves it.
    /// </summary>
    public void RequestSignIn(string profileName, bool start)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        if (IsSigningIn)
        {
            return;
        }

        _pendingSignIn = profileName;
        ActionError = null;
        OnPropertyChanged(nameof(SignInProfileName));
        OnPropertyChanged(nameof(CliCommand));
        Refresh();
        if (Banner == BannerKind.Error)
        {
            Announce($"SSO session expired for profile {profileName}");
        }

        if (start)
        {
            _ = SignIn();
        }
    }

    /// <summary>Drops the banner from <see cref="RequestSignIn"/> once it no longer applies, unless sign-in is running.</summary>
    public void ClearSignInRequest()
    {
        if (_pendingSignIn is null || IsSigningIn)
        {
            return;
        }

        _pendingSignIn = null;
        ActionError = null;
        OnPropertyChanged(nameof(SignInProfileName));
        OnPropertyChanged(nameof(CliCommand));
        Refresh();
    }

    /// <summary>
    /// "Sign in with AWS SSO": runs the SDK flow for <see cref="SignInProfileName"/>, then generates a fresh token for
    /// the active connection if its SSO session had expired.
    /// </summary>
    [RelayCommand]
    public async Task SignIn()
    {
        if (SignInProfileName is not { } profile || IsSigningIn)
        {
            return;
        }

        var session = _session;
        var wasSsoExpired = session is not null
            && (State == TokenState.SsoExpired || session.Status.State == TokenState.SsoExpired);
        var signInGeneration = ++_signInGeneration;
        var succeeded = false;
        _signingInProfile = profile;
        IsSigningIn = true;
        Refresh();
        Announcement = "Signing in with AWS SSO. Complete sign-in in your browser";
        try
        {
            await RunActionAsync(async ct =>
            {
                try
                {
                    await _sso.SignInAsync(profile, ct);
                    var active = _session;
                    if (active is not null
                        && string.Equals(active.Connection.AwsProfile, profile, StringComparison.Ordinal)
                        && (active.Status.State == TokenState.SsoExpired || (ReferenceEquals(active, session) && wasSsoExpired)))
                    {
                        await active.RefreshNowAsync(ct);
                    }

                    succeeded = true;
                }
                finally
                {
                    Prompt.Hide();
                }
            });
        }
        finally
        {
            if (_signInGeneration == signInGeneration)
            {
                SetOnUi(() =>
                {
                    if (_disposed || _signInGeneration != signInGeneration)
                    {
                        return;
                    }

                    _signingInProfile = null;
                    IsSigningIn = false;
                    if (succeeded && _pendingSignIn == profile)
                    {
                        _pendingSignIn = null;
                        OnPropertyChanged(nameof(SignInProfileName));
                        OnPropertyChanged(nameof(CliCommand));
                    }

                    Refresh();
                    if (succeeded)
                    {
                        Announcement = $"Signed in with AWS SSO, profile {profile}";
                        SignedIn?.Invoke(this, profile);
                    }
                });
            }
        }
    }

    [RelayCommand]
    public void CancelSignIn()
    {
        _signInGeneration++;
        CancelAction();
        Prompt.Hide();
        _signingInProfile = null;
        IsSigningIn = false;
        Refresh();
        Announcement = "Sign-in cancelled";
    }

    [RelayCommand]
    public async Task CopyCliCommandAsync()
    {
        if (CliCommand.Length == 0)
        {
            return;
        }

        CopyLabel = await _clipboard.SetTextAsync(CliCommand) ? "Copied" : "Copy failed";
        _ = TransientText.RevertAfterAsync(_time, () =>
        {
            if (CopyLabel is "Copied" or "Copy failed")
            {
                CopyLabel = "Copy";
            }
        });
    }

    [RelayCommand]
    public void ToggleRevealPendingPassword() => RevealPendingPassword = !RevealPendingPassword;

    /// <summary>Stores the entered password in memory for the active local PostgreSQL session and triggers reconnect.</summary>
    [RelayCommand(CanExecute = nameof(CanSubmitPassword))]
    public void SubmitPassword()
    {
        if (_session is not ILocalPasswordSession local || string.IsNullOrEmpty(PendingPassword))
        {
            return;
        }

        var password = PendingPassword;
        PendingPassword = string.Empty;
        RevealPendingPassword = false;
        ActionError = null;
        local.ProvidePassword(password);
        Announcement = "Connecting with provided password";
        PasswordProvided?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Hides the banner until the token state changes.</summary>
    [RelayCommand]
    public void Dismiss()
    {
        _dismissed = State;
        Refresh();
    }

    public void Dispose()
    {
        _disposed = true;
        if (_session is not null)
        {
            _session.StatusChanged -= OnStatusChanged;
        }

        CancelAction();
        _ticker?.Dispose();
        _ticker = null;
    }

    private void OnStatusChanged(object? sender, TokenStatus status)
    {
        _dispatcher.Post(() =>
        {
            if (!_disposed && (ReferenceEquals(sender, _session) || sender is null))
            {
                Apply(status);
            }
        });
    }

    // A problem state is said again when it recurs (another connection in the same state, the same profile asking
    // again), even though the text is unchanged.
    private void Announce(string text)
    {
        Announcement = string.Empty;
        Announcement = text;
    }

    partial void OnActionErrorChanged(string? value)
    {
        if (value is not null)
        {
            Announcement = value;
        }
    }

    private void AnnounceTransition(TokenState previous, TokenState next)
    {
        switch (next)
        {
            // A scheduled refresh of a healthy token is silent; one that follows a problem (or Refresh now) is not.
            case TokenState.Refreshing when previous is TokenState.Expiring or TokenState.Expired or TokenState.SsoExpired:
                _refreshAnnounced = true;
                Announcement = "Refreshing credentials";
                return;
            case TokenState.Valid when _refreshAnnounced:
                Announcement = "Credentials refreshed";
                break;
            case TokenState.Expiring:
                Announce("Token expiring soon. Auto-refresh failed");
                break;
            case TokenState.Expired:
                Announce("Token expired. Stoat reconnects with a new token on the next run");
                break;
            case TokenState.SsoExpired:
                Announce("SSO session expired. Sign in with AWS SSO to continue");
                break;
            case TokenState.PasswordRequired:
                Announce("Password required for local PostgreSQL connection");
                break;
            default:
                break;
        }

        if (next != TokenState.Refreshing)
        {
            _refreshAnnounced = false;
        }
    }

    private void UpdateTicker()
    {
        var live = ExpiresAt is not null && State is TokenState.Valid or TokenState.Expiring;
        if (live && _ticker is null)
        {
            _ticker = _time.CreateTimer(_ => _dispatcher.Post(Tick), null, TickInterval, TickInterval);
        }
        else if (!live && _ticker is not null)
        {
            _ticker.Dispose();
            _ticker = null;
        }
    }

    private void Refresh()
    {
        Remaining = ExpiresAt is { } at ? Display.Countdown(at - _time.GetUtcNow()) : string.Empty;
        TokenText = IsSigningIn && HasConnection
            ? "Signing in"
            : IsLocalConnection
                ? State == TokenState.PasswordRequired ? "Password required" : string.Empty
                : State switch
                {
                    TokenState.Valid or TokenState.Expiring => Remaining.Length > 0 ? "Token " + Remaining : "Token",
                    TokenState.Refreshing => "Refreshing",
                    TokenState.Expired => "Token expired",
                    TokenState.SsoExpired => "SSO session expired",
                    _ => string.Empty,
                };

        if (IsSigningIn)
        {
            (Banner, BannerLead, BannerDetail) = (
                BannerKind.Info,
                "Signing in with AWS SSO",
                $"Complete sign-in in your browser for {SignInProfileName}.");
            ShowRefreshNow = false;
            RefreshLabel = "Refresh now";
            ShowDismiss = false;
            ShowSignIn = true;
            ShowPasswordPrompt = false;
        }
        else if (IsLocalConnection && State == TokenState.PasswordRequired)
        {
            (Banner, BannerLead, BannerDetail) = (
                BannerKind.Error,
                "Password required",
                LastError?.Message ?? $"Enter the password for user '{Connection?.DbUser}' on {Connection?.Host}:{Connection?.EffectivePort}.");
            if (_dismissed is { } d && d == State)
            {
                Banner = BannerKind.None;
            }

            ShowRefreshNow = false;
            RefreshLabel = "Refresh now";
            ShowDismiss = true;
            ShowSignIn = false;
            ShowPasswordPrompt = Banner != BannerKind.None;
        }
        else if (IsLocalConnection)
        {
            (Banner, BannerLead, BannerDetail) = (BannerKind.None, string.Empty, string.Empty);
            ShowRefreshNow = false;
            RefreshLabel = "Refresh now";
            ShowDismiss = false;
            ShowSignIn = false;
            ShowPasswordPrompt = false;
        }
        else
        {
            var profile = Connection?.AwsProfile ?? string.Empty;
            var code = LastError is { } e ? e.Code : null;
            (Banner, BannerLead, BannerDetail) = State switch
            {
                TokenState.Expiring => (BannerKind.Warning, $"Token expires in {Remaining}",
                    code is null ? "Auto-refresh failed. Refresh now to keep working." : $"Auto-refresh failed: {code}. Refresh now to keep working."),
                TokenState.Refreshing => (BannerKind.Info, "Refreshing credentials", $"generate-db-connect-auth-token · {profile}"),
                TokenState.SsoExpired => (BannerKind.Error, "SSO session expired", "New queries are paused. Open tabs and results are kept."),
                TokenState.Expired => (BannerKind.Info, "Disconnected",
                    "Token expired. Stoat reconnects with a new token on the next run." + (code is null ? string.Empty : $" Last refresh: {code}.")),
                _ => (BannerKind.None, string.Empty, string.Empty),
            };

            if (_dismissed is { } d && d == State)
            {
                Banner = BannerKind.None;
            }

            // A profile picked in the switcher whose SSO session has expired: the same banner, for that profile.
            var profileSignIn = State != TokenState.SsoExpired && _pendingSignIn is not null && Banner == BannerKind.None;
            if (profileSignIn)
            {
                (Banner, BannerLead, BannerDetail) = (BannerKind.Error, "SSO session expired",
                    $"Profile {_pendingSignIn}: sign in with AWS SSO to list its clusters.");
            }

            ShowRefreshNow = !profileSignIn && State is TokenState.Expiring or TokenState.Expired;
            RefreshLabel = State == TokenState.Expired ? "Reconnect" : "Refresh now";
            ShowDismiss = !profileSignIn && State == TokenState.Expiring;
            ShowSignIn = State == TokenState.SsoExpired || profileSignIn;
            ShowPasswordPrompt = false;
        }

        OnPropertyChanged(nameof(CanStartSignIn));
        OnPropertyChanged(nameof(CanSubmitPassword));
        SubmitPasswordCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SignInProfileName));
        OnPropertyChanged(nameof(CliCommand));
        OnPropertyChanged(nameof(IsBannerBusy));
        if (!ShowSignIn)
        {
            CopyLabel = "Copy";
        }
    }

    private async Task RunActionAsync(Func<CancellationToken, Task> action)
    {
        CancelAction();
        using var cts = new CancellationTokenSource();
        _action = cts;
        IsBusy = true;
        ActionError = null;
        try
        {
            await Task.Run(() => action(cts.Token), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled by the user or by switching connection.
        }
        catch (AuthException ex)
        {
            // The session reports the new state; keep the code visible next to the banner.
            SetOnUi(() => ActionError = Display.Failure(ex));
        }
#pragma warning disable CA1031 // Banner actions report any failure inline; a crash would lose tabs and results.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            SetOnUi(() => ActionError = Display.Failure(ex));
        }
        finally
        {
            SetOnUi(() =>
            {
                if (!_disposed && ReferenceEquals(_action, cts))
                {
                    _action = null;
                    IsBusy = false;
                }
            });
        }
    }

    private void SetOnUi(Action action) => _dispatcher.Post(action);

    private void CancelAction()
    {
        if (_action is { } cts)
        {
            _action = null;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The action already finished: its reset is queued on the UI thread but has not run yet.
            }
        }

        IsBusy = false;
    }
}
