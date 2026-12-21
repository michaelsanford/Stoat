using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.App.Tests.ViewModels;

public sealed class ConnectionFormViewModelTests : IDisposable
{
    private readonly TestHarness _h = new(new InlineDispatcher());

    public void Dispose() => _h.Dispose();

    private ConnectionFormViewModel NewForm(ConnectionProfile? existing = null, ConnectionFormSeed? seed = null, IReadOnlyList<ConnectionProfile>? others = null) =>
        _h.Get<ConnectionFormFactory>().Create(others ?? [], existing, seed);

    [Fact]
    public async Task New_form_prefills_region_from_the_profile_and_lists_its_clusters()
    {
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", null, null));
        await form.ClusterLoadTask;

        Assert.Equal("New connection", form.Title);
        Assert.Equal("acme-prod", form.SelectedProfile?.Name);
        Assert.Equal("acme-prod · SSO", form.SelectedProfile?.Label);
        Assert.Equal("us-east-1", form.Region);
        Assert.Equal("Account 111122223333 · DSQLReadOnly", form.ProfileHint);
        Assert.Equal(Sample.OrdersProd, form.SelectedClusterOption?.Cluster);
        Assert.Contains(ClusterOption.Manual, form.ClusterOptions);
        Assert.Equal(Sample.OrdersProd.Endpoint, form.Endpoint);
        Assert.Equal(ConnectionProfile.DefaultTokenLifetime, form.SelectedLifetime.Value);
        Assert.Equal("15 min (default)", form.SelectedLifetime.Label);
        Assert.Equal(EnvironmentKind.Dev, form.Environment);
        Assert.False(form.ReadOnly);
        Assert.False(form.ConfirmWrites);
        Assert.True(form.AutoSsoSignIn);
    }

    [Fact]
    public void Choosing_prod_turns_on_read_only_and_confirm_writes()
    {
        using var form = NewForm();
        form.AutoSsoSignIn = false;
        form.IsProd = true;
        Assert.Equal(EnvironmentKind.Prod, form.Environment);
        Assert.True(form.ReadOnly);
        Assert.True(form.ConfirmWrites);
        Assert.False(form.AutoSsoSignIn);

        form.IsStaging = true;
        Assert.False(form.ReadOnly);
        Assert.False(form.ConfirmWrites);
        Assert.False(form.AutoSsoSignIn);
        Assert.True(form.IsStaging);
        Assert.False(form.IsProd);
    }

    [Fact]
    public async Task Changing_profile_updates_region_hint_and_clusters()
    {
        _h.Catalog.Clusters["acme-staging/ca-central-1"] = [Sample.Cluster("stg1", "ca-central-1"), Sample.Cluster("stg2", "ca-central-1")];
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", null, null));
        await form.ClusterLoadTask;

        form.SelectedProfile = form.Profiles.Single(p => p.Name == "acme-staging");
        await form.ClusterLoadTask;

        Assert.Equal("ca-central-1", form.Region);
        Assert.Equal(3, form.ClusterOptions.Count);
        Assert.Null(form.SelectedClusterOption);

        form.SelectedProfile = form.Profiles.Single(p => p.Name == "sandbox");
        Assert.True(form.ProfileHintIsWarning);
        Assert.Equal(Display.KeysNudge, form.ProfileHint);
    }

    [Fact]
    public async Task Cluster_listing_failure_shows_the_code_and_allows_typing_an_id()
    {
        _h.Catalog.Failures["acme-prod/us-east-1"] = new AuthException(AuthFailureKind.SsoExpired, "UnauthorizedException", "Session token not found or invalid");
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", null, null));
        await form.ClusterLoadTask;

        Assert.False(form.IsLoadingClusters);
        Assert.Equal("UnauthorizedException: Session token not found or invalid", form.ClusterLoadError);

        form.SelectedClusterOption = ClusterOption.Manual;
        form.ManualClusterId = "abcdefghijklmnopqrstuvwxyz";
        Assert.True(form.IsManualCluster);
        Assert.Equal("abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws", form.Endpoint);
        Assert.Equal("abcdefghijklmnopqrstuvwxyz", form.BuildCandidate().ClusterId);
        Assert.Null(form.BuildCandidate().Endpoint);
    }

    [Fact]
    public async Task Cluster_spinner_shows_while_listing()
    {
        _h.Catalog.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", null, null));
        Assert.True(form.IsLoadingClusters);
        _h.Catalog.Gate.SetResult();
        await form.ClusterLoadTask;
        Assert.False(form.IsLoadingClusters);
    }

    [Fact]
    public async Task Local_postgres_discovers_docker_containers_prefills_and_stores_password_only_on_save()
    {
        _h.Docker.Result = new DockerDiscoveryResult(
            DockerDiscoveryStatus.Available,
            [new DockerPostgresContainer("abc", "orders-pg", "postgres:16", "localhost", 5433, "ordersdb", "appuser", TrustAuth: false, Password: "container-password")]);

        using var form = NewForm(seed: new ConnectionFormSeed(null, null, null, Kind: ConnectionKind.LocalPostgres));
        await form.DockerLoadTask;

        Assert.True(form.IsLocalPostgres);
        Assert.False(form.ShowArnField);
        Assert.Equal(2, form.Stages.Count);
        Assert.Equal(2, form.DockerContainers.Count);

        form.SelectedDockerContainer = form.DockerContainers[0];
        Assert.Equal("orders-pg", form.Name);
        Assert.Equal("localhost", form.LocalHost);
        Assert.Equal("5433", form.LocalPortText);
        Assert.Equal("ordersdb", form.LocalDatabase);
        Assert.Equal("appuser", form.LocalUsername);
        Assert.Equal("container-password", form.LocalPassword);

        form.LocalPassword = "session-password";
        await form.Test();
        Assert.Equal("session-password", _h.Tester.LastPassword);
        Assert.Contains("user appuser", form.TestDetail, StringComparison.Ordinal);

        // Cancel must not store the password.
        var candidateId = form.BuildCandidate().Id;
        form.Cancel();
        Assert.Null(_h.LocalPasswords.GetPassword(candidateId));

        using var form2 = NewForm(seed: new ConnectionFormSeed(null, null, null, Kind: ConnectionKind.LocalPostgres));
        await form2.DockerLoadTask;
        form2.SelectedDockerContainer = form2.DockerContainers[0];
        form2.LocalPassword = "saved-session-password";
        form2.Save();
        var saved = await form2.Completion;
        Assert.NotNull(saved);
        Assert.Equal(ConnectionKind.LocalPostgres, saved.Kind);
        Assert.Equal("saved-session-password", _h.LocalPasswords.GetPassword(saved.Id));
    }

    [Fact]
    public async Task Switching_kind_rebuilds_stages_and_invalid_port_maps_to_zero()
    {
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", null, null));
        Assert.Equal(4, form.Stages.Count);

        form.IsLocalPostgres = true;
        await form.DockerLoadTask;
        Assert.Equal(2, form.Stages.Count);
        form.LocalPortText = "not-a-port";
        Assert.Equal(0, form.BuildCandidate().Port);

        form.IsDsql = true;
        Assert.Equal(4, form.Stages.Count);
    }

    [Fact]
    public void Validation_errors_show_under_each_field_and_clear_on_edit()
    {
        _h.Validator.Rule = (_, _) =>
        [
            new FieldError(ConnectionFields.Name, "Name is required"),
            new FieldError(ConnectionFields.Region, "Not a valid AWS region code"),
            new FieldError("Other", "Something specific"),
        ];
        using var form = NewForm();
        var saved = false;
        form.Completion.ContinueWith(_ => saved = true, TaskScheduler.Default);

        form.Save();

        Assert.Equal("Name is required", form.NameError);
        Assert.True(form.HasNameError);
        Assert.Equal("Not a valid AWS region code", form.RegionError);
        Assert.Equal("Something specific", form.FormError);
        Assert.Null(form.ClusterError);
        Assert.Equal(ConnectionFields.Name, form.FirstInvalidField);
        Assert.False(form.IsClosed);
        Assert.False(saved);

        form.Name = "orders";
        Assert.Null(form.NameError);
        Assert.Equal("Not a valid AWS region code", form.RegionError);
    }

    [Fact]
    public void Validator_sees_the_other_connections_but_not_the_one_being_edited()
    {
        var existing = Sample.Connection("orders-prod", EnvironmentKind.Prod);
        var other = Sample.Connection("orders-staging", EnvironmentKind.Staging);
        IReadOnlyList<ConnectionProfile>? seen = null;
        _h.Validator.Rule = (_, others) =>
        {
            seen = others;
            return [];
        };
        using var form = NewForm(existing, others: [existing, other]);
        form.Save();
        Assert.Equal([other], seen);
    }

    [Fact]
    public async Task Save_completes_with_metadata_only()
    {
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", "us-east-1", Sample.OrdersProd));
        await form.ClusterLoadTask;
        form.Name = "orders-prod (read)";
        form.IsProd = true;
        form.SelectedRole = form.RoleOptions.Single(r => r.Kind == DbRoleKind.Custom);
        form.CustomRole = "stoat_reader";
        form.SelectedLifetime = form.LifetimeOptions.Single(l => l.Value == TimeSpan.FromHours(1));

        form.Save();
        var result = await form.Completion;

        Assert.NotNull(result);
        Assert.Equal("orders-prod (read)", result.Name);
        Assert.Equal(EnvironmentKind.Prod, result.Environment);
        Assert.Equal("acme-prod", result.AwsProfile);
        Assert.Equal("us-east-1", result.Region);
        Assert.Equal(Sample.OrdersProd.Id, result.ClusterId);
        Assert.Equal(Sample.OrdersProd.Endpoint, result.Endpoint);
        Assert.Equal(DbRoleKind.Custom, result.RoleKind);
        Assert.Equal("stoat_reader", result.CustomRole);
        Assert.Equal("stoat_reader", result.DbUser);
        Assert.Equal(TimeSpan.FromHours(1), result.TokenLifetime);
        Assert.True(result.ReadOnly);
        Assert.True(result.ConfirmWrites);
        Assert.True(result.AutoSsoSignIn);
    }

    [Fact]
    public async Task Auto_sso_sign_in_loads_from_existing_and_saves()
    {
        var existing = Sample.Connection("orders-prod", EnvironmentKind.Prod) with { AutoSsoSignIn = false };
        using var form = NewForm(existing);
        Assert.False(form.AutoSsoSignIn);

        form.AutoSsoSignIn = true;
        form.Save();
        var updated = await form.Completion;
        Assert.True(updated!.AutoSsoSignIn);

        using var disabledForm = NewForm(updated);
        disabledForm.AutoSsoSignIn = false;
        disabledForm.Save();
        var disabled = await disabledForm.Completion;
        Assert.False(disabled!.AutoSsoSignIn);
    }

    [Fact]
    public async Task Admin_role_shows_admin_and_stores_no_custom_role()
    {
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", null, null));
        form.CustomRole = "ignored";
        Assert.False(form.IsCustomRole);
        Assert.Equal("admin", form.RoleNameText);
        Assert.Equal("Needs dsql:DbConnectAdmin", form.RoleHint);
        form.Name = "x";
        form.Save();
        var result = await form.Completion;
        Assert.Null(result!.CustomRole);
        Assert.Equal("admin", result.DbUser);
    }

    [Fact]
    public async Task Cancel_completes_with_null()
    {
        using var form = NewForm();
        form.Cancel();
        Assert.Null(await form.Completion);
        Assert.True(form.IsClosed);
    }

    [Fact]
    public async Task Editing_keeps_the_id_and_saved_values()
    {
        var existing = Sample.Connection("orders-dev", EnvironmentKind.Prod) with { ReadOnly = false, ConfirmWrites = true, TokenLifetime = TimeSpan.FromMinutes(45) };
        using var form = NewForm(existing);
        await form.ClusterLoadTask;

        Assert.Equal("Edit connection", form.Title);
        Assert.True(form.IsProd);
        Assert.False(form.ReadOnly);
        Assert.True(form.ConfirmWrites);
        Assert.Equal(Sample.OrdersProd.Id, form.SelectedClusterOption?.Cluster?.Id);
        Assert.Equal("45 min", form.SelectedLifetime.Label);

        form.Save();
        var result = await form.Completion;
        Assert.Equal(existing.Id, result!.Id);
        Assert.Equal(TimeSpan.FromMinutes(45), result.TokenLifetime);
    }

    [Fact]
    public async Task Test_validates_first_and_does_not_run_when_invalid()
    {
        _h.Validator.Rule = (_, _) => [new FieldError(ConnectionFields.ClusterId, "Choose a cluster")];
        using var form = NewForm();

        // The form lists clusters as it opens; choosing one clears the cluster error, so let that finish first.
        await form.ClusterLoadTask;
        await form.Test();
        Assert.Equal("Choose a cluster", form.ClusterError);
        Assert.Null(_h.Tester.LastTested);
        Assert.Equal(ConnectionTestState.Idle, form.TestState);
    }

    [Fact]
    public async Task Test_shows_each_stage_then_success_with_latency_and_version()
    {
        var gates = Enum.GetValues<ConnectionTestStage>().ToDictionary(s => s, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var reached = Enum.GetValues<ConnectionTestStage>().ToDictionary(s => s, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _h.Tester.BeforeStage = s =>
        {
            reached[s].SetResult();
            return gates[s].Task;
        };
        _h.Tester.Result = new ConnectionTestResult(true, TimeSpan.FromMilliseconds(38.4), null, null, null, "PostgreSQL 16", SessionReadOnlyVerified: true);
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", "us-east-1", Sample.OrdersProd));
        form.Name = "orders";

        var run = form.Test();
        await reached[ConnectionTestStage.ResolvingCredentials].Task;
        Assert.True(form.IsTesting);
        Assert.All(form.Stages, s => Assert.Equal(StageState.Pending, s.State));

        gates[ConnectionTestStage.ResolvingCredentials].SetResult();
        await reached[ConnectionTestStage.GeneratingToken].Task;
        Assert.Equal(StageState.Running, form.Stages[0].State);

        gates[ConnectionTestStage.GeneratingToken].SetResult();
        await reached[ConnectionTestStage.Connecting].Task;
        Assert.Equal(StageState.Done, form.Stages[0].State);
        Assert.Equal(StageState.Running, form.Stages[1].State);
        Assert.Equal(StageState.Pending, form.Stages[2].State);

        gates[ConnectionTestStage.Connecting].SetResult();
        gates[ConnectionTestStage.Querying].SetResult();
        await run;

        Assert.Equal(ConnectionTestState.Succeeded, form.TestState);
        Assert.All(form.Stages, s => Assert.Equal(StageState.Done, s.State));
        Assert.Equal("Connected", form.TestLead);
        Assert.Equal("38 ms · PostgreSQL 16 · role admin · read-only verified", form.TestDetail);
        Assert.Equal(Sample.OrdersProd.Id, _h.Tester.LastTested?.ClusterId);
    }

    [Fact]
    public async Task Test_failure_shows_the_code_message_and_hint()
    {
        _h.Tester.Stages = [ConnectionTestStage.ResolvingCredentials, ConnectionTestStage.GeneratingToken];
        _h.Tester.Result = new ConnectionTestResult(false, null, "AccessDeniedException", "DSQLReadOnly is not authorized to perform dsql:DbConnectAdmin", "Use a custom role with dsql:DbConnect.");
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", "us-east-1", Sample.OrdersProd));
        form.Name = "orders";

        await form.Test();

        Assert.Equal(ConnectionTestState.Failed, form.TestState);
        Assert.Equal("AccessDeniedException", form.TestLead);
        Assert.Equal("DSQLReadOnly is not authorized to perform dsql:DbConnectAdmin", form.TestDetail);
        Assert.Equal("Use a custom role with dsql:DbConnect.", form.TestHint);
        Assert.True(form.ShowStages);
        Assert.Equal(StageState.Done, form.Stages[0].State);
        Assert.Equal(StageState.Failed, form.Stages[1].State);
        Assert.Equal(StageState.Pending, form.Stages[2].State);
    }

    [Fact]
    public async Task Test_failure_from_an_unexpected_exception_never_shows_a_type_name()
    {
        _h.Tester.Throw = new TimeoutException("boom");
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", "us-east-1", Sample.OrdersProd));
        form.Name = "orders";

        await form.Test();

        Assert.True(form.TestFailed);
        Assert.DoesNotContain("Exception", form.TestLead, StringComparison.Ordinal);
        Assert.Contains("timed out", form.TestLead, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_maps_an_auth_exception_to_its_code()
    {
        _h.Tester.Throw = new AuthException(AuthFailureKind.SsoExpired, "UnauthorizedException", "Session token not found or invalid");
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", "us-east-1", Sample.OrdersProd));
        form.Name = "orders";
        await form.Test();
        Assert.Equal("UnauthorizedException", form.TestLead);
        Assert.True(form.TestFailed);
    }

    [Fact]
    public async Task Cancelling_the_dialog_cancels_a_running_test()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Tester.Hold = hold.Task;
        using var form = NewForm(seed: new ConnectionFormSeed("acme-prod", "us-east-1", Sample.OrdersProd));
        form.Name = "orders";
        var run = form.Test();
        Assert.True(form.IsTesting);

        form.Cancel();
        await run;

        Assert.Equal(ConnectionTestState.Idle, form.TestState);
        Assert.Null(await form.Completion);
    }
}
