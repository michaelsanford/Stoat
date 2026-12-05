using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;

namespace Stoat.App.Tests.ViewModels;

/// <summary>Pasting a cluster ARN in the connection form as a quick way to set up a connection.</summary>
public sealed class ClusterArnPathwayTests : IDisposable
{
    // acme-staging is the only sample profile in account 444455556666.
    private const string StagingArn = "arn:aws:dsql:ca-central-1:444455556666:cluster/stg1abcdefghijklmnopqrstuv";
    private const string StagingId = "stg1abcdefghijklmnopqrstuv";
    private const string ForeignArn = "arn:aws:dsql:eu-west-1:999999999999:cluster/ext1abcdefghijklmnopqrstuv";

    private readonly TestHarness _h = new(new InlineDispatcher());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private ConnectionFormViewModel NewForm(ConnectionFormSeed? seed = null) =>
        _h.Get<ConnectionFormFactory>().Create([], null, seed);

    // Connection form ------------------------------------------------------------------------------

    [Fact]
    public async Task Pasting_an_arn_fills_region_and_cluster_and_picks_a_profile_in_its_account()
    {
        _h.Catalog.Clusters["acme-staging/ca-central-1"] = [Sample.Cluster(StagingId, "ca-central-1", "orders-staging")];
        using var form = NewForm(new ConnectionFormSeed("acme-prod", null, null));
        await form.ClusterLoadTask;
        Assert.True(form.ShowArnField);

        form.ArnText = "  " + StagingArn + "\n";
        await form.ClusterLoadTask;

        Assert.Null(form.ArnError);
        Assert.Equal("acme-staging", form.Profiles[0].Name);
        Assert.True(form.Profiles[0].MatchesAccount);
        Assert.Equal("acme-staging · SSO · cluster account", form.Profiles[0].Label);
        Assert.Equal(7, form.Profiles.Count);
        Assert.Equal("acme-staging", form.SelectedProfile?.Name);
        Assert.Equal("ca-central-1", form.Region);
        Assert.Equal(StagingId, form.SelectedClusterOption?.Cluster?.Id);
        Assert.Equal("orders-staging", form.SelectedClusterOption?.Cluster?.Name);
        Assert.Equal(StagingId, form.Name);
        Assert.Contains("One profile is in that account", form.ArnHint, StringComparison.Ordinal);
        Assert.Equal($"{StagingId}.dsql.ca-central-1.on.aws", form.Endpoint);
    }

    [Fact]
    public async Task An_arn_cluster_the_profile_cannot_list_is_kept_as_a_typed_identifier()
    {
        using var form = NewForm();

        // The form lists clusters as it opens; let that finish so it cannot land after the ARN.
        await form.ClusterLoadTask;
        form.ArnText = StagingArn;
        await form.ClusterLoadTask;

        Assert.True(form.IsManualCluster);
        Assert.Equal(StagingId, form.ManualClusterId);
        Assert.Equal($"{StagingId}.dsql.ca-central-1.on.aws", form.Endpoint);
    }

    [Fact]
    public async Task With_no_profile_in_the_account_any_profile_can_still_be_chosen()
    {
        using var form = NewForm(new ConnectionFormSeed("ci-deployer", null, null));

        // The form lists clusters as it opens; let that finish so it cannot land after the ARN.
        await form.ClusterLoadTask;
        form.ArnText = ForeignArn;
        await form.ClusterLoadTask;

        Assert.All(form.Profiles, p => Assert.False(p.MatchesAccount));
        Assert.Equal("ci-deployer", form.SelectedProfile?.Name);
        Assert.Equal("eu-west-1", form.Region);
        Assert.Contains("No profile is in that account", form.ArnHint, StringComparison.Ordinal);
        Assert.Equal("Account 777788889999, not the cluster's 999999999999: connects only if granted access", form.ProfileHint);

        form.SelectedProfile = form.Profiles.Single(p => p.Name == "acme-prod");
        Assert.Equal("acme-prod", form.SelectedProfile?.Name);
    }

    [Fact]
    public void A_half_pasted_arn_is_reported_and_other_text_is_not()
    {
        using var form = NewForm();
        form.ArnText = "arn:aws:dsql:ca-central-1:4444";
        Assert.True(form.HasArnError);
        Assert.StartsWith("Not a DSQL cluster ARN", form.ArnError, StringComparison.Ordinal);

        form.ArnText = string.Empty;
        Assert.False(form.HasArnError);
    }

    [Fact]
    public async Task A_seeded_arn_with_a_chosen_profile_keeps_that_profile()
    {
        Assert.True(ClusterArn.TryParse(StagingArn, out var arn));
        using var form = NewForm(new ConnectionFormSeed("ci-deployer", arn.Region, null, arn));
        await form.ClusterLoadTask;

        Assert.Equal(StagingArn, form.ArnText);
        Assert.Equal("ci-deployer", form.SelectedProfile?.Name);
        Assert.Equal("acme-staging", form.Profiles[0].Name);
        Assert.Equal("ca-central-1", form.Region);
        Assert.Equal($"{StagingId}.dsql.ca-central-1.on.aws", form.Endpoint);

        form.Save();
        var saved = await form.Completion;
        Assert.NotNull(saved);
        Assert.Equal("ci-deployer", saved.AwsProfile);
        Assert.Equal("ca-central-1", saved.Region);
        Assert.Equal(StagingId, saved.ClusterId);
    }

    [Fact]
    public void Editing_a_connection_has_no_arn_field()
    {
        using var form = _h.Get<ConnectionFormFactory>().Create([], Sample.Connection("orders-prod", EnvironmentKind.Prod), null);
        Assert.False(form.ShowArnField);
    }

    [Fact]
    public async Task The_new_connection_dialog_takes_a_pasted_arn()
    {
        var main = _h.Main;
        await main.InitializeAsync(Ct);
        main.NewConnection();

        var form = Assert.IsType<ConnectionFormViewModel>(main.Dialog);
        form.ArnText = StagingArn;
        Assert.Equal("acme-staging", form.SelectedProfile?.Name);
        Assert.Equal("ca-central-1", form.Region);
        form.Cancel();
        await main.DialogTask;
    }
}
