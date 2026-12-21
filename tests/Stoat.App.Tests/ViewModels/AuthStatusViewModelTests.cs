using Stoat.App.Controls;
using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.App.Tests.ViewModels;

public sealed class AuthStatusViewModelTests : IDisposable
{
    private readonly TestHarness _h = new(new InlineDispatcher());
    private readonly FakeTokenSession _session = new(Sample.Connection("orders-prod", EnvironmentKind.Prod));

    public void Dispose() => _h.Dispose();

    private AuthStatusViewModel Attach()
    {
        var vm = _h.Get<AuthStatusViewModel>();
        vm.Attach(_session);
        return vm;
    }

    [Fact]
    public void No_session_shows_no_token_and_no_banner()
    {
        var vm = _h.Get<AuthStatusViewModel>();
        Assert.False(vm.HasToken);
        Assert.Equal(string.Empty, vm.TokenText);
        Assert.False(vm.IsBannerVisible);
        Assert.Equal("No profile", vm.ProfileText);
        Assert.Equal("Not connected", vm.ClusterText);
    }

    [Fact]
    public void Status_bar_shows_profile_region_cluster_and_environment()
    {
        var vm = Attach();
        Assert.Equal("acme-prod", vm.ProfileText);
        Assert.Equal("us-east-1", vm.RegionText);
        Assert.Equal(Sample.OrdersProd.Id, vm.ClusterText);
        Assert.Equal(EnvironmentKind.Prod, vm.Environment);
        Assert.Equal("role admin", vm.RoleText);
    }

    [Fact]
    public void Local_postgres_status_bar_and_inline_password_prompt_work()
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5433, "appdb", "appuser", "local-app");
        var localSession = new FakeLocalPasswordSession(local, _h.LocalPasswords);
        var vm = _h.Get<AuthStatusViewModel>();
        vm.Attach(localSession);

        Assert.True(vm.IsLocalConnection);
        Assert.Equal("localhost:5433", vm.ProfileText);
        Assert.Equal("appdb", vm.RegionText);
        Assert.Equal("local-app", vm.ClusterText);
        Assert.Equal("user appuser", vm.RoleText);
        Assert.False(vm.HasToken);
        Assert.False(vm.IsBannerVisible);

        localSession.ReportPasswordRequired(new AuthException(AuthFailureKind.PasswordRequired, "28P01", "Password authentication failed."));
        Assert.True(vm.HasToken);
        Assert.Equal("Password required", vm.TokenText);
        Assert.True(vm.IsBannerVisible);
        Assert.True(vm.ShowPasswordPrompt);
        Assert.Equal(BannerKind.Error, vm.Banner);

        var providedCount = 0;
        vm.PasswordProvided += (_, _) => providedCount++;
        vm.PendingPassword = "dev-password";
        Assert.True(vm.SubmitPasswordCommand.CanExecute(null));
        vm.SubmitPassword();

        Assert.Equal(1, providedCount);
        Assert.Equal("dev-password", localSession.ProvidedPassword);
        Assert.Equal("dev-password", _h.LocalPasswords.GetPassword(local.Id));
        Assert.Equal(string.Empty, vm.PendingPassword);
        Assert.False(vm.ShowPasswordPrompt);
        Assert.False(vm.IsBannerVisible);
    }

    [Fact]
    public void Valid_token_counts_down_once_per_second_and_hides_the_banner()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(12).AddSeconds(41), null));

        Assert.Equal("Token 12:41", vm.TokenText);
        Assert.Equal(StatusDotKind.Connected, vm.TokenTone);
        Assert.False(vm.IsBannerVisible);
        Assert.Equal(1, _h.Time.TimersCreated);

        _h.Time.Advance(TimeSpan.FromSeconds(1));
        vm.Tick();
        Assert.Equal("Token 12:40", vm.TokenText);

        _h.Time.Advance(TimeSpan.FromMinutes(12));
        vm.Tick();
        Assert.Equal("Token 0:40", vm.TokenText);
    }

    [Fact]
    public void Expiring_shows_a_warning_banner_with_a_live_countdown_and_refresh_now()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(2).AddSeconds(41), new AuthException(AuthFailureKind.SsoExpired, "UnauthorizedException", "x")));

        Assert.Equal(BannerKind.Warning, vm.Banner);
        Assert.Equal("Token expires in 2:41", vm.BannerLead);
        Assert.Contains("UnauthorizedException", vm.BannerDetail, StringComparison.Ordinal);
        Assert.True(vm.ShowRefreshNow);
        Assert.Equal("Refresh now", vm.RefreshLabel);
        Assert.False(vm.ShowSignIn);
        Assert.Equal("Token 2:41", vm.TokenText);
        Assert.True(vm.IsTokenWarning);

        _h.Time.Advance(TimeSpan.FromSeconds(2));
        vm.Tick();
        Assert.Equal("Token expires in 2:39", vm.BannerLead);
    }

    [Fact]
    public void Refreshing_shows_an_info_banner_with_a_spinner()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.Refreshing, null, null));
        Assert.Equal(BannerKind.Info, vm.Banner);
        Assert.Equal("Refreshing credentials", vm.BannerLead);
        Assert.Equal("generate-db-connect-auth-token · acme-prod", vm.BannerDetail);
        Assert.True(vm.IsRefreshing);
        Assert.Equal("Refreshing", vm.TokenText);
        Assert.False(vm.ShowRefreshNow);
    }

    [Fact]
    public void Sso_expired_offers_sign_in_and_the_cli_command()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        Assert.Equal(BannerKind.Error, vm.Banner);
        Assert.Equal("SSO session expired", vm.BannerLead);
        Assert.Equal("New queries are paused. Open tabs and results are kept.", vm.BannerDetail);
        Assert.True(vm.ShowSignIn);
        Assert.True(vm.CanStartSignIn);
        Assert.Equal("aws sso login --profile acme-prod", vm.CliCommand);
        Assert.Equal("SSO session expired", vm.TokenText);
        Assert.True(vm.IsTokenError);
    }

    [Fact]
    public void Expired_is_calm_and_offers_reconnect()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.Expired, Sample.Now.AddSeconds(-5), null));
        Assert.Equal(BannerKind.Info, vm.Banner);
        Assert.Equal("Disconnected", vm.BannerLead);
        Assert.Contains("reconnects with a new token on the next run", vm.BannerDetail, StringComparison.Ordinal);
        Assert.True(vm.ShowRefreshNow);
        Assert.Equal("Reconnect", vm.RefreshLabel);
        Assert.Equal("Token expired", vm.TokenText);
        Assert.Equal(0, _h.Time.TimersCreated);
    }

    [Theory]
    [InlineData(TokenState.None, false)]
    [InlineData(TokenState.Valid, false)]
    [InlineData(TokenState.Refreshing, true)]
    [InlineData(TokenState.Expiring, true)]
    [InlineData(TokenState.Expired, true)]
    [InlineData(TokenState.SsoExpired, true)]
    public void Banner_shows_only_when_refresh_could_not_keep_up(TokenState state, bool visible)
    {
        var vm = Attach();
        _session.Set(new TokenStatus(state, Sample.Now.AddMinutes(1), null));
        Assert.Equal(visible, vm.IsBannerVisible);
    }

    [Fact]
    public async Task Status_changes_raised_off_the_ui_thread_are_applied()
    {
        var vm = Attach();
        await Task.Run(() => _session.Set(new TokenStatus(TokenState.Refreshing, null, null)), TestContext.Current.CancellationToken);
        Assert.Equal(TokenState.Refreshing, vm.State);
    }

    [Fact]
    public async Task Refresh_now_regenerates_through_the_session()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(1), null));
        await vm.RefreshNow();
        Assert.Equal(1, _session.RefreshCount);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Refresh_failure_shows_the_code_next_to_the_banner()
    {
        var vm = Attach();
        _session.RefreshFailure = new AuthException(AuthFailureKind.AccessDenied, "AccessDeniedException", "not authorized to perform dsql:DbConnectAdmin");
        await vm.RefreshNow();
        Assert.Equal("AccessDeniedException: not authorized to perform dsql:DbConnectAdmin", vm.ActionError);
    }

    [Fact]
    public void Dismiss_hides_the_banner_until_the_state_changes()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(1), null));
        vm.Dismiss();
        Assert.False(vm.IsBannerVisible);
        vm.Tick();
        Assert.False(vm.IsBannerVisible);

        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        Assert.True(vm.IsBannerVisible);
    }

    [Fact]
    public async Task Sign_in_shows_the_device_code_inline_opens_the_browser_and_hides_after()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));

        var signIn = vm.SignIn();
        await WaitFor(() => vm.Prompt.IsVisible);

        Assert.True(vm.IsSigningIn);
        Assert.False(vm.CanStartSignIn);
        Assert.Equal(BannerKind.Info, vm.Banner);
        Assert.True(vm.IsBannerBusy);
        Assert.Equal("Signing in with AWS SSO", vm.BannerLead);
        Assert.Equal("Complete sign-in in your browser for acme-prod.", vm.BannerDetail);
        Assert.True(vm.IsTokenBusy);
        Assert.Equal("Signing in", vm.TokenText);
        Assert.Equal(StatusDotKind.Info, vm.TokenTone);
        Assert.Equal("WDJB-MJHT", vm.Prompt.UserCode);
        Assert.Equal("https://device.sso.us-east-1.amazonaws.com/", vm.Prompt.VerificationUri);
        await WaitFor(() => _h.Browser.Opened.Count == 1);
        Assert.Equal("https://device.sso.us-east-1.amazonaws.com/?user_code=WDJB-MJHT", _h.Browser.Opened[0].AbsoluteUri);
        Assert.Equal(["acme-prod"], _h.Sso.Profiles);

        _h.Sso.Completion.SetResult();
        await signIn;

        Assert.False(vm.Prompt.IsVisible);
        Assert.Null(vm.Prompt.UserCode);
        Assert.False(vm.IsSigningIn);
        Assert.False(vm.IsTokenBusy);
        Assert.False(vm.IsBannerBusy);
        Assert.Equal(1, _session.RefreshCount);
    }

    [Fact]
    public async Task Cancelling_sign_in_hides_the_prompt()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        var signIn = vm.SignIn();
        await WaitFor(() => vm.Prompt.IsVisible);

        vm.CancelSignIn();
        await signIn;

        Assert.False(vm.Prompt.IsVisible);
        Assert.False(vm.IsSigningIn);
        Assert.Equal(BannerKind.Error, vm.Banner);
        Assert.Equal("SSO session expired", vm.BannerLead);
        Assert.True(vm.CanStartSignIn);
        Assert.Equal("SSO session expired", vm.TokenText);
        Assert.Equal(0, _session.RefreshCount);
    }

    [Fact]
    public async Task Sign_in_refreshes_session_even_when_status_changed_has_not_reached_ui_yet()
    {
        var ui = new QueueDispatcher();
        using var h = new TestHarness(ui);
        var session = new FakeTokenSession(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        var vm = h.Get<AuthStatusViewModel>();
        vm.Attach(session);

        // Simulate TokenSession entering SsoExpired on a background thread before StatusChanged runs on the UI thread.
        session.Set(new TokenStatus(TokenState.SsoExpired, null, new AuthException(AuthFailureKind.SsoExpired, "SsoTokenExpired", "Expired")));
        Assert.Equal(TokenState.None, vm.State);

        var signIn = vm.SignIn();
        await ui.UntilAsync(() => h.Sso.Profiles.Count == 1);
        h.Sso.Completion.SetResult();
        await ui.UntilAsync(() => !vm.IsSigningIn);
        await signIn;

        Assert.Equal(1, session.RefreshCount);
    }

    [Fact]
    public void Prompt_flags_a_browser_that_would_not_open()
    {
        _h.Browser.Result = false;
        var prompt = _h.Get<SsoSignInPromptViewModel>();
        prompt.Show(new SsoVerification("p", null, "https://example.awsapps.com/start", null));
        Assert.True(prompt.IsVisible);
        Assert.False(prompt.HasUserCode);
        Assert.True(prompt.BrowserFailed);
        prompt.Hide();
        Assert.False(prompt.IsVisible);
    }

    [Fact]
    public async Task Copy_puts_the_cli_command_on_the_clipboard()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        await vm.CopyCliCommandAsync();
        Assert.Equal("aws sso login --profile acme-prod", _h.Clipboard.Text);
        Assert.Equal("Copied", vm.CopyLabel);

        _h.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("Copy", vm.CopyLabel);
    }

    [Fact]
    public void Detaching_stops_following_the_old_session()
    {
        var vm = Attach();
        vm.Attach(null);
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        Assert.False(vm.IsBannerVisible);
        Assert.False(vm.HasConnection);
    }

    [Fact]
    public void Announcements_change_once_per_token_state_and_never_with_the_countdown()
    {
        var vm = Attach();
        var heard = Record(vm);

        // A healthy token, and a silent scheduled refresh of it: nothing to hear.
        _session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(15), null));
        _session.Set(new TokenStatus(TokenState.Refreshing, Sample.Now.AddMinutes(15), null));
        _session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(30), null));
        Assert.Empty(heard);

        _session.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(2), null));
        for (var i = 0; i < 30; i++)
        {
            _h.Time.Advance(TimeSpan.FromSeconds(1));
            vm.Tick();
        }

        _session.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(2), null));
        Assert.Equal(["Token expiring soon. Auto-refresh failed"], heard);
        Assert.Equal("Token expires in 1:30", vm.BannerLead);

        _session.Set(new TokenStatus(TokenState.Refreshing, Sample.Now.AddMinutes(2), null));
        _session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(15), null));
        _session.Set(new TokenStatus(TokenState.Expired, Sample.Now, null));
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        Assert.Equal(
            [
                "Token expiring soon. Auto-refresh failed",
                "Refreshing credentials",
                "Credentials refreshed",
                "Token expired. Stoat reconnects with a new token on the next run",
                "SSO session expired. Sign in with AWS SSO to continue",
            ],
            heard);
    }

    [Fact]
    public async Task Sign_in_is_announced_when_it_starts_and_when_it_succeeds()
    {
        var vm = Attach();
        _session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        var heard = Record(vm);

        var signIn = vm.SignIn();
        await WaitFor(() => vm.Prompt.IsVisible);
        Assert.Equal(["Signing in with AWS SSO. Complete sign-in in your browser"], heard);

        _h.Sso.Completion.SetResult();
        await signIn;
        await WaitFor(() => !vm.IsSigningIn);
        Assert.Equal("Signed in with AWS SSO, profile acme-prod", vm.Announcement);
    }

    [Fact]
    public void Attaching_a_healthy_connection_says_nothing_and_a_signed_out_one_says_so()
    {
        var vm = _h.Get<AuthStatusViewModel>();
        var heard = Record(vm);
        _session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(15), null));
        vm.Attach(_session);
        Assert.Empty(heard);

        var other = new FakeTokenSession(Sample.Connection("orders-dev", EnvironmentKind.Dev));
        other.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        vm.Attach(other);
        Assert.Equal(["SSO session expired. Sign in with AWS SSO to continue"], heard);
    }

    private static List<string> Record(AuthStatusViewModel vm)
    {
        var heard = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            // Empty only clears the region so the next text is said again; nothing is spoken.
            if (e.PropertyName == nameof(AuthStatusViewModel.Announcement) && vm.Announcement.Length > 0)
            {
                heard.Add(vm.Announcement);
            }
        };
        return heard;
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59.2, "1:00")]
    [InlineData(761, "12:41")]
    [InlineData(3600, "1:00:00")]
    [InlineData(-3, "0:00")]
    public void Countdown_is_minutes_and_seconds(double seconds, string expected) =>
        Assert.Equal(expected, Display.Countdown(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void CliCommand_quotes_unsafe_profile_names_and_rejects_control_characters()
    {
        Assert.Equal("acme-prod", AuthStatusViewModel.QuoteCliArg("acme-prod"));
        Assert.Null(AuthStatusViewModel.QuoteCliArg("bad\nline"));

        var vm = _h.Get<AuthStatusViewModel>();
        vm.RequestSignIn("prod profile;rm", start: false);
        Assert.StartsWith("aws sso login --profile ", vm.CliCommand, StringComparison.Ordinal);
        Assert.NotEqual("aws sso login --profile prod profile;rm", vm.CliCommand);

        vm.RequestSignIn("bad\r\nid", start: false);
        Assert.Equal(string.Empty, vm.CliCommand);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }
}
