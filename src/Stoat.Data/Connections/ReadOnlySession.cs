using Npgsql;

namespace Stoat.Data.Connections;

/// <summary>
/// Puts a PostgreSQL session into read-only mode and verifies it. Aurora DSQL documents only the per-transaction
/// form (<c>START TRANSACTION READ ONLY</c>); whether it honours the session-level forms is not confirmed, so every
/// attempt is verified with <c>SHOW transaction_read_only</c> and anything short of "on" counts as unsupported.
/// </summary>
internal static class ReadOnlySession
{
    /// <summary>Statements tried in order to make every later transaction in the session read-only.</summary>
    internal static readonly IReadOnlyList<string> EnableStatements =
    [
        "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY",
        "SET default_transaction_read_only = on",
    ];

    /// <summary>Statements tried in order to read the effective setting back.</summary>
    internal static readonly IReadOnlyList<string> VerifyStatements =
    [
        "SHOW transaction_read_only",
        "SELECT current_setting('transaction_read_only')",
    ];

    /// <summary>Runs a statement and returns the first column of the first row as text, or null.</summary>
    internal delegate Task<string?> ScalarExecutor(string sql, CancellationToken cancellationToken);

    /// <summary>Tries to make the session read-only on an open connection. True only when verified.</summary>
    /// <remarks>Server errors (unsupported statement) yield false. Network errors and cancellation propagate.</remarks>
    public static Task<bool> TryEnableAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        TryEnableAsync(
            async (sql, ct) =>
            {
                await using var command = new NpgsqlCommand(sql, connection);
                var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result is null or DBNull ? null : Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture);
            },
            cancellationToken);

    internal static async Task<bool> TryEnableAsync(ScalarExecutor execute, CancellationToken cancellationToken)
    {
        foreach (var statement in EnableStatements)
        {
            try
            {
                await execute(statement, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException)
            {
                continue;
            }

            if (await IsReadOnlyAsync(execute, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Checks whether the connection currently has <c>transaction_read_only = on</c>.</summary>
    public static Task<bool> IsReadOnlyAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        IsReadOnlyAsync(
            async (sql, ct) =>
            {
                await using var command = new NpgsqlCommand(sql, connection);
                var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result is null or DBNull ? null : Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture);
            },
            cancellationToken);

    private static async Task<bool> IsReadOnlyAsync(ScalarExecutor execute, CancellationToken cancellationToken)
    {
        foreach (var statement in VerifyStatements)
        {
            try
            {
                var value = await execute(statement, cancellationToken).ConfigureAwait(false);
                return string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
            }
            catch (PostgresException)
            {
                // Try the next way of reading it.
            }
        }

        return false;
    }
}
