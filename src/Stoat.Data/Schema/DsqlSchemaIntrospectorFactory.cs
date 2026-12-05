using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Core.Schema;
using Stoat.Data.Connections;

namespace Stoat.Data.Schema;

/// <summary>
/// Creates a <see cref="DsqlSchemaIntrospector"/> per token session. Each introspector owns a pooled data source built
/// by <see cref="DsqlDataSourceFactory"/> (TLS <c>verify-full</c>, token per physical connection) and disposes it; the
/// session stays with the caller.
/// </summary>
public sealed class DsqlSchemaIntrospectorFactory : ISchemaIntrospectorFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly DsqlDataSourceFactory _dataSources;

    public DsqlSchemaIntrospectorFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _loggerFactory = loggerFactory;
        _dataSources = new DsqlDataSourceFactory(loggerFactory);
    }

    /// <inheritdoc />
    public ISchemaIntrospector Create(ITokenSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new DsqlSchemaIntrospector(_dataSources.Create(session), _loggerFactory.CreateLogger<DsqlSchemaIntrospector>());
    }
}
