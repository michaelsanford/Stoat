using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Aws;

namespace Stoat.App.Tests.ViewModels;

public sealed class ProfileSwitcherViewModelTests : IDisposable
{
    private readonly TestHarness _h = new(new InlineDispatcher());

    private ProfileSwitcherViewModel Vm => _h.Get<ProfileSwitcherViewModel>();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Lists_every_profile_with_its_auth_badge()
    {
        var rows = Vm.Rows.OfType<ProfileRow>().ToDictionary(r => r.Name);
        Assert.Equal(7, rows.Count);
        Assert.Equal("SSO", rows["acme-prod"].Badge);
        Assert.Equal("ROLE", rows["ci-deployer"].Badge);
        Assert.Equal("ROLE", rows["gha-oidc"].Badge);
        Assert.Equal("PROC", rows["batch"].Badge);
        Assert.Equal("KEYS", rows["sandbox"].Badge);
        Assert.True(rows["sandbox"].IsKeys);
        Assert.Equal(Display.KeysNudge, rows["sandbox"].BadgeToolTip);
        Assert.False(rows["acme-prod"].IsKeys);
        Assert.Equal("111122223333", rows["acme-prod"].AccountId);
        Assert.Equal("no region", rows["scratch"].RegionText);
        Assert.Equal("Profiles · 7 of 7", Vm.Caption);
    }

    [Theory]
    [InlineData("acme", new[] { "acme-prod", "acme-staging" })]
    [InlineData("CA-CENTRAL", new[] { "acme-staging", "ci-deployer" })]
    [InlineData("keys", new[] { "sandbox" })]
    [InlineData("role", new[] { "ci-deployer", "gha-oidc" })]
    [InlineData("proc", new[] { "batch" })]
    public void Filter_matches_name_region_and_auth_type(string filter, string[] expected)
    {
        Vm.FilterText = filter;
        Assert.Equal(expected, Vm.Rows.OfType<ProfileRow>().Select(r => r.Name));
        Assert.Equal($"Profiles · {expected.Length} of 7", Vm.Caption);
    }

    [Fact]
    public void Reload_action_is_always_available_even_with_no_match()
    {
        Vm.FilterText = "zzz";
        Assert.Empty(Vm.Rows.OfType<ProfileRow>());
        Assert.Contains(Vm.Rows.OfType<MessageRow>(), m => m.Kind == SwitcherMessageKind.NoMatch && m.Text.Contains("zzz", StringComparison.Ordinal));
        Assert.Contains(Vm.Rows.OfType<ActionRow>(), a => a.Action == SwitcherAction.Reload && a.Label == "Re-read ~/.aws files");
        Assert.Contains(Vm.Rows.OfType<ActionRow>(), a => a.Action == SwitcherAction.NewConnection);
    }

    [Fact]
    public async Task Changes_from_the_config_source_update_the_list_live()
    {
        var vm = Vm;
        var updated = Sample.Snapshot(Sample.Profile("new-one", AuthKind.Sso, "eu-west-2"), Sample.Profile("acme-prod", AuthKind.Sso, "us-east-1"));

        // Raised from the thread pool, like the real file watcher.
        await Task.Run(() => _h.Aws.RaiseChanged(updated), TestContext.Current.CancellationToken);

        Assert.Equal(["new-one", "acme-prod"], vm.Rows.OfType<ProfileRow>().Select(r => r.Name));
        Assert.Equal("Profiles · 2 of 2", vm.Caption);
    }

    [Fact]
    public async Task Live_update_keeps_the_expanded_profile_and_its_clusters()
    {
        var vm = Vm;
        vm.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await vm.ClusterLoadTask;

        await Task.Run(() => _h.Aws.RaiseChanged(Sample.Default()), TestContext.Current.CancellationToken);

        Assert.True(vm.Rows.OfType<ProfileRow>().Single(r => r.Name == "acme-prod").IsExpanded);
        Assert.Single(vm.Rows.OfType<ClusterRow>());
    }

    [Fact]
    public async Task Selecting_a_profile_shows_a_spinner_then_auto_selects_its_only_cluster()
    {
        var vm = Vm;
        _h.Catalog.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        vm.SelectProfile(_h.Aws.Current.Find("acme-prod")!);

        var loading = Assert.Single(vm.Rows.OfType<MessageRow>(), m => m.IsLoading);
        Assert.Equal("Listing DSQL clusters in us-east-1", loading.Text);
        Assert.Null(vm.SelectedCluster);

        _h.Catalog.Gate.SetResult();
        await vm.ClusterLoadTask;

        Assert.DoesNotContain(vm.Rows.OfType<MessageRow>(), m => m.IsLoading);
        var cluster = Assert.Single(vm.Rows.OfType<ClusterRow>());
        Assert.True(cluster.IsSelected);
        Assert.Equal(Sample.OrdersProd.Id, vm.SelectedCluster?.Cluster.Id);
        Assert.Equal("us-east-1", vm.SelectedCluster?.Region);
        Assert.Equal(("acme-prod", "us-east-1"), Assert.Single(_h.Catalog.Calls));
    }

    [Fact]
    public async Task Several_clusters_do_not_auto_select()
    {
        _h.Catalog.Clusters["acme-prod/us-east-1"] = [Sample.OrdersProd, Sample.Analytics];
        var vm = Vm;
        vm.SelectProfile(_h.Aws.Current.Find("acme-prod")!);
        await vm.ClusterLoadTask;

        Assert.Equal(2, vm.Rows.OfType<ClusterRow>().Count());
        Assert.Null(vm.SelectedCluster);
    }

    [Fact]
    public async Task Listing_failure_is_shown_inline_with_the_real_code()
    {
        _h.Catalog.Failures["ci-deployer/ca-central-1"] =
            new AuthException(AuthFailureKind.AccessDenied, "AccessDeniedException", "User is not authorized to perform dsql:ListClusters");
        var vm = Vm;
        vm.SelectProfile(_h.Aws.Current.Find("ci-deployer")!);
        await vm.ClusterLoadTask;

        var error = Assert.Single(vm.Rows.OfType<MessageRow>(), m => m.IsError);
        Assert.Equal("AccessDeniedException: User is not authorized to perform dsql:ListClusters", error.Text);
        Assert.Contains(vm.Rows, r => r is RegionRow);
    }

    [Fact]
    public async Task Profile_without_a_region_asks_for_one_then_lists_there()
    {
        _h.Catalog.Clusters["scratch/eu-west-1"] = [Sample.Cluster("abc", "eu-west-1")];
        var vm = Vm;
        vm.SelectProfile(_h.Aws.Current.Find("scratch")!);

        var region = Assert.Single(vm.Rows.OfType<RegionRow>());
        Assert.Empty(_h.Catalog.Calls);

        region.Region = "eu-west-1";
        await vm.ClusterLoadTask;

        Assert.Equal(("scratch", "eu-west-1"), Assert.Single(_h.Catalog.Calls));
        Assert.Equal("abc", Assert.Single(vm.Rows.OfType<ClusterRow>()).Id);
    }

    [Fact]
    public async Task Keys_profile_shows_the_static_keys_warning_when_expanded()
    {
        var vm = Vm;
        vm.SelectProfile(_h.Aws.Current.Find("sandbox")!);

        // The cluster listing rebuilds the rows when it returns; read them after that.
        await vm.ClusterLoadTask;
        Assert.Contains(vm.Rows.OfType<MessageRow>(), m => m.IsWarning && m.Text.Contains("Static access keys", StringComparison.Ordinal));
    }

    [Fact]
    public void Up_and_down_move_over_selectable_rows_and_wrap()
    {
        var vm = Vm;
        vm.Open();
        Assert.Equal("acme-prod", Assert.IsType<ProfileRow>(vm.Highlighted).Name);

        vm.MoveHighlight(-1);
        Assert.Equal(SwitcherAction.Reload, Assert.IsType<ActionRow>(vm.Highlighted).Action);

        vm.MoveHighlight(1);
        Assert.Equal("acme-prod", Assert.IsType<ProfileRow>(vm.Highlighted).Name);

        vm.MoveHighlight(1);
        Assert.Equal("acme-staging", Assert.IsType<ProfileRow>(vm.Highlighted).Name);
        Assert.Single(vm.Rows, r => r.IsHighlighted);
    }

    [Fact]
    public void Up_and_down_announce_the_highlighted_row_and_its_place()
    {
        var vm = Vm;
        vm.Open();
        var count = vm.Rows.Count(r => r.IsSelectable);
        Assert.Equal(string.Empty, vm.HighlightAnnouncement);

        vm.MoveHighlight(1);
        var staging = Assert.IsType<ProfileRow>(vm.Highlighted);
        Assert.Equal($"{staging.AutomationName}, collapsed, 2 of {count}", vm.HighlightAnnouncement);

        vm.MoveHighlight(-2);
        Assert.Equal($"Re-read ~/.aws files, {count} of {count}", vm.HighlightAnnouncement);

        vm.Close();
        Assert.Equal(string.Empty, vm.HighlightAnnouncement);
    }

    [Fact]
    public async Task Enter_on_a_profile_expands_it_and_enter_on_a_cluster_chooses_it()
    {
        var vm = Vm;
        ClusterChoice? chosen = null;
        vm.ClusterChosen += (_, c) => chosen = c;
        vm.Open();

        vm.ActivateHighlighted();
        await vm.ClusterLoadTask;
        vm.MoveHighlight(1);
        Assert.IsType<ClusterRow>(vm.Highlighted);

        vm.ActivateHighlighted();

        Assert.False(vm.IsOpen);
        Assert.Equal(Sample.OrdersProd.Id, chosen?.Cluster.Id);
        Assert.Equal("acme-prod", chosen?.Profile.Name);
    }

    [Fact]
    public void Typing_a_filter_moves_the_highlight_to_the_first_match()
    {
        var vm = Vm;
        vm.Open();
        vm.FilterText = "sand";
        Assert.Equal("sandbox", Assert.IsType<ProfileRow>(vm.Highlighted).Name);
    }

    [Fact]
    public async Task Reread_action_reloads_the_files()
    {
        var vm = Vm;
        _h.Aws.NextReload = Sample.Snapshot(Sample.Profile("only", AuthKind.Process, "us-east-1"));

        vm.Activate(vm.Rows.OfType<ActionRow>().Single(a => a.IsReload));
        await Task.Yield();
        PumpUntilDone(() => !vm.IsReloading);

        Assert.Equal(1, _h.Aws.ReloadCount);
        Assert.Equal(["only"], vm.Rows.OfType<ProfileRow>().Select(r => r.Name));
    }

    [Fact]
    public void New_connection_action_raises_the_request_and_closes()
    {
        var vm = Vm;
        var raised = false;
        vm.NewConnectionRequested += (_, _) => raised = true;
        vm.Open();
        vm.Activate(vm.Rows.OfType<ActionRow>().Single(a => a.Action == SwitcherAction.NewConnection));
        Assert.True(raised);
        Assert.False(vm.IsOpen);
    }

    [Fact]
    public void Empty_configuration_says_so()
    {
        using var h = new TestHarness(new InlineDispatcher(), AwsConfigSnapshot.Empty);
        var vm = h.Get<ProfileSwitcherViewModel>();
        Assert.False(vm.HasProfiles);
        Assert.Contains(vm.Rows.OfType<MessageRow>(), m => m.Text.StartsWith("No profiles found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reload_discovers_local_docker_containers_in_a_separate_section()
    {
        _h.Docker.Result = new Stoat.Core.Connections.DockerDiscoveryResult(
            Stoat.Core.Connections.DockerDiscoveryStatus.Available,
            [new Stoat.Core.Connections.DockerPostgresContainer("c1", "orders-pg", "postgres:16", "localhost", 5433, "appdb", "postgres", TrustAuth: false)]);

        var vm = Vm;
        await vm.ReloadAsync();

        var header = Assert.Single(vm.Rows.OfType<SectionHeaderRow>());
        Assert.Equal("Local PostgreSQL · 1", header.Title);
        var row = Assert.Single(vm.Rows.OfType<DockerContainerRow>());
        Assert.Equal("orders-pg", row.Name);
        Assert.Equal("localhost:5433 · appdb", row.Detail);

        // Filtering matches local containers by name, port, database or "local".
        vm.FilterText = "5433";
        Assert.Single(vm.Rows.OfType<DockerContainerRow>());
        vm.FilterText = "local";
        Assert.Single(vm.Rows.OfType<DockerContainerRow>());
        vm.FilterText = "nomatch";
        Assert.Empty(vm.Rows.OfType<DockerContainerRow>());
        Assert.Contains(vm.Rows.OfType<MessageRow>(), m => m.Text.Contains("No local container matches", StringComparison.Ordinal));

        // Activating a discovered container raises DockerContainerChosen and closes the switcher.
        vm.FilterText = string.Empty;
        Stoat.Core.Connections.DockerPostgresContainer? chosen = null;
        vm.DockerContainerChosen += (_, c) => chosen = c;
        vm.Open();
        vm.Activate(vm.Rows.OfType<DockerContainerRow>().Single());
        Assert.Equal("orders-pg", chosen?.ContainerName);
        Assert.False(vm.IsOpen);
    }

    [Fact]
    public async Task Daemon_unavailable_shows_inline_message_without_breaking_navigation()
    {
        _h.Docker.Result = new Stoat.Core.Connections.DockerDiscoveryResult(
            Stoat.Core.Connections.DockerDiscoveryStatus.DaemonUnavailable,
            []);

        var vm = Vm;
        await vm.ReloadAsync();

        Assert.Single(vm.Rows.OfType<SectionHeaderRow>());
        Assert.Contains(vm.Rows.OfType<MessageRow>(), m => m.Text == "Docker daemon is not running");
        vm.Open();
        vm.MoveHighlight(-1);
        Assert.Equal(SwitcherAction.Reload, Assert.IsType<ActionRow>(vm.Highlighted).Action);
    }

    private static void PumpUntilDone(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < until)
        {
            Thread.Sleep(2);
        }

        Assert.True(done());
    }
}
