using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Data.Auth;
using Stoat.Data.Aws;
using Stoat.Data.Schema;
using Stoat.Data.Tests.Integration;

namespace Stoat.Data.Tests.Schema;

/// <summary>
/// Read-only introspection against a real Aurora DSQL cluster, gated like <see cref="DsqlClusterIntegrationTests"/>:
/// they run only when <c>STOAT_IT_CLUSTER=&lt;profile&gt;:&lt;region&gt;:&lt;clusterId&gt;</c> is set and report as
/// skipped otherwise. They only read the catalogue; nothing is created or altered. Their output records which catalogue
/// features the cluster supports (look for "degraded" and "foreign keys" in the log of each test).
/// </summary>
public sealed class DsqlSchemaIntrospectorIntegrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Write(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    private static ConnectionProfile Connection()
    {
        var value = Environment.GetEnvironmentVariable(DsqlClusterIntegrationTests.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            Assert.Skip($"{DsqlClusterIntegrationTests.EnvironmentVariable} is not set (format <profile>:<region>:<clusterId>).");
        }

        var parts = value.Split(':', StringSplitOptions.TrimEntries);
        Assert.True(parts.Length == 3 && parts.All(p => p.Length > 0), $"{DsqlClusterIntegrationTests.EnvironmentVariable} must be <profile>:<region>:<clusterId>.");
        return ConnectionProfile.CreateDefault(EnvironmentKind.Dev, parts[0], parts[1], parts[2], "integration") with { ReadOnly = true };
    }

    private ISchemaIntrospector Create(ConnectionProfile connection)
    {
        var resolver = new AwsCredentialResolver(NullLogger<AwsCredentialResolver>.Instance);
        var tokens = new DsqlAuthTokenProvider(resolver, TimeProvider.System, NullLogger<DsqlAuthTokenProvider>.Instance);
        var logs = new ListLoggerFactory();
        Logs = logs;
        return new DsqlSchemaIntrospectorFactory(logs).Create(new DirectTokenSession(connection, tokens));
    }

    private ListLoggerFactory? Logs { get; set; }

    private void WriteLogs()
    {
        foreach (var line in Logs?.Lines ?? [])
        {
            Write($"log: {line}");
        }
    }

    [Fact]
    public async Task ListsSchemasIncludingPublic()
    {
        await using var introspector = Create(Connection());

        var schemas = await introspector.ListSchemasAsync(Ct);

        foreach (var schema in schemas)
        {
            Write($"{schema.Name} tables={schema.TableCount} usage={schema.HasUsage}");
        }

        WriteLogs();
        Assert.Contains(schemas, s => s.Name == "public");
        Assert.DoesNotContain(schemas, s => CatalogMapper.IsSystemSchema(s.Name));
    }

    [Fact]
    public async Task ListsTablesInEverySchema()
    {
        await using var introspector = Create(Connection());

        var tables = await introspector.ListTablesAsync(null, Ct);

        foreach (var table in tables)
        {
            Write($"{table.QualifiedName} {table.Kind} rows~{table.RowEstimate?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}");
        }

        WriteLogs();
        Assert.Equal(tables.OrderBy(t => t.Schema, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal), tables);
        Assert.All(tables, t => Assert.False(CatalogMapper.IsSystemSchema(t.Schema)));
        Assert.All(tables.Where(t => t.Kind == TableKind.View), t => Assert.Null(t.RowEstimate));
    }

    [Fact]
    public async Task ReadsThePublicSchema()
    {
        await using var introspector = Create(Connection());

        var publicTables = await introspector.ListTablesAsync("public", Ct);
        var detail = await introspector.GetSchemaDetailAsync("public", Ct);

        WriteDetail(detail);
        WriteLogs();
        Assert.Equal("public", detail.Schema);
        Assert.Equal(publicTables.Select(t => t.Name).Order(StringComparer.Ordinal), detail.Tables.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReadsEverySchemaOrReportsPermissionDenied()
    {
        await using var introspector = Create(Connection());

        foreach (var schema in await introspector.ListSchemasAsync(Ct))
        {
            try
            {
                WriteDetail(await introspector.GetSchemaDetailAsync(schema.Name, Ct));
            }
            catch (IntrospectionException ex) when (ex.IsPermissionDenied)
            {
                Write($"{schema.Name}: {ex.Code} {ex.Message} ({ex.Hint})");
                Assert.False(schema.HasUsage, "Permission denied on a schema reported as usable.");
            }
        }

        WriteLogs();
    }

    [Fact]
    public async Task MissingSchemaIsInvalidSchemaName()
    {
        await using var introspector = Create(Connection());

        var ex = await Assert.ThrowsAsync<IntrospectionException>(() => introspector.GetSchemaDetailAsync($"stoat_missing_{Guid.NewGuid():N}", Ct));

        Assert.Equal("3F000", ex.SqlState);
    }

    private static void WriteDetail(SchemaDetail detail)
    {
        foreach (var (table, info) in detail.Tables.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            Write($"{detail.Schema}.{table}");
            foreach (var c in info.Columns)
            {
                var flags = string.Join(' ', new[] { c.IsPrimaryKey ? "PK" : null, c.IsUnique ? "UQ" : null, c.IsNullable ? null : "NOT NULL", c.ForeignKey is { } fk ? $"FK->{fk}" : null }.OfType<string>());
                Write($"  {c.Ordinal} {c.Name} {c.DataType} {flags}");
            }

            foreach (var i in info.Indexes)
            {
                Write($"  index {i.Name}: {i.Definition}{(i.IsPrimary ? " primary" : i.IsUnique ? " unique" : string.Empty)}");
            }
        }
    }

    /// <summary>A minimal token session: a fresh token per request, no background refresh.</summary>
    private sealed class DirectTokenSession(ConnectionProfile connection, IAuthTokenProvider tokens) : ITokenSession
    {
        public ConnectionProfile Connection { get; } = connection;

        public TokenStatus Status => new(TokenState.None, null, null);

        public event EventHandler<TokenStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) => tokens.GenerateAsync(Connection, cancellationToken);

        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Collects formatted log lines so the test output shows degraded queries and missing foreign keys.</summary>
    private sealed class ListLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory
    {
        private readonly ListLogger<object> _logger = new();

        public IEnumerable<string> Lines => _logger.Entries.Select(e => e.Message);

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => _logger;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
