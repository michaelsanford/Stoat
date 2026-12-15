using Stoat.Core.Sql;

namespace Stoat.Core.Execution;

/// <summary>
/// When an optimistic-concurrency conflict (SQLSTATE 40001) may be retried automatically, and how long to wait first.
/// A retry re-runs the whole request, so it is allowed only when nothing the request did before the conflict was
/// committed: re-running must never repeat committed work.
/// </summary>
public static class ConflictRetry
{
    /// <summary>The wait before the first retry; each later retry doubles it.</summary>
    public static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>The longest wait before any retry.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether re-running <paramref name="request"/> after <paramref name="result"/> cannot repeat committed work. True
    /// only for a 40001 conflict where:
    /// <list type="bullet">
    /// <item>the request is an Explain (always rolled back), or</item>
    /// <item>the conflict hit the first statement, or</item>
    /// <item>every statement before the conflict ran inside one explicit transaction opened by <c>BEGIN</c> or
    /// <c>START TRANSACTION</c> and still open when the conflict came (including a conflict on its <c>COMMIT</c>), so
    /// the failure rolled all of it back.</item>
    /// </list>
    /// Any earlier statement that ran outside an explicit transaction (autocommit, even a read or <c>SET</c>), or any
    /// earlier <c>COMMIT</c> or <c>END</c>, rules a retry out. <c>ROLLBACK</c> and <c>ABORT</c> close the transaction,
    /// so statements after them count as autocommit; this also errs safe for <c>ROLLBACK TO SAVEPOINT</c>.
    /// A conflict on <c>CALL</c>, <c>DO</c> or <c>EXECUTE</c> outside an explicit transaction is never retried, even on
    /// the first statement: a procedure (or whatever a prepared statement runs) can commit part of its work before the
    /// conflict.
    /// </summary>
    public static bool IsSafeToRetry(QueryRequest request, QueryBatchResult result)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        if (result.Error is not { Kind: QueryErrorKind.Conflict, SqlState: "40001" } error)
        {
            return false;
        }

        if (request.Mode == QueryMode.Explain)
        {
            return request.Statements.Count == 1 && error.StatementIndex == 0;
        }

        var failed = error.StatementIndex;
        if (failed < 0 || failed >= request.Statements.Count || result.Completed.Count != failed)
        {
            return false;
        }

        var inTransaction = false;
        for (var i = 0; i < failed; i++)
        {
            var (kind, verb) = SqlStatements.Classify(request.Statements[i]);
            if (kind == StatementKind.Transaction)
            {
                switch (verb)
                {
                    case "BEGIN" or "START TRANSACTION":
                        inTransaction = true;
                        continue;
                    case "COMMIT" or "END" or "PREPARE TRANSACTION" or "COMMIT PREPARED" or "ROLLBACK PREPARED":
                        return false;
                    case "ROLLBACK" or "ABORT":
                        inTransaction = false;
                        continue;
                    default:
                        // SAVEPOINT and RELEASE: harmless inside a transaction, an autocommit no-op outside one.
                        break;
                }
            }

            if (!inTransaction)
            {
                return false;
            }
        }

        // Outside a transaction block a procedure can COMMIT internally, so the conflict may follow committed work.
        return inTransaction || !CanCommitInternally(request.Statements[failed]);
    }

    private static bool CanCommitInternally(string statement) =>
        SqlStatements.Classify(statement).Verb is "CALL" or "DO" or "EXECUTE";

    /// <summary>
    /// The wait before retry number <paramref name="attempt"/> (from 1): <see cref="BaseDelay"/> doubled per attempt,
    /// capped at <see cref="MaxDelay"/>, scaled by a jitter between half and all of it so concurrent clients spread out.
    /// </summary>
    /// <param name="attempt">The retry about to run, from 1.</param>
    /// <param name="jitter">A value in [0, 1), normally <see cref="Random.NextDouble"/>.</param>
    public static TimeSpan Delay(int attempt, double jitter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var full = Math.Min(BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 16)), MaxDelay.TotalMilliseconds);
        var clamped = double.IsFinite(jitter) ? Math.Clamp(jitter, 0, 1) : 0;
        var scale = 0.5 + (0.5 * clamped);
        return TimeSpan.FromMilliseconds(full * scale);
    }
}
