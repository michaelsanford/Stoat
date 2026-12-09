using Stoat.Core.Aws;

namespace Stoat.Core.Tests.Aws;

public sealed class AwsConfigSnapshotComparerTests
{
    private static AwsConfigSnapshot Base() => new(
        [new AwsProfile { Name = "dev", Auth = AuthKind.Keys, Region = "us-east-1", InConfigFile = true }],
        new Dictionary<string, SsoSession>(StringComparer.Ordinal)
        {
            ["corp"] = new("corp", "https://corp.awsapps.com/start", "us-east-1", null),
        },
        [new ConfigDiagnostic(DiagnosticSeverity.Warning, "C:\\aws\\config", 1, "warn")],
        "C:\\aws\\config",
        "C:\\aws\\credentials");

    [Fact]
    public void Compares_references_nulls_paths_profiles_diagnostics_and_sso_sessions()
    {
        var a = Base();
        var same = Base();

        Assert.True(AwsConfigSnapshotComparer.AreEquivalent(a, a));
        Assert.True(AwsConfigSnapshotComparer.AreEquivalent(null, null));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, null));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(null, a));
        Assert.True(AwsConfigSnapshotComparer.AreEquivalent(a, same));

        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with { ConfigFilePath = "other" }));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with { CredentialsFilePath = "other" }));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with { Profiles = [] }));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with { Diagnostics = [] }));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with { SsoSessions = new Dictionary<string, SsoSession>() }));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with
        {
            SsoSessions = new Dictionary<string, SsoSession>(StringComparer.Ordinal)
            {
                ["other"] = new("other", "https://corp.awsapps.com/start", "us-east-1", null),
            },
        }));
        Assert.False(AwsConfigSnapshotComparer.AreEquivalent(a, same with
        {
            SsoSessions = new Dictionary<string, SsoSession>(StringComparer.Ordinal)
            {
                ["corp"] = new("corp", "https://corp.awsapps.com/start", "eu-west-1", null),
            },
        }));
    }
}
