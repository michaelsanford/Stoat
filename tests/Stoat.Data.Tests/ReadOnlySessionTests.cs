using Npgsql;
using Stoat.Data.Connections;

namespace Stoat.Data.Tests;

public sealed class ReadOnlySessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PostgresException Unsupported() => new("unsupported statement", "ERROR", "ERROR", "0A000");

    private static ReadOnlySession.ScalarExecutor Server(Func<string, string?> behaviour, List<string> log) =>
        (sql, _) =>
        {
            log.Add(sql);
            return Task.FromResult(behaviour(sql));
        };

    [Fact]
    public async Task SessionCharacteristicsVerified()
    {
        var log = new List<string>();

        var ok = await ReadOnlySession.TryEnableAsync(Server(sql => sql.StartsWith("SHOW", StringComparison.Ordinal) ? "on" : null, log), Ct);

        Assert.True(ok);
        Assert.Equal(["SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY", "SHOW transaction_read_only"], log);
    }

    [Fact]
    public async Task FallsBackToDefaultTransactionReadOnly()
    {
        var log = new List<string>();
        var enabled = false;

        var ok = await ReadOnlySession.TryEnableAsync(
            Server(
                sql =>
                {
                    if (sql.StartsWith("SET SESSION", StringComparison.Ordinal))
                    {
                        throw Unsupported();
                    }

                    if (sql.StartsWith("SET default", StringComparison.Ordinal))
                    {
                        enabled = true;
                    }

                    return enabled ? "on" : "off";
                },
                log),
            Ct);

        Assert.True(ok);
        Assert.Contains("SET default_transaction_read_only = on", log);
    }

    [Fact]
    public async Task SetAcceptedButNotEffectiveIsNotVerified()
    {
        var log = new List<string>();

        var ok = await ReadOnlySession.TryEnableAsync(Server(sql => sql.StartsWith("SHOW", StringComparison.Ordinal) ? "off" : null, log), Ct);

        Assert.False(ok);
    }

    [Fact]
    public async Task NothingSupportedIsNotVerified()
    {
        var log = new List<string>();

        var ok = await ReadOnlySession.TryEnableAsync(Server(_ => throw Unsupported(), log), Ct);

        Assert.False(ok);
    }

    [Fact]
    public async Task ShowUnsupportedFallsBackToCurrentSetting()
    {
        var log = new List<string>();

        var ok = await ReadOnlySession.TryEnableAsync(
            Server(sql => sql.StartsWith("SHOW", StringComparison.Ordinal) ? throw Unsupported() : sql.StartsWith("SELECT", StringComparison.Ordinal) ? "on" : null, log),
            Ct);

        Assert.True(ok);
        Assert.Contains("SELECT current_setting('transaction_read_only')", log);
    }

    [Fact]
    public async Task NetworkErrorsPropagate()
    {
        await Assert.ThrowsAsync<NpgsqlException>(() => ReadOnlySession.TryEnableAsync((_, _) => throw new NpgsqlException("broken"), Ct));
    }
}
