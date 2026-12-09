using Stoat.App.Controls;
using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Settings;

namespace Stoat.App.Tests.ViewModels;

/// <summary>Hiding profiles, the explorer trigger in zero-config, and AWS SSO sign-in started from the switcher.</summary>
public sealed class ProfileVisibilityAndSignInTests : IDisposable
{
    private static readonly AuthException SsoExpired = new(
        AuthFailureKind.SsoExpired,
        "SsoTokenExpired",
        "The SSO session for profile 'acme-prod' has expired. Sign in again with AWS SSO.");

    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    private ProfileSwitcherViewModel Profiles => _h.Get<ProfileSwitcherViewModel>();

    private SettingsService Settings => _h.Get<SettingsService>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProfileVisibilityAndSignInTests()
    {
        // Background work posts to the queue and runs on the test thread, as it would on the UI thread.
        _h = new TestHarness(_ui);
    }

    public void Dispose() => _h.Dispose();

    // Hiding ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Hiding_a_profile_leaves_it_out_and_saves_the_choice()
    {
        Profiles.SetHidden("batch", hidden: true);

        Assert.DoesNotContain("batch", Profiles.Rows.OfType<ProfileRow>().Select(r => r.Name));
        Assert.Equal("Profiles · 6 of 7 · 1 hidden", Profiles.Caption);
        Assert.Equal(1, Profiles.HiddenCount);
        Assert.Equal(["batch"], Settings.Current.HiddenProfiles);

        await Settings.WhenSavedAsync();
        var saved = await _h.Get<ISettingsStore>().LoadAsync(Ct);
        Assert.Equal(["batch"], saved.HiddenProfiles);
    }

    [Fact]
    public void Show_hidden_lists_them_muted_and_their_button_shows_them_again()
    {
        Assert.DoesNotContain(Profiles.Rows.OfType<ActionRow>(), a => a.Action == SwitcherAction.ToggleHidden);
        Profiles.SetHidden("batch", hidden: true);
        Profiles.SetHidden("sandbox", hidden: true);

        var toggle = Assert.Single(Profiles.Rows.OfType<ActionRow>(), a => a.Action == SwitcherAction.ToggleHidden);
        Assert.Equal("Show hidden profiles (2)", toggle.Label);
        Profiles.Activate(toggle);

        Assert.True(Profiles.ShowHidden);
        Assert.Equal("Profiles · 7 of 7", Profiles.Caption);
        var batch = Profiles.Rows.OfType<ProfileRow>().Single(r => r.Name == "batch");
        Assert.True(batch.IsHidden);
        Assert.Equal("Show batch in the profile list", batch.HideActionName);
        Assert.EndsWith(", hidden", batch.AutomationName, StringComparison.Ordinal);
        Assert.Equal("Leave out hidden profiles", Profiles.Rows.OfType<ActionRow>().Single(a => a.Action == SwitcherAction.ToggleHidden).Label);

        Profiles.ToggleProfileHiddenCommand.Execute(batch);
        Profiles.ToggleProfileHiddenCommand.Execute(Profiles.Rows.OfType<ProfileRow>().Single(r => r.Name == "sandbox"));

        Assert.Null(Settings.Current.HiddenProfiles);
        Assert.Equal(0, Profiles.HiddenCount);
        Assert.All(Profiles.Rows.OfType<ProfileRow>(), r => Assert.False(r.IsHidden));
        Assert.DoesNotContain(Profiles.Rows.OfType<ActionRow>(), a => a.Action == SwitcherAction.ToggleHidden);
    }

    [Fact]
    public void Saved_hidden_profiles_apply_when_settings_load()
    {
        var vm = Profiles;
        Settings.Initialize(new UserSettings(null, ["acme-prod", "acme-staging", "not-in-the-files"]));

        Assert.Equal(["ci-deployer", "gha-oidc", "batch", "sandbox", "scratch"], vm.Rows.OfType<ProfileRow>().Select(r => r.Name));
        Assert.Equal(2, vm.HiddenCount);
    }

    [Fact]
    public async Task Hiding_the_expanded_profile_collapses_it()
    {
        var vm = Profiles;
        vm.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await vm.ClusterLoadTask;
        Assert.NotNull(vm.SelectedCluster);

        vm.SetHidden("acme-prod", hidden: true);

        Assert.Null(vm.SelectedCluster);
        Assert.Empty(vm.Rows.OfType<ClusterRow>());
    }

    [Fact]
    public void Hiding_every_profile_says_so()
    {
        foreach (var p in _h.Aws.Current.Profiles)
        {
            Profiles.SetHidden(p.Name, hidden: true);
        }

        Assert.Contains(Profiles.Rows.OfType<MessageRow>(), m => m.Text == "Every profile is hidden");
    }

    // Zero-config trigger --------------------------------------------------------------------------

    [Fact]
    public async Task With_no_saved_connections_the_trigger_moves_to_the_inline_list_instead_of_a_popover()
    {
        var vm = _h.Main;
        await vm.InitializeAsync(Ct);
        var focusRequests = 0;
        vm.FocusProfilesRequested += (_, _) => focusRequests++;

        vm.ToggleSwitcherCommand.Execute(null);

        Assert.True(vm.ShowZeroConfig);
        Assert.False(vm.IsSwitcherPopupOpen);
        Assert.Equal(1, focusRequests);
    }

    [Fact]
    public async Task With_saved_connections_the_trigger_opens_the_popover()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        var vm = _h.Main;
        await vm.InitializeAsync(Ct);

        vm.ToggleSwitcherCommand.Execute(null);
        Assert.True(vm.IsSwitcherPopupOpen);

        vm.ToggleSwitcherCommand.Execute(null);
        Assert.False(vm.IsSwitcherPopupOpen);
    }

    // SSO sign-in from the switcher ----------------------------------------------------------------

    [Fact]
    public async Task An_expired_sso_session_asks_for_sign_in_once_and_a_retry_never_asks_again()
    {
        _h.Catalog.Failures["acme-prod/us-east-1"] = SsoExpired;
        var vm = Profiles;
        var requests = new List<SignInRequest>();
        vm.SignInNeeded += (_, r) => requests.Add(r);

        vm.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await vm.ClusterLoadTask;

        Assert.Equal([new SignInRequest("acme-prod", true)], requests);
        Assert.Equal("acme-prod", vm.SignInProfile);
        var message = Assert.Single(vm.Rows.OfType<MessageRow>());
        Assert.True(message.IsError);
        Assert.Equal("AWS SSO session expired. Sign in from the bar at the bottom of the window.", message.Text);

        vm.RetryClusters();
        await vm.ClusterLoadTask;
        Assert.Equal(new SignInRequest("acme-prod", false), requests[^1]);
    }

    [Fact]
    public async Task Picking_a_signed_out_profile_signs_in_then_lists_its_clusters()
    {
        _h.Catalog.Failures["acme-prod/us-east-1"] = SsoExpired;
        var main = _h.Main;
        await main.InitializeAsync(Ct);

        main.Profiles.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await main.Profiles.ClusterLoadTask;

        // The prompt shows once the sign-in has started on the thread pool and reported back.
        await WaitUntil(() => _h.Sso.Profiles.Count == 1 && main.Auth.Prompt.IsVisible);

        // Started by itself: calm info banner with device code and browser opened, no red error banner or competing button.
        Assert.Equal(["acme-prod"], _h.Sso.Profiles);
        Assert.True(main.Auth.IsSigningIn);
        Assert.False(main.Auth.CanStartSignIn);
        Assert.True(main.Auth.IsInfoBanner);
        Assert.True(main.Auth.IsBannerBusy);
        Assert.Equal("Signing in with AWS SSO", main.Auth.BannerLead);
        Assert.Equal("Complete sign-in in your browser for acme-prod.", main.Auth.BannerDetail);
        Assert.Equal("aws sso login --profile acme-prod", main.Auth.CliCommand);
        Assert.True(main.Auth.Prompt.IsVisible);
        Assert.Single(_h.Browser.Opened);
        var switcherMessage = Assert.Single(main.Profiles.Rows.OfType<MessageRow>());
        Assert.Equal(SwitcherMessageKind.Loading, switcherMessage.Kind);
        Assert.Equal("Signing in with AWS SSO…", switcherMessage.Text);

        _h.Catalog.Failures.Clear();
        _h.Sso.Completion.SetResult();
        await WaitUntil(() => !main.Auth.IsSigningIn);
        await WaitUntil(() => main.Profiles.SelectedCluster is not null && main.Profiles.SignInProfile is null);

        Assert.Equal(Sample.OrdersProd, main.Profiles.SelectedCluster!.Cluster);
        Assert.Null(main.Profiles.SignInProfile);
        Assert.False(main.Auth.IsBannerVisible);
        Assert.False(main.Auth.Prompt.IsVisible);
    }

    [Fact]
    public async Task Cancelled_sign_in_keeps_the_button_and_moving_on_clears_the_banner()
    {
        _h.Catalog.Failures["acme-prod/us-east-1"] = SsoExpired;
        var main = _h.Main;
        await main.InitializeAsync(Ct);
        main.Profiles.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await main.Profiles.ClusterLoadTask;

        // Wait for the sign-in itself (it starts on the thread pool), not just the flag set before it.
        await WaitUntil(() => main.Auth.Prompt.IsVisible);

        main.Auth.CancelSignIn();
        await WaitUntil(() => !main.Auth.IsBusy);

        Assert.True(main.Auth.IsBannerVisible);
        Assert.True(main.Auth.IsErrorBanner);
        Assert.Equal("SSO session expired", main.Auth.BannerLead);
        Assert.True(main.Auth.ShowSignIn);
        Assert.True(main.Auth.CanStartSignIn);
        var switcherError = Assert.Single(main.Profiles.Rows.OfType<MessageRow>());
        Assert.True(switcherError.IsError);
        Assert.Equal("AWS SSO session expired. Sign in from the bar at the bottom of the window.", switcherError.Text);
        Assert.Single(_h.Sso.Profiles);

        main.Profiles.SelectProfile(_h.Aws.Current.Find("acme-staging")!);
        await main.Profiles.ClusterLoadTask;

        Assert.False(main.Auth.IsBannerVisible);
        Assert.Single(_h.Sso.Profiles);
    }

    [Fact]
    public async Task Choosing_a_connection_whose_sso_session_expired_signs_in()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        // Expired from the start: the automatic sign-in can begin before this thread runs again.
        _h.Sessions.Configure = s =>
        {
            s.TokenFailure = SsoExpired;
            s.Set(new TokenStatus(TokenState.SsoExpired, null, SsoExpired));
        };
        var main = _h.Main;
        await main.InitializeAsync(Ct);

        main.Connections.Items[0].ActivateCommand.Execute(null);
        await WaitUntil(() => _h.Sso.Profiles.Count == 1);

        Assert.Equal(["acme-prod"], _h.Sso.Profiles);
        Assert.Equal(StatusDotKind.Info, main.Connections.Items[0].Status);
        _h.Sso.Completion.SetResult();
        await WaitUntil(() => !main.Auth.IsSigningIn);
        await WaitUntil(() => _h.Sessions.Last!.RefreshCount == 1);
    }

    [Fact]
    public async Task Choosing_a_connection_with_auto_sign_in_disabled_does_not_start_sign_in()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod) with { AutoSsoSignIn = false });
        _h.Sessions.Configure = s =>
        {
            s.TokenFailure = SsoExpired;
            s.Set(new TokenStatus(TokenState.SsoExpired, null, SsoExpired));
        };
        var main = _h.Main;
        await main.InitializeAsync(Ct);

        main.Connections.Items[0].ActivateCommand.Execute(null);
        await WaitUntil(() => _h.Sessions.Last?.GetTokenCount >= 1);

        Assert.Empty(_h.Sso.Profiles);
        Assert.False(main.Auth.IsSigningIn);
        Assert.True(main.Auth.IsErrorBanner);
        Assert.Equal("SSO session expired", main.Auth.BannerLead);
        Assert.True(main.Auth.CanStartSignIn);
    }

    [Fact]
    public async Task Explorer_shows_signing_in_while_auto_sign_in_runs_and_error_if_cancelled()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        _h.Sessions.Configure = s =>
        {
            s.TokenFailure = SsoExpired;
            s.Set(new TokenStatus(TokenState.SsoExpired, null, SsoExpired));
        };
        _h.Introspectors.Failures["schemas"] = SsoExpired;
        var main = _h.Main;
        await main.InitializeAsync(Ct);

        main.Connections.Items[0].ActivateCommand.Execute(null);
        await WaitUntil(() => main.Auth.Prompt.IsVisible);

        Assert.Empty(main.Explorer.Rows.OfType<ExplorerErrorRow>());
        var message = Assert.Single(main.Explorer.Rows.OfType<ExplorerMessageRow>());
        Assert.True(message.IsLoading);
        Assert.Equal("Signing in with AWS SSO…", message.Text);
        Assert.Equal(StatusDotKind.Info, main.Connections.Items[0].Status);

        main.Auth.CancelSignIn();
        await WaitUntil(() => !main.Auth.IsBusy);

        Assert.Equal(StatusDotKind.Error, main.Connections.Items[0].Status);
        var error = Assert.Single(main.Explorer.Rows.OfType<ExplorerErrorRow>());
        Assert.Equal("SsoTokenExpired", error.Code);

        _h.Introspectors.Failures.Clear();
        _h.Sso.Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = main.Auth.SignIn();
        await WaitUntil(() => main.Auth.IsSigningIn);
        Assert.Empty(main.Explorer.Rows.OfType<ExplorerErrorRow>());

        _h.Sso.Completion.SetResult();
        await WaitUntil(() => !main.Auth.IsSigningIn && main.Explorer.Rows.OfType<SchemaRow>().Any());
    }

    /// <summary>Runs queued UI work until <paramref name="condition"/> holds.</summary>
    private Task WaitUntil(Func<bool> condition) => _ui.UntilAsync(condition);
}
