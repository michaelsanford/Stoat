using System.Runtime.CompilerServices;
using Stoat.Data.Tests.Integration;

namespace Stoat.Data.Tests;

/// <summary>
/// Keeps unit tests away from the developer's real AWS files. The SDK reads <c>AWS_CONFIG_FILE</c> and
/// <c>AWS_SHARED_CREDENTIALS_FILE</c> once, in static initialisers that run when the first SDK client or credential
/// object is built, so they are pointed at paths that do not exist before any test runs. Integration runs
/// (<c>STOAT_IT_CLUSTER</c> set) keep the real files, since they need the real profiles.
/// </summary>
internal static class AwsFileIsolation
{
    [ModuleInitializer]
#pragma warning disable CA2255 // Test executable: the initialiser must run before any SDK static state is created.
    internal static void Isolate()
#pragma warning restore CA2255
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DsqlClusterIntegrationTests.EnvironmentVariable)))
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "stoat-data-tests-no-aws", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", Path.Combine(root, "config"));
        Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", Path.Combine(root, "credentials"));
        Environment.SetEnvironmentVariable("AWS_PROFILE", null);
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
        Environment.SetEnvironmentVariable("AWS_SESSION_TOKEN", null);
        Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
    }
}
