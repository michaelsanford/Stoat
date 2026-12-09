namespace Stoat.Core.Connections;

/// <summary>Deployment environment of a saved connection. Drives the PROD / STG / DEV badge and accent.</summary>
public enum EnvironmentKind
{
    Dev,
    Staging,
    Prod,
}

/// <summary>Which database role the connection uses.</summary>
public enum DbRoleKind
{
    /// <summary>The <c>admin</c> role; the token needs <c>dsql:DbConnectAdmin</c>.</summary>
    Admin,

    /// <summary>A custom PostgreSQL role mapped to IAM; the token needs <c>dsql:DbConnect</c>.</summary>
    Custom,
}

/// <summary>
/// A saved connection. Metadata only: it references an AWS profile by name and never holds credentials
/// or tokens. Persisted as JSON in the platform app-data folder.
/// </summary>
public sealed record ConnectionProfile
{
    public const string AdminRole = "admin";
    public const string DefaultDatabase = "postgres";

    /// <summary>Default auth token lifetime (spec: 15 minutes).</summary>
    public static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Maximum auth token lifetime DSQL accepts (one week).</summary>
    public static readonly TimeSpan MaxTokenLifetime = TimeSpan.FromDays(7);

    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required EnvironmentKind Environment { get; init; }

    public required string AwsProfile { get; init; }

    public required string Region { get; init; }

    public required string ClusterId { get; init; }

    /// <summary>Endpoint host reported by <c>GetCluster</c>; when absent, derived from id and region.</summary>
    public string? Endpoint { get; init; }

    public DbRoleKind RoleKind { get; init; } = DbRoleKind.Admin;

    /// <summary>The custom role name when <see cref="RoleKind"/> is <see cref="DbRoleKind.Custom"/>.</summary>
    public string? CustomRole { get; init; }

    public TimeSpan TokenLifetime { get; init; } = DefaultTokenLifetime;

    /// <summary>Open sessions read-only. Defaults on for PROD.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Require typed cluster-name confirmation for DML and DDL. Defaults on for PROD.</summary>
    public bool ConfirmWrites { get; init; }

    /// <summary>Start AWS SSO sign-in automatically when activating this connection with an expired session. Defaults on.</summary>
    public bool AutoSsoSignIn { get; init; } = true;

    /// <summary>The host to connect to.</summary>
    public string Host => string.IsNullOrWhiteSpace(Endpoint) ? DeriveEndpoint(ClusterId, Region) : Endpoint!;

    /// <summary>The PostgreSQL user name.</summary>
    public string DbUser => RoleKind == DbRoleKind.Admin ? AdminRole : CustomRole ?? string.Empty;

    /// <summary>DSQL public endpoint for a cluster: <c>{id}.dsql.{region}.on.aws</c>.</summary>
    public static string DeriveEndpoint(string clusterId, string region) => $"{clusterId}.dsql.{region}.on.aws";

    /// <summary>A new connection with the safety defaults for an environment applied.</summary>
    public static ConnectionProfile CreateDefault(EnvironmentKind environment, string awsProfile, string region, string clusterId, string name) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Environment = environment,
            AwsProfile = awsProfile,
            Region = region,
            ClusterId = clusterId,
            ReadOnly = environment == EnvironmentKind.Prod,
            ConfirmWrites = environment == EnvironmentKind.Prod,
        };
}

/// <summary>Persists saved connections. Implementations never write secrets.</summary>
public interface IConnectionStore
{
    Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(IReadOnlyList<ConnectionProfile> connections, CancellationToken cancellationToken = default);
}

/// <summary>A field-level validation error for the connection form.</summary>
public sealed record FieldError(string Field, string Message);

/// <summary>Stage reported while testing a connection, for inline progress.</summary>
public enum ConnectionTestStage
{
    ResolvingCredentials,
    GeneratingToken,
    Connecting,
    Querying,
}

/// <summary>Outcome of "Test connection". On failure, <see cref="Code"/> names the real thing (SQLSTATE, IAM action, SDK error code).</summary>
public sealed record ConnectionTestResult(
    bool Success,
    TimeSpan? Latency,
    string? Code,
    string? Message,
    string? Hint,
    string? ServerVersion = null,
    bool? SessionReadOnlyVerified = null);

/// <summary>Tests a connection end to end: credentials, token, TLS connect, <c>SELECT 1</c>.</summary>
public interface IConnectionTester
{
    Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken);
}
