using Stoat.Core.Execution;

namespace Stoat.Core.Tests.Execution;

public sealed class ConflictRetryTests
{
    private static StatementResult Done(int index) =>
        new(index, [], [], "UPDATE 1", 1, false, TimeSpan.FromMilliseconds(3), []);

    private static QueryError Conflict(int index) =>
        new(index, "40001", "change conflicts with another transaction, please retry: (OC000)", null, null, null, QueryErrorKind.Conflict);

    /// <summary>A request whose statement at <paramref name="failedAt"/> hit a conflict after the earlier ones completed.</summary>
    private static bool Safe(int failedAt, params string[] statements) =>
        ConflictRetry.IsSafeToRetry(
            new QueryRequest(statements),
            new QueryBatchResult([.. Enumerable.Range(0, failedAt).Select(Done)], Conflict(failedAt)));

    [Fact]
    public void A_single_statement_may_be_retried() =>
        Assert.True(Safe(0, "UPDATE sales.orders SET status = 'paid' WHERE id = 1"));

    [Fact]
    public void A_conflict_on_the_first_statement_of_a_batch_may_be_retried() =>
        Assert.True(Safe(0, "UPDATE sales.orders SET status = 'paid'", "DELETE FROM sales.carts"));

    [Fact]
    public void A_conflict_after_an_autocommit_write_may_not_be_retried() =>
        Assert.False(Safe(1, "INSERT INTO sales.audit VALUES (1)", "UPDATE sales.orders SET status = 'paid'"));

    [Fact]
    public void A_conflict_after_an_autocommit_read_or_set_may_not_be_retried()
    {
        Assert.False(Safe(1, "SELECT 1", "UPDATE sales.orders SET status = 'paid'"));
        Assert.False(Safe(1, "SET search_path = sales", "UPDATE orders SET status = 'paid'"));
    }

    [Fact]
    public void A_conflict_inside_one_explicit_transaction_may_be_retried()
    {
        Assert.True(Safe(3, "BEGIN", "UPDATE sales.orders SET status = 'paid'", "INSERT INTO sales.audit VALUES (1)", "COMMIT"));
        Assert.True(Safe(2, "START TRANSACTION", "UPDATE sales.orders SET status = 'paid'", "UPDATE sales.carts SET n = 0", "COMMIT"));
        Assert.True(Safe(2, "begin", "savepoint a", "UPDATE sales.orders SET status = 'paid'"));
    }

    [Fact]
    public void A_conflict_after_a_committed_transaction_may_not_be_retried()
    {
        Assert.False(Safe(3, "BEGIN", "UPDATE sales.orders SET status = 'paid'", "COMMIT", "UPDATE sales.carts SET n = 0"));
        Assert.False(Safe(5, "BEGIN", "UPDATE a SET n = 1", "END", "BEGIN", "UPDATE b SET n = 1", "COMMIT"));
    }

    [Fact]
    public void Statements_after_a_rollback_count_as_autocommit()
    {
        Assert.False(Safe(4, "BEGIN", "UPDATE a SET n = 1", "ROLLBACK", "UPDATE b SET n = 1", "UPDATE c SET n = 1"));
        Assert.False(Safe(5, "BEGIN", "SAVEPOINT s", "UPDATE a SET n = 1", "ROLLBACK TO SAVEPOINT s", "UPDATE b SET n = 1", "COMMIT"));

        // Nothing ran outside a transaction and the first one rolled back: nothing was committed.
        Assert.True(Safe(4, "BEGIN", "ROLLBACK", "BEGIN", "UPDATE b SET n = 1", "COMMIT"));
    }

    [Fact]
    public void Only_40001_conflicts_are_retried()
    {
        var request = new QueryRequest(["UPDATE a SET n = 1"]);
        Assert.False(ConflictRetry.IsSafeToRetry(request, new QueryBatchResult([Done(0)], null)));
        Assert.False(ConflictRetry.IsSafeToRetry(
            request,
            new QueryBatchResult([], new QueryError(0, "42601", "syntax error", null, null, 1, QueryErrorKind.Syntax))));
        Assert.False(ConflictRetry.IsSafeToRetry(
            request,
            new QueryBatchResult([], new QueryError(0, "40P01", "deadlock", null, null, null, QueryErrorKind.Conflict))));
    }

    [Fact]
    public void Explain_is_always_rolled_back_so_it_may_be_retried() =>
        Assert.True(ConflictRetry.IsSafeToRetry(
            new QueryRequest(["UPDATE a SET n = 1"], QueryMode.Explain),
            new QueryBatchResult([], Conflict(0))));

    [Fact]
    public void A_result_that_does_not_match_the_request_is_not_retried()
    {
        var request = new QueryRequest(["BEGIN", "UPDATE a SET n = 1", "COMMIT"]);
        Assert.False(ConflictRetry.IsSafeToRetry(request, new QueryBatchResult([Done(0)], Conflict(2))));
        Assert.False(ConflictRetry.IsSafeToRetry(request, new QueryBatchResult([Done(0), Done(1), Done(2)], Conflict(3))));
    }

    [Theory]
    [InlineData(1, 0.0, 100)]
    [InlineData(1, 0.999999, 200)]
    [InlineData(2, 0.0, 200)]
    [InlineData(3, 0.999999, 800)]
    [InlineData(10, 0.999999, 2000)]
    [InlineData(10, 0.0, 1000)]
    [InlineData(1, double.NaN, 100)]
    public void Backoff_doubles_with_jitter_and_is_capped(int attempt, double jitter, double expectedMs) =>
        Assert.Equal(expectedMs, ConflictRetry.Delay(attempt, jitter).TotalMilliseconds, 0);

    [Theory]
    [InlineData("CALL sales.settle_orders()")]
    [InlineData("call sales.settle_orders()")]
    [InlineData("DO $$ BEGIN UPDATE a SET n = 1; COMMIT; END $$")]
    [InlineData("EXECUTE settle(1)")]
    public void A_conflict_on_a_routine_outside_a_transaction_is_never_retried(string statement)
    {
        Assert.False(Safe(0, statement));
        Assert.False(Safe(0, statement, "SELECT 1"));
    }

    [Fact]
    public void A_conflict_on_a_routine_inside_an_explicit_transaction_may_be_retried()
    {
        // Inside a transaction block a procedure cannot commit, so the conflict rolled all of it back.
        Assert.True(Safe(1, "BEGIN", "CALL sales.settle_orders()", "COMMIT"));
        Assert.True(Safe(2, "START TRANSACTION", "UPDATE a SET n = 1", "DO $$ BEGIN PERFORM 1; END $$"));
        Assert.False(Safe(3, "BEGIN", "UPDATE a SET n = 1", "ROLLBACK", "CALL sales.settle_orders()"));
    }

    [Fact]
    public void Prepared_transaction_and_multi_statement_explain_are_not_retried()
    {
        Assert.False(Safe(3, "BEGIN", "UPDATE a SET n = 1", "PREPARE TRANSACTION 'tx1'", "COMMIT PREPARED 'tx1'"));
        Assert.False(ConflictRetry.IsSafeToRetry(
            new QueryRequest(["SELECT 1", "SELECT 2"], QueryMode.Explain),
            new QueryBatchResult([], Conflict(0))));
    }
}
