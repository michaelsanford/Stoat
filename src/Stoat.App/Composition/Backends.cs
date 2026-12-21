using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Connections;
using Stoat.Core.History;
using Stoat.Core.Logging;
using Stoat.Core.Settings;
using Stoat.Data.Auth;
using Stoat.Data.Aws;
using Stoat.Data.Clusters;
using Stoat.Data.Connections;
using Stoat.Data.Execution;
using Stoat.Data.Schema;

namespace Stoat.App.Composition;

/// <summary>Binds the real AWS, connection, auth and logging implementations for the desktop app.</summary>
public static class Backends
{
    /// <summary>
    /// Local structured logging (redacted JSON lines in <see cref="AppPaths.LogDirectory"/>) and the AWS SDK,
    /// Npgsql and file-backed implementations of every backend contract.
    /// </summary>
    public static IServiceCollection AddStoatBackendsForDesktop(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddLogging(logging => logging
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(new JsonLinesFileLoggerProvider(AppPaths.LogDirectory)));

        services.AddSingleton<IAwsCredentialResolver>(sp =>
        {
            // The UI's prompt shows the device code and opens the browser itself (with retry), so the
            // resolver is given a launcher that leaves that to the prompt.
            var resolver = new AwsCredentialResolver(
                sp.GetRequiredService<ILogger<AwsCredentialResolver>>(),
                sp.GetRequiredService<ISsoSignInPrompt>(),
                new PromptOpensBrowser());

            // Cached credentials are dropped whenever the ~/.aws files change.
            sp.GetRequiredService<IAwsConfigSource>().Changed += (_, _) => resolver.Invalidate();
            return resolver;
        });
        services.AddSingleton<IAuthTokenProvider>(sp => new DsqlAuthTokenProvider(
            sp.GetRequiredService<IAwsCredentialResolver>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DsqlAuthTokenProvider>>()));

        return services.AddStoatBackends(
            awsConfig: _ => new AwsConfigFileSource(),
            clusterCatalog: sp => new DsqlClusterCatalog(
                sp.GetRequiredService<IAwsCredentialResolver>(),
                sp.GetRequiredService<ILogger<DsqlClusterCatalog>>()),
            connectionStore: _ => JsonConnectionStore.ForCurrentUser(),
            connectionValidator: sp => new CoreConnectionValidator(sp.GetRequiredService<IAwsConfigSource>()),
            connectionTester: sp => new DsqlConnectionTester(
                sp.GetRequiredService<IAwsCredentialResolver>(),
                sp.GetRequiredService<IAuthTokenProvider>(),
                sp.GetRequiredService<ILogger<DsqlConnectionTester>>()),
            tokenSessions: sp => new TokenSessionFactory(
                sp.GetRequiredService<IAuthTokenProvider>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<TokenSessionFactory>>(),
                options: null,
                sp.GetRequiredService<ILocalPasswordStore>(),
                sp.GetRequiredService<PgPassResolver>()),
            ssoSignIn: sp => new SdkSsoSignIn(
                sp.GetRequiredService<IAwsCredentialResolver>(),
                sp.GetRequiredService<ISsoSignInPrompt>(),
                sp.GetRequiredService<ILogger<SdkSsoSignIn>>()),
            schemaIntrospectors: sp => new DsqlSchemaIntrospectorFactory(sp.GetRequiredService<ILoggerFactory>()),
            queryExecutors: sp => new DsqlQueryExecutorFactory(sp.GetRequiredService<ILoggerFactory>()),
            queryHistory: _ => new JsonLinesQueryHistoryStore(AppPaths.HistoryDirectory),
            dockerDiscovery: sp => new DockerCliDiscovery(sp.GetRequiredService<ILogger<DockerCliDiscovery>>()));
    }

    /// <summary>Validates with the Core rules, checking the profile against the profiles currently on disk.</summary>
    private sealed class CoreConnectionValidator(IAwsConfigSource config) : IConnectionValidator
    {
        public IReadOnlyList<FieldError> Validate(ConnectionProfile candidate, IReadOnlyList<ConnectionProfile> others)
        {
            var profiles = config.Current.Profiles;
            // Before the first read there is nothing to check against; don't flag every profile as unknown.
            IReadOnlyCollection<string>? known = profiles.Count == 0 ? null : [.. profiles.Select(p => p.Name)];
            return ConnectionValidator.Validate(candidate, others, known);
        }
    }

    /// <summary>
    /// Reports success without opening anything: <see cref="ViewModels.SsoSignInPromptViewModel"/> opens the
    /// verification page when the prompt is shown, so the browser opens once.
    /// </summary>
    private sealed class PromptOpensBrowser : Stoat.Data.Aws.IBrowserLauncher
    {
        public bool TryOpen(Uri uri) => true;
    }
}
