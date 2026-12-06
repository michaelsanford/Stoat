using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Execution;
using Stoat.Data.Connections;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Execution;

public sealed class DsqlQueryExecutorValidationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Execute_rejects_statements_containing_semicolons()
    {
        var profile = Profiles.Create(readOnly: true);
        await using var dataSource = new DsqlDataSourceFactory(NullLoggerFactory.Instance).Create(new FakeTokenSession(profile));
        await using var executor = new DsqlQueryExecutor(dataSource, NullLogger.Instance);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            executor.ExecuteAsync(new QueryRequest(["SELECT 1; DELETE FROM orders"], QueryMode.Explain), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            executor.ExecuteAsync(new QueryRequest(["SELECT 1; SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE"]), Ct));
    }
}
