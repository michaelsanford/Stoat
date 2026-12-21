using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Core.History;
using Stoat.Core.Schema;

namespace Stoat.App.Composition;

/// <summary>
/// Inert stand-ins for the visual designer and headless runs: they read no files, call no AWS API and hold
/// nothing on disk. The desktop app binds the real implementations with <see cref="Backends.AddStoatBackendsForDesktop"/>.
/// </summary>
public static partial class UnboundBackends
{
    private const string Code = "NotConfigured";

    public static IServiceCollection AddStoatUnboundBackends(this IServiceCollection services) =>
        services.AddStoatBackends(
            awsConfig: _ => new EmptyAwsConfigSource(),
            clusterCatalog: _ => new UnboundClusterCatalog(),
            connectionStore: _ => new InMemoryConnectionStore(),
            connectionValidator: _ => new BasicConnectionValidator(),
            connectionTester: _ => new UnboundConnectionTester(),
            tokenSessions: _ => new UnboundTokenSessionFactory(),
            ssoSignIn: _ => new UnboundSsoSignIn(),
            schemaIntrospectors: _ => new UnboundSchemaIntrospectorFactory(),
            queryExecutors: _ => new UnboundQueryExecutorFactory(),
            queryHistory: _ => new InMemoryQueryHistoryStore());

    private static AuthException NotBound(string what) =>
        new(AuthFailureKind.Unknown, Code, $"{what} is not bound in this build.");

    [GeneratedRegex(@"^[a-z]{2}(-[a-z]+)+-\d{1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex RegionShape();

    [GeneratedRegex(@"^[a-z_][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex RoleShape();

    private sealed class EmptyAwsConfigSource : IAwsConfigSource
    {
        public AwsConfigSnapshot Current => AwsConfigSnapshot.Empty;

        public event EventHandler<AwsConfigSnapshot>? Changed
        {
            add { }
            remove { }
        }

        public Task<AwsConfigSnapshot> ReloadAsync(CancellationToken cancellationToken = default) => Task.FromResult(AwsConfigSnapshot.Empty);

        public void Dispose()
        {
        }
    }

    private sealed class UnboundClusterCatalog : IClusterCatalog
    {
        public Task<IReadOnlyList<ClusterInfo>> ListAsync(string profileName, string region, CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<ClusterInfo>>(NotBound("The cluster catalogue"));
    }

    private sealed class InMemoryConnectionStore : IConnectionStore
    {
        private IReadOnlyList<ConnectionProfile> _connections = [];

        public Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_connections);

        public Task SaveAsync(IReadOnlyList<ConnectionProfile> connections, CancellationToken cancellationToken = default)
        {
            _connections = [.. connections];
            return Task.CompletedTask;
        }
    }

    /// <summary>Required fields, region and role shape, and unique names.</summary>
    private sealed class BasicConnectionValidator : IConnectionValidator
    {
        public IReadOnlyList<FieldError> Validate(ConnectionProfile candidate, IReadOnlyList<ConnectionProfile> others)
        {
            var errors = new List<FieldError>();
            if (string.IsNullOrWhiteSpace(candidate.Name))
            {
                errors.Add(new(ConnectionFields.Name, "Name is required"));
            }
            else if (others.Any(o => string.Equals(o.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add(new(ConnectionFields.Name, "A connection with this name exists"));
            }

            if (candidate.IsLocalPostgres)
            {
                if (!ConnectionValidator.IsLocalOrPrivateHost(candidate.Endpoint))
                {
                    errors.Add(new(ConnectionFields.Endpoint, "Host must be localhost, a Docker/local hostname (.localhost, .local, .internal) or a private IP address"));
                }

                if (candidate.Port is < 1 or > ConnectionValidator.MaxPort)
                {
                    errors.Add(new(ConnectionFields.Port, "Port must be between 1 and 65535"));
                }

                if (string.IsNullOrWhiteSpace(candidate.Database))
                {
                    errors.Add(new(ConnectionFields.Database, "Database is required"));
                }

                if (string.IsNullOrWhiteSpace(candidate.Username))
                {
                    errors.Add(new(ConnectionFields.Username, "Username is required"));
                }

                return errors;
            }

            if (string.IsNullOrWhiteSpace(candidate.AwsProfile))
            {
                errors.Add(new(ConnectionFields.AwsProfile, "Choose an AWS profile"));
            }

            if (!RegionShape().IsMatch(candidate.Region))
            {
                errors.Add(new(ConnectionFields.Region, "Not a valid AWS region code"));
            }

            if (string.IsNullOrWhiteSpace(candidate.ClusterId))
            {
                errors.Add(new(ConnectionFields.ClusterId, "Choose a cluster or enter its identifier"));
            }

            if (candidate.RoleKind == DbRoleKind.Custom && !RoleShape().IsMatch(candidate.CustomRole ?? string.Empty))
            {
                errors.Add(new(ConnectionFields.CustomRole, "Lowercase letters, digits and _ only"));
            }

            if (candidate.TokenLifetime <= TimeSpan.Zero || candidate.TokenLifetime > ConnectionProfile.MaxTokenLifetime)
            {
                errors.Add(new(ConnectionFields.TokenLifetime, "Between 1 minute and 1 week"));
            }

            return errors;
        }
    }

    private sealed class UnboundConnectionTester : IConnectionTester
    {
        public Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken) =>
            Task.FromResult(new ConnectionTestResult(false, null, Code, "Connection testing is not bound in this build.", null));
    }

    private sealed class UnboundTokenSessionFactory : ITokenSessionFactory
    {
        public ITokenSession Create(ConnectionProfile connection) => new UnboundTokenSession(connection);
    }

    private sealed class UnboundTokenSession(ConnectionProfile connection) : ITokenSession
    {
        public ConnectionProfile Connection { get; } = connection;

        public TokenStatus Status { get; } = new(TokenState.None, null, null);

        public event EventHandler<TokenStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) => Task.FromException<AuthToken>(NotBound("Token generation"));

        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.FromException(NotBound("Token generation"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class UnboundSsoSignIn : ISsoSignIn
    {
        public Task SignInAsync(string profileName, CancellationToken cancellationToken) => Task.FromException(NotBound("SSO sign-in"));
    }

    private sealed class UnboundSchemaIntrospectorFactory : ISchemaIntrospectorFactory
    {
        public ISchemaIntrospector Create(ITokenSession session) => new UnboundSchemaIntrospector(session.Connection);
    }

    private sealed class UnboundSchemaIntrospector(ConnectionProfile connection) : ISchemaIntrospector
    {
        public ConnectionProfile Connection { get; } = connection;

        public Task<IReadOnlyList<SchemaSummary>> ListSchemasAsync(CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<SchemaSummary>>(NotBoundCatalogue());

        public Task<IReadOnlyList<TableSummary>> ListTablesAsync(string? schema, CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<TableSummary>>(NotBoundCatalogue());

        public Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken) =>
            Task.FromException<SchemaDetail>(NotBoundCatalogue());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static IntrospectionException NotBoundCatalogue() =>
            new(null, "Schema introspection is not bound in this build.", null, null);
    }

    private sealed class UnboundQueryExecutorFactory : IQueryExecutorFactory
    {
        public IQueryExecutor Create(ITokenSession session) => new UnboundQueryExecutor(session.Connection);
    }

    private sealed class UnboundQueryExecutor(ConnectionProfile connection) : IQueryExecutor
    {
        public ConnectionProfile Connection { get; } = connection;

        public Task<QueryBatchResult> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new QueryBatchResult(
                [],
                new QueryError(0, null, "Running queries is not bound in this build.", null, null, null, QueryErrorKind.Connection)));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
