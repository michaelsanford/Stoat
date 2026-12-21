using Microsoft.Extensions.Logging;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Data.Connections;

/// <summary>
/// Builds Npgsql data sources for DSQL connections. TLS is always <c>sslmode=verify-full</c> against the operating
/// system's trust store; there is deliberately no way to weaken it. The token never appears in a connection string:
/// it is supplied per physical connection through Npgsql's password provider.
/// </summary>
public sealed class DsqlDataSourceFactory
{
    /// <summary>DSQL's PostgreSQL port.</summary>
    public const int Port = 5432;

    /// <summary>Application name reported to the server.</summary>
    public const string ApplicationName = "Stoat";

    /// <summary>
    /// Maximum life of a pooled physical connection: comfortably under DSQL's 60-minute connection cap, so a connection
    /// is retired by the pool before the server closes it.
    /// </summary>
    public static readonly TimeSpan MaxConnectionLifetime = TimeSpan.FromMinutes(55);

    /// <summary>Time allowed to establish a connection (TCP, TLS and authentication).</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Default per-command timeout; individual commands may override it.</summary>
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);

    private const int MaxPoolSize = 10;
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);

    private readonly ILoggerFactory _loggerFactory;

    public DsqlDataSourceFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _loggerFactory = loggerFactory;
    }

    /// <summary>Creates a pooled data source for the session's connection. Opens nothing until first use.</summary>
    public DsqlDataSource Create(ITokenSession tokenSession)
    {
        ArgumentNullException.ThrowIfNull(tokenSession);
        var settings = CreateSettings(tokenSession.Connection, pooling: true);
        return new DsqlDataSource(tokenSession, settings, _loggerFactory.CreateLogger<DsqlDataSource>());
    }

    /// <summary>
    /// The connection settings for a DSQL or local PostgreSQL connection. Never contains a password.
    /// DSQL always uses <see cref="SslMode.VerifyFull"/> with certificate revocation checking; local PostgreSQL
    /// uses <see cref="SslMode.Prefer"/> and only allows loopback or private/Docker hosts.
    /// </summary>
    /// <exception cref="ArgumentException">Required metadata is missing, or host/region/port is invalid.</exception>
    internal static NpgsqlConnectionStringBuilder CreateSettings(ConnectionProfile connection, bool pooling)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.IsLocalPostgres)
        {
            return CreateLocalSettings(connection, pooling);
        }

        if (string.IsNullOrWhiteSpace(connection.DbUser))
        {
            throw new ArgumentException("A custom database role needs a role name.", nameof(connection));
        }

        ValidateHostAndRegion(connection.Host, connection.Region);
        NpgsqlSwitches.EnsureSqlRewritingDisabled();

        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = connection.Host,
            Port = Port,
            Database = ConnectionProfile.DefaultDatabase,
            Username = connection.DbUser,
            ApplicationName = ApplicationName,
            Timeout = (int)ConnectTimeout.TotalSeconds,
            CommandTimeout = (int)DefaultCommandTimeout.TotalSeconds,
            KeepAlive = (int)KeepAlive.TotalSeconds,
            Pooling = pooling,
            // Aurora DSQL rejects Npgsql's pool reset (DISCARD ALL -> SQLSTATE 0A000, verified 2026-12-06).
            NoResetOnClose = true,
            IncludeErrorDetail = false,
            LogParameters = false,
            PersistSecurityInfo = false,
            Enlist = false,
        };

        if (pooling)
        {
            settings.MinPoolSize = 0;
            settings.MaxPoolSize = MaxPoolSize;
            settings.ConnectionLifetime = (int)MaxConnectionLifetime.TotalSeconds;
            settings.ConnectionIdleLifetime = (int)IdleLifetime.TotalSeconds;
        }

        // Last, so nothing above can override it.
        settings.SslMode = SslMode.VerifyFull;
        settings.CheckCertificateRevocation = true;
        return settings;
    }

    private static NpgsqlConnectionStringBuilder CreateLocalSettings(ConnectionProfile connection, bool pooling)
    {
        if (string.IsNullOrWhiteSpace(connection.DbUser))
        {
            throw new ArgumentException("A local PostgreSQL connection needs a username.", nameof(connection));
        }

        if (string.IsNullOrWhiteSpace(connection.EffectiveDatabase))
        {
            throw new ArgumentException("A local PostgreSQL connection needs a database name.", nameof(connection));
        }

        if (connection.EffectivePort is < 1 or > ConnectionValidator.MaxPort)
        {
            throw new ArgumentException("Port must be between 1 and 65535.", nameof(connection));
        }

        ValidateLocalHost(connection.Host);
        NpgsqlSwitches.EnsureSqlRewritingDisabled();

        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = connection.Host,
            Port = connection.EffectivePort,
            Database = connection.EffectiveDatabase,
            Username = connection.DbUser,
            ApplicationName = ApplicationName,
            Timeout = (int)ConnectTimeout.TotalSeconds,
            CommandTimeout = (int)DefaultCommandTimeout.TotalSeconds,
            KeepAlive = (int)KeepAlive.TotalSeconds,
            Pooling = pooling,
            // Keep session-level read-only intact when pooling; allow DISCARD ALL on writable local servers.
            NoResetOnClose = connection.ReadOnly,
            IncludeErrorDetail = false,
            LogParameters = false,
            PersistSecurityInfo = false,
            Enlist = false,
        };

        if (pooling)
        {
            settings.MinPoolSize = 0;
            settings.MaxPoolSize = MaxPoolSize;
            settings.ConnectionLifetime = (int)MaxConnectionLifetime.TotalSeconds;
            settings.ConnectionIdleLifetime = (int)IdleLifetime.TotalSeconds;
        }

        // Last, so nothing above can override it.
        settings.SslMode = SslMode.Prefer;
        return settings;
    }

    internal static void ValidateLocalHost(string host)
    {
        if (!ConnectionValidator.IsLocalOrPrivateHost(host))
        {
            throw new ArgumentException("Local PostgreSQL host must be localhost, a Docker/local hostname (.localhost, .local, .internal) or a private IP address.", nameof(host));
        }
    }

    internal static void ValidateHostAndRegion(string host, string region)
    {
        if (string.IsNullOrWhiteSpace(region) || region.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            throw new ArgumentException("Connection region is missing or invalid.", nameof(region));
        }

        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            throw new ArgumentException("Connection host is missing or too long.", nameof(host));
        }

        foreach (var ch in host)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is ',' or ':' or '/' or '\\')
            {
                throw new ArgumentException("Connection host must be a single host name without port, path or multiple hosts.", nameof(host));
            }
        }

        // The auth token is presented to this host: only ever an Aurora DSQL endpoint in the connection's region.
        if (!ConnectionValidator.IsDsqlHost(host, region))
        {
            throw new ArgumentException($"Connection host is not an Aurora DSQL endpoint in {region}.", nameof(host));
        }
    }
}
