using Stoat.Core.Sql;

namespace Stoat.Core.Tests.Sql;

public sealed class SqlStatementShapeTests
{
    [Theory]
    [InlineData("BEGIN")]
    [InlineData("begin transaction")]
    [InlineData("START TRANSACTION READ ONLY")]
    [InlineData("COMMIT")]
    [InlineData("end")]
    [InlineData("ROLLBACK TO SAVEPOINT a")]
    [InlineData("abort")]
    [InlineData("SAVEPOINT a")]
    [InlineData("RELEASE SAVEPOINT a")]
    [InlineData("  -- leading comment\n /* block */ commit")]
    public void DetectsTransactionControl(string statement) => Assert.True(SqlStatementShape.IsTransactionControl(statement));

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT 'BEGIN'")]
    [InlineData("-- BEGIN\nSELECT 1")]
    [InlineData("\"begin\"")]
    [InlineData("UPDATE acme_orders SET status = 'end'")]
    [InlineData("")]
    public void IgnoresOtherStatements(string statement) => Assert.False(SqlStatementShape.IsTransactionControl(statement));

    [Theory]
    [InlineData("SET TRANSACTION READ WRITE")]
    [InlineData("set session characteristics as transaction read write")]
    [InlineData("SET default_transaction_read_only = off")]
    [InlineData("SET transaction_read_only TO off")]
    [InlineData("RESET ALL")]
    [InlineData("RESET default_transaction_read_only")]
    [InlineData("DISCARD ALL")]
    [InlineData("BEGIN READ WRITE")]
    [InlineData("START TRANSACTION ISOLATION LEVEL REPEATABLE READ, READ WRITE")]
    [InlineData("SELECT set_config('default_transaction_read_only', 'off', false)")]
    [InlineData("UPDATE pg_settings SET setting = 'off' WHERE name = 'transaction_read_only'")]
    [InlineData("SET U&\"default_transaction_read_onl\\0079\" = off")]
    [InlineData("UPDATE pg_settings SET setting = 'off' WHERE name LIKE 'default_transaction_read_onl%'")]
    [InlineData("SELECT 1; SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE")]
    public void DetectsReadOnlyEscapes(string statement) => Assert.True(SqlStatementShape.CouldLeaveReadOnly(statement));

    [Fact]
    public void SessionStateAlterationDetectionCoversDynamicStatements()
    {
        Assert.True(SqlStatementShape.MayAlterSessionState("DO $$ BEGIN PERFORM 1; END $$"));
        Assert.True(SqlStatementShape.MayAlterSessionState("CALL p()"));
        Assert.True(SqlStatementShape.MayAlterSessionState("EXECUTE p('x')"));
        Assert.True(SqlStatementShape.MayAlterSessionState("SELECT set_config('default_transaction_read_only', 'off', false)"));
        Assert.False(SqlStatementShape.MayAlterSessionState("SELECT 1"));
        Assert.True(SqlStatementShape.IsTransactionControl("PREPARE TRANSACTION 'tx1'"));
        Assert.True(SqlStatementShape.HasSemicolon("SELECT 1; DELETE FROM t"));
        Assert.False(SqlStatementShape.HasSemicolon("SELECT ';'"));
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SET search_path = acme")]
    [InlineData("BEGIN")]
    [InlineData("START TRANSACTION READ ONLY")]
    [InlineData("SHOW transaction_isolation")]
    [InlineData("SHOW transaction_read_only")]
    [InlineData("SELECT current_setting('transaction_read_only')")]
    [InlineData("DISCARD PLANS")]
    [InlineData("-- comment only")]
    [InlineData("")]
    public void AllowsHarmlessStatements(string statement) => Assert.False(SqlStatementShape.CouldLeaveReadOnly(statement));

    [Theory]
    [InlineData("DELETE FROM pg_settings WHERE name = 'transaction_read_only'")]
    [InlineData("SET \"transaction_read_only\" = off")]
    public void DetectsAdditionalReadOnlyEscapes(string statement) => Assert.True(SqlStatementShape.CouldLeaveReadOnly(statement));


    [Theory]
    [InlineData("SELECT * FROM generate_series(1, 100000)", true)]
    [InlineData("values (1), (2)", true)]
    [InlineData("TABLE acme_orders", true)]
    [InlineData("WITH t AS (SELECT 1) SELECT * FROM t", true)]
    [InlineData("SHOW ALL", true)]
    [InlineData("WITH d AS (DELETE FROM acme_orders RETURNING *) SELECT * FROM d", false)]
    [InlineData("SELECT * INTO acme_copy FROM acme_orders", false)]
    [InlineData("INSERT INTO acme_orders SELECT * FROM acme_staging RETURNING id", false)]
    [InlineData("UPDATE acme_orders SET n = 1 RETURNING *", false)]
    [InlineData("EXPLAIN ANALYZE SELECT 1", false)]
    public void OnlyPureReadsAreCancellable(string statement, bool expected) =>
        Assert.Equal(expected, SqlStatementShape.IsCancellableQuery(statement));

    [Fact]
    public void FirstWordIsEmptyWithoutWords() => Assert.Equal(string.Empty, SqlStatementShape.FirstWord("-- only comment"));
}
