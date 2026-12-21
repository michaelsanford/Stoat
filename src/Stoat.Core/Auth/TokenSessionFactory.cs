using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Connections;

namespace Stoat.Core.Auth;

/// <summary>Creates a <see cref="TokenSession"/> (or <see cref="LocalPasswordSession"/>) per connection.</summary>
public sealed class TokenSessionFactory : ITokenSessionFactory
{
    private readonly IAuthTokenProvider _provider;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TokenSessionOptions _options;
    private readonly ILocalPasswordStore _localPasswords;
    private readonly PgPassResolver _pgPass;

    /// <summary>Creates a factory that builds <see cref="TokenSession"/> and <see cref="LocalPasswordSession"/> instances.</summary>
    /// <param name="provider">Generates tokens through the AWS SDK.</param>
    /// <param name="timeProvider">Clock and timers; <see cref="TimeProvider.System"/> when null.</param>
    /// <param name="logger">Lifecycle log; discarded when null.</param>
    /// <param name="options">Timing rules; <see cref="TokenSessionOptions.Default"/> when null.</param>
    /// <param name="localPasswords">In-memory password store for local PostgreSQL connections.</param>
    /// <param name="pgPass">Fallback resolver for <c>PGPASSWORD</c> and <c>.pgpass</c>.</param>
    public TokenSessionFactory(
        IAuthTokenProvider provider,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        TokenSessionOptions? options = null,
        ILocalPasswordStore? localPasswords = null,
        PgPassResolver? pgPass = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        options ??= TokenSessionOptions.Default;
        options.Validate();
        _provider = provider;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _options = options;
        _localPasswords = localPasswords ?? new InMemoryLocalPasswordStore();
        _pgPass = pgPass ?? PgPassResolver.Default;
    }

    public ITokenSession Create(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.IsLocalPostgres
            ? new LocalPasswordSession(connection, _localPasswords, _pgPass)
            : new TokenSession(connection, _provider, _time, _logger, _options);
    }
}
