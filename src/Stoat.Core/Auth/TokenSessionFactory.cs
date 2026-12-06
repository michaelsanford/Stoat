using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Connections;

namespace Stoat.Core.Auth;

/// <summary>Creates a <see cref="TokenSession"/> per connection, sharing one provider, clock, logger and options.</summary>
public sealed class TokenSessionFactory : ITokenSessionFactory
{
    private readonly IAuthTokenProvider _provider;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TokenSessionOptions _options;

    /// <summary>Creates a factory that builds <see cref="TokenSession"/> instances.</summary>
    /// <param name="provider">Generates tokens through the AWS SDK.</param>
    /// <param name="timeProvider">Clock and timers; <see cref="TimeProvider.System"/> when null.</param>
    /// <param name="logger">Lifecycle log; discarded when null.</param>
    /// <param name="options">Timing rules; <see cref="TokenSessionOptions.Default"/> when null.</param>
    public TokenSessionFactory(
        IAuthTokenProvider provider,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        TokenSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        options ??= TokenSessionOptions.Default;
        options.Validate();
        _provider = provider;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _options = options;
    }

    public ITokenSession Create(ConnectionProfile connection) => new TokenSession(connection, _provider, _time, _logger, _options);
}
