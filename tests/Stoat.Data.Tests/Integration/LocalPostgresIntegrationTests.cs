using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Execution;
using Stoat.Data.Schema;

namespace Stoat.Data.Tests.Integration;

/// <summary>
/// Opt-in integration tests against a local (Docker) PostgreSQL server.
/// Set <c>STOAT_IT_LOCAL_PG</c> to <c>host:port:database:user[:password]</c> to run.
/// </summary>
public sealed class LocalPostgresIntegrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (ConnectionProfile Profile, string? Password)? ParseTarget()
    {
        var raw = Environment.GetEnvironmentVariable("STOAT_IT_LOCAL_PG");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split(':', 5);
        if (parts.Length < 4 || !int.TryParse(parts[1], out var port))
        {
            throw new InvalidOperationException("STOAT_IT_LOCAL_PG must be host:port:database:user[:password].");
        }

        var profile = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, parts[0], port, parts[2], parts[3], "local-it");
        var password = parts.Length == 5 ? parts[4] : null;
        return (profile, password);
    }

    [Fact]
    public async Task ConnectsIntrospectsAndExecutesQueryOnLocalPostgres()
    {
        if (ParseTarget() is not { } target)
        {
            Assert.Skip("STOAT_IT_LOCAL_PG is not set.");
            return;
        }

        var (profile, password) = target;
        var passwords = new InMemoryLocalPasswordStore();
        passwords.SetPassword(profile.Id, password);
        await using var session = new LocalPasswordSession(profile, passwords, PgPassResolver.Default);

        await using var introspector = new DsqlSchemaIntrospectorFactory(NullLoggerFactory.Instance).Create(session);
        var schemas = await introspector.ListSchemasAsync(Ct);
        Assert.NotEmpty(schemas);

        await using var executor = new DsqlQueryExecutorFactory(NullLoggerFactory.Instance).Create(session);
        var batch = await executor.ExecuteAsync(new Core.Execution.QueryRequest(["SELECT 1 AS n"]), Ct);
        Assert.True(batch.Succeeded, batch.Error?.Message);
        Assert.Single(batch.Completed[0].Rows);
    }
}
