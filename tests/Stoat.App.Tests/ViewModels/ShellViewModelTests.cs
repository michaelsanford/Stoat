using Stoat.App.Controls;
using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.App.Tests.ViewModels;

public sealed class ShellViewModelTests : IDisposable
{
    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    public ShellViewModelTests()
    {
        // Background work posts to the queue and runs on the test thread, as it would on the UI thread.
        _h = new TestHarness(_ui);
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task First_launch_with_no_saved_connections_shows_discovered_profiles()
    {
        var vm = _h.Main;
        Assert.False(vm.ShowZeroConfig);
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.True(vm.ShowZeroConfig);
        Assert.True(vm.Profiles.HasProfiles);
        Assert.Equal("No connection", vm.ContextTitle);
        Assert.Equal("Choose a profile", vm.ContextDetail);
    }

    [Fact]
    public async Task Saved_connections_are_listed_with_environment_and_cluster()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        _h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev, cluster: "devcluster"));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        Assert.False(vm.ShowZeroConfig);
        Assert.Equal(["orders-prod", "orders-dev"], vm.Connections.Items.Select(i => i.Name));
        Assert.Equal(EnvironmentKind.Prod, vm.Connections.Items[0].Environment);
        Assert.Equal("devcluster", vm.Connections.Items[1].ClusterId);
        Assert.All(vm.Connections.Items, i => Assert.Equal(StatusDotKind.Idle, i.Status));
    }

    [Fact]
    public async Task Selecting_a_connection_makes_it_active_and_starts_a_token_session()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        vm.Connections.Items[0].ActivateCommand.Execute(null);

        Assert.True(vm.Connections.Items[0].IsActive);
        Assert.Equal("orders-prod", vm.ContextTitle);
        Assert.Equal("acme-prod · us-east-1", vm.ContextDetail);
        Assert.Equal(EnvironmentKind.Prod, vm.ContextEnvironment);
        var session = Assert.Single(_h.Sessions.Created);
        Assert.Same(session, vm.Auth.Session);

        session.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(10), null));
        _ui.Drain();
        Assert.Equal(StatusDotKind.Connected, vm.Connections.Items[0].Status);
        session.Set(new TokenStatus(TokenState.SsoExpired, null, null));
        _ui.Drain();
        Assert.Equal(StatusDotKind.Error, vm.Connections.Items[0].Status);
        Assert.Equal(StatusDotKind.Error, vm.ContextDot);
    }

    [Fact]
    public async Task Switching_connection_disposes_the_previous_session()
    {
        _h.Store.Saved.Add(Sample.Connection("a", EnvironmentKind.Dev));
        _h.Store.Saved.Add(Sample.Connection("b", EnvironmentKind.Dev));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.Connections.Activate(vm.Connections.Items[0]);
        vm.Connections.Activate(vm.Connections.Items[1]);

        await WaitFor(() => _h.Sessions.Created[0].Disposed);
        Assert.False(_h.Sessions.Created[1].Disposed);
        Assert.Equal("b", vm.Auth.Connection?.Name);
    }

    [Fact]
    public async Task Choosing_an_unsaved_cluster_opens_the_form_seeded_with_it_and_saving_activates_it()
    {
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.Profiles.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await vm.Profiles.ClusterLoadTask;
        vm.Profiles.Activate(vm.Profiles.Rows.OfType<ClusterRow>().Single());

        var form = Assert.IsType<ConnectionFormViewModel>(vm.Dialog);
        Assert.Equal("acme-prod", form.SelectedProfile?.Name);
        Assert.Equal(Sample.OrdersProd.Id, form.SelectedClusterOption?.Cluster?.Id);
        Assert.Equal("orders-prod", form.Name);

        form.IsProd = true;
        form.Save();
        await vm.DialogTask;

        Assert.Null(vm.Dialog);
        var saved = Assert.Single(_h.Store.Saved);
        Assert.Equal(EnvironmentKind.Prod, saved.Environment);
        Assert.True(saved.ReadOnly);
        Assert.True(vm.Connections.Items.Single().IsActive);
        Assert.False(vm.ShowZeroConfig);
        Assert.Single(_h.Sessions.Created);
    }

    [Fact]
    public async Task Choosing_a_saved_cluster_activates_its_connection()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.Profiles.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await vm.Profiles.ClusterLoadTask;
        vm.Profiles.Activate(vm.Profiles.Rows.OfType<ClusterRow>().Single());

        Assert.Null(vm.Dialog);
        Assert.True(vm.Connections.Items[0].IsActive);
    }

    [Fact]
    public async Task Cancelling_the_form_saves_nothing()
    {
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.NewConnection();
        vm.Dialog!.Cancel();
        await vm.DialogTask;
        Assert.Null(vm.Dialog);
        Assert.Equal(0, _h.Store.SaveCount);
    }

    [Fact]
    public async Task Delete_needs_inline_confirmation()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var item = vm.Connections.Items[0];
        vm.Connections.Activate(item);

        item.RequestDeleteCommand.Execute(null);
        Assert.True(item.IsConfirmingDelete);
        Assert.Equal("Delete orders-prod?", item.DeletePrompt);
        item.CancelDeleteCommand.Execute(null);
        Assert.False(item.IsConfirmingDelete);
        Assert.Single(vm.Connections.Items);

        item.RequestDeleteCommand.Execute(null);
        await item.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.Empty(vm.Connections.Items);
        Assert.Empty(_h.Store.Saved);
        Assert.Null(vm.Connections.Active);
        Assert.Null(vm.Auth.Session);
        Assert.True(vm.ShowZeroConfig);
    }

    [Fact]
    public async Task Editing_the_active_connection_restarts_its_session_with_the_new_values()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        var item = vm.Connections.Items[0];
        vm.Connections.Activate(item);

        item.EditCommand.Execute(null);
        var form = Assert.IsType<ConnectionFormViewModel>(vm.Dialog);
        Assert.Equal("Edit connection", form.Title);
        form.Name = "orders-prod (read)";
        form.Save();
        await WaitFor(() => _h.Sessions.Created.Count == 2);

        Assert.Equal("orders-prod (read)", _h.Store.Saved.Single().Name);
        Assert.Equal("orders-prod (read)", vm.Auth.Connection?.Name);
        Assert.Equal("orders-prod (read)", vm.ContextTitle);
    }

    [Fact]
    public async Task Palette_is_not_requested_while_the_dialog_is_open()
    {
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.NewConnection();
        vm.OpenCommandPaletteCommand.Execute(null);
        Assert.False(vm.Palette.IsOpen);
    }

    [Fact]
    public async Task Shutdown_cancels_open_dialogs_retires_host_and_disposes_session()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev));
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.Connections.Items[0].ActivateCommand.Execute(null);
        var session = Assert.Single(_h.Sessions.Created);
        var executor = Assert.Single(_h.Executors.Created);

        vm.NewConnection();
        Assert.NotNull(vm.Dialog);

        await vm.ShutdownAsync();

        Assert.Null(vm.Dialog);
        Assert.Null(vm.Auth.Session);
        Assert.True(session.Disposed);
        Assert.True(executor.Disposed);

        // Also verify ShutdownAsync cleans up an open SettingsDialog.
        vm.OpenSettings();
        Assert.NotNull(vm.SettingsDialog);
        await vm.ShutdownAsync();
        Assert.Null(vm.SettingsDialog);
    }

    [Fact]
    public async Task Choosing_a_discovered_docker_container_opens_prefilled_form_or_activates_saved_connection()
    {
        var container = new DockerPostgresContainer("c1", "dev-pg", "postgres:16", "localhost", 5433, "appdb", "appuser", TrustAuth: false);
        _h.Docker.Result = new DockerDiscoveryResult(DockerDiscoveryStatus.Available, [container]);
        var vm = _h.Main;
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        await WaitFor(() => vm.Explorer.Rows.OfType<DiscoveredDockerRow>().Any());

        var discoveredRow = Assert.Single(vm.Explorer.Rows.OfType<DiscoveredDockerRow>());
        vm.Explorer.Activate(discoveredRow);

        var form = Assert.IsType<ConnectionFormViewModel>(vm.Dialog);
        Assert.True(form.IsLocalPostgres);
        Assert.Equal("dev-pg", form.Name);
        Assert.Equal("localhost", form.LocalHost);
        Assert.Equal("5433", form.LocalPortText);
        Assert.Equal("appdb", form.LocalDatabase);
        Assert.Equal("appuser", form.LocalUsername);

        form.Save();
        await WaitFor(() => vm.Connections.Active is not null);
        Assert.True(vm.IsContextLocal);
        Assert.Empty(vm.Explorer.Rows.OfType<DiscoveredDockerRow>());

        // Choosing the same container again activates the saved connection instead of opening the dialog.
        vm.Connections.Activate(null);
        vm.Profiles.Open();
        vm.Profiles.Activate(vm.Profiles.Rows.OfType<DockerContainerRow>().Single());
        Assert.Null(vm.Dialog);
        Assert.Equal("dev-pg", vm.Connections.Active?.Name);
        Assert.True(vm.IsContextLocal);
    }

    [Fact]
    public async Task Startup_discovery_seeds_in_memory_password_for_matching_saved_local_connection()
    {
        var saved = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "127.0.0.1", 5433, "orders", "orders", "orders-local");
        _h.Store.Saved.Add(saved);
        _h.Docker.Result = new DockerDiscoveryResult(
            DockerDiscoveryStatus.Available,
            [new DockerPostgresContainer("c1", "orders-pg", "postgres:16", "localhost", 5433, "orders", "orders", TrustAuth: false, Password: "docker-env-password")]);

        await _h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        _ui.Drain();

        Assert.Equal("docker-env-password", _h.LocalPasswords.GetPassword(saved.Id));

        // Existing session password must not be overwritten.
        _h.LocalPasswords.SetPassword(saved.Id, "user-override");
        await _h.Main.Profiles.ReloadDockerAsync();
        _ui.Drain();
        Assert.Equal("user-override", _h.LocalPasswords.GetPassword(saved.Id));
    }

    /// <summary>Runs queued UI work until <paramref name="condition"/> holds.</summary>
    private Task WaitFor(Func<bool> condition) => _ui.UntilAsync(condition);
}
