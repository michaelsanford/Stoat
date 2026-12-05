using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Core.Execution;
using Stoat.Data.Connections;

namespace Stoat.Data.Execution;

/// <summary>
/// Creates a <see cref="DsqlQueryExecutor"/> per token session. Each executor owns a pooled data source built by
/// <see cref="DsqlDataSourceFactory"/> (TLS <c>verify-full</c>, token per physical connection, read-only session set up
/// when the connection asks for it) and disposes it; the session stays with the caller.
/// </summary>
public sealed class DsqlQueryExecutorFactory : IQueryExecutorFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly DsqlDataSourceFactory _dataSources;

    public DsqlQueryExecutorFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _loggerFactory = loggerFactory;
        _dataSources = new DsqlDataSourceFactory(loggerFactory);
    }

    /// <inheritdoc />
    public IQueryExecutor Create(ITokenSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new DsqlQueryExecutor(_dataSources.Create(session), _loggerFactory.CreateLogger<DsqlQueryExecutor>());
    }
}
