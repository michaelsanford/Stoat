namespace Stoat.Core.Connections;

/// <summary>What kind of database a saved connection targets.</summary>
public enum ConnectionKind
{
    /// <summary>AWS Aurora DSQL, authenticated with short-lived IAM tokens over verified TLS.</summary>
    Dsql,

    /// <summary>A local or Docker PostgreSQL server on loopback or a private network.</summary>
    LocalPostgres,
}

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
/// A saved connection. Metadata only: it references an AWS profile by name (for DSQL) or host/port/database/username
/// (for local PostgreSQL) and never holds credentials, passwords or tokens. Persisted as JSON in the platform app-data
/// folder.
/// </summary>
public sealed record ConnectionProfile
{
    public const string AdminRole = "admin";
    public const string DefaultDatabase = "postgres";
    public const int DefaultPort = 5432;
    public const string DefaultLocalHost = "localhost";
    public const string DefaultLocalUser = "postgres";

    /// <summary>Default auth token lifetime (spec: 15 minutes).</summary>
    public static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Maximum auth token lifetime DSQL accepts (one week).</summary>
    public static readonly TimeSpan MaxTokenLifetime = TimeSpan.FromDays(7);

    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required EnvironmentKind Environment { get; init; }

    public ConnectionKind Kind { get; init; } = ConnectionKind.Dsql;

    public string AwsProfile { get; init; } = string.Empty;

    public string Region { get; init; } = string.Empty;

    public string ClusterId { get; init; } = string.Empty;

    /// <summary>
    /// For DSQL: endpoint host reported by <c>GetCluster</c> (when absent, derived from id and region).
    /// For local PostgreSQL: the host name or private IP address.
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>TCP port for local PostgreSQL connections. DSQL always uses <see cref="DefaultPort"/>.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>Database name for local PostgreSQL connections. DSQL always uses <see cref="DefaultDatabase"/>.</summary>
    public string Database { get; init; } = DefaultDatabase;

    /// <summary>Database user name for local PostgreSQL connections.</summary>
    public string? Username { get; init; }

    public DbRoleKind RoleKind { get; init; } = DbRoleKind.Admin;

    /// <summary>The custom role name when <see cref="RoleKind"/> is <see cref="DbRoleKind.Custom"/>.</summary>
    public string? CustomRole { get; init; }

    public TimeSpan TokenLifetime { get; init; } = DefaultTokenLifetime;

    /// <summary>Open sessions read-only. Defaults on for PROD.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Require typed connection-name confirmation for DML and DDL. Defaults on for PROD.</summary>
    public bool ConfirmWrites { get; init; }

    /// <summary>Start AWS SSO sign-in automatically when activating this connection with an expired session. Defaults on for DSQL.</summary>
    public bool AutoSsoSignIn { get; init; } = true;

    /// <summary>True when this connection targets a local or Docker PostgreSQL server.</summary>
    public bool IsLocalPostgres => Kind == ConnectionKind.LocalPostgres;

    /// <summary>The TCP port to connect to.</summary>
    public int EffectivePort => IsLocalPostgres ? Port : DefaultPort;

    /// <summary>The database name to connect to.</summary>
    public string EffectiveDatabase => IsLocalPostgres && !string.IsNullOrWhiteSpace(Database) ? Database : DefaultDatabase;

    /// <summary>The host to connect to.</summary>
    public string Host => IsLocalPostgres
        ? Endpoint ?? string.Empty
        : string.IsNullOrWhiteSpace(Endpoint) ? DeriveEndpoint(ClusterId, Region) : Endpoint!;

    /// <summary>The PostgreSQL user name.</summary>
    public string DbUser => IsLocalPostgres
        ? Username ?? string.Empty
        : RoleKind == DbRoleKind.Admin ? AdminRole : CustomRole ?? string.Empty;

    /// <summary>DSQL public endpoint for a cluster: <c>{id}.dsql.{region}.on.aws</c>.</summary>
    public static string DeriveEndpoint(string clusterId, string region) => $"{clusterId}.dsql.{region}.on.aws";

    /// <summary>A new DSQL connection with the safety defaults for an environment applied.</summary>
    public static ConnectionProfile CreateDefault(EnvironmentKind environment, string awsProfile, string region, string clusterId, string name) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Environment = environment,
            Kind = ConnectionKind.Dsql,
            AwsProfile = awsProfile,
            Region = region,
            ClusterId = clusterId,
            ReadOnly = environment == EnvironmentKind.Prod,
            ConfirmWrites = environment == EnvironmentKind.Prod,
        };

    /// <summary>A new local PostgreSQL connection with the safety defaults for an environment applied.</summary>
    public static ConnectionProfile CreateLocalPostgres(
        EnvironmentKind environment,
        string host,
        int port,
        string database,
        string username,
        string name) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Environment = environment,
            Kind = ConnectionKind.LocalPostgres,
            Endpoint = host,
            Port = port,
            Database = database,
            Username = username,
            ReadOnly = environment == EnvironmentKind.Prod,
            ConfirmWrites = environment == EnvironmentKind.Prod,
            AutoSsoSignIn = false,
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

/// <summary>Tests a connection end to end: credentials/password, TLS connect, <c>SELECT 1</c>.</summary>
public interface IConnectionTester
{
    Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken);

    /// <summary>Tests a connection using an optional session password (local PostgreSQL only; never persisted).</summary>
    Task<ConnectionTestResult> TestAsync(
        ConnectionProfile connection,
        string? password,
        IProgress<ConnectionTestStage>? progress,
        CancellationToken cancellationToken) =>
        TestAsync(connection, progress, cancellationToken);
}
