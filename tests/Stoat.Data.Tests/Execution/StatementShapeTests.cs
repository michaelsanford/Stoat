using Npgsql;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Execution;

public sealed class StatementShapeTests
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
    public void DetectsTransactionControl(string statement) => Assert.True(StatementShape.IsTransactionControl(statement));

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT 'BEGIN'")]
    [InlineData("-- BEGIN\nSELECT 1")]
    [InlineData("\"begin\"")]
    [InlineData("UPDATE acme_orders SET status = 'end'")]
    [InlineData("")]
    public void IgnoresOtherStatements(string statement) => Assert.False(StatementShape.IsTransactionControl(statement));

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
    public void DetectsReadOnlyEscapes(string statement) => Assert.True(StatementShape.CouldLeaveReadOnly(statement));

    [Fact]
    public void SessionStateAlterationDetectionCoversDynamicStatements()
    {
        Assert.True(StatementShape.MayAlterSessionState("DO $$ BEGIN PERFORM 1; END $$"));
        Assert.True(StatementShape.MayAlterSessionState("CALL p()"));
        Assert.True(StatementShape.MayAlterSessionState("EXECUTE p('x')"));
        Assert.True(StatementShape.MayAlterSessionState("SELECT set_config('default_transaction_read_only', 'off', false)"));
        Assert.False(StatementShape.MayAlterSessionState("SELECT 1"));
        Assert.True(StatementShape.IsTransactionControl("PREPARE TRANSACTION 'tx1'"));
        Assert.True(StatementShape.HasSemicolon("SELECT 1; DELETE FROM t"));
        Assert.False(StatementShape.HasSemicolon("SELECT ';'"));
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
    public void AllowsHarmlessStatements(string statement) => Assert.False(StatementShape.CouldLeaveReadOnly(statement));

    [Theory]
    [InlineData("DELETE FROM pg_settings WHERE name = 'transaction_read_only'")]
    [InlineData("SET \"transaction_read_only\" = off")]
    public void DetectsAdditionalReadOnlyEscapes(string statement) => Assert.True(StatementShape.CouldLeaveReadOnly(statement));

    [Fact]
    public void FirstWordAndUtilityTagHandleEmptyAndForeignTable()
    {
        Assert.Equal(string.Empty, StatementShape.FirstWord("-- only comment"));
        Assert.Equal(string.Empty, StatementShape.UtilityTag("-- only comment"));
        Assert.Equal("CREATE FOREIGN TABLE", StatementShape.UtilityTag("CREATE FOREIGN TABLE t (id int)"));
    }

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
        Assert.Equal(expected, StatementShape.IsCancellableQuery(statement));

    [Theory]
    [InlineData(StatementType.Select, 25UL, "SELECT 25")]
    [InlineData(StatementType.CreateTableAs, 4UL, "SELECT 4")]
    [InlineData(StatementType.Insert, 1UL, "INSERT 0 1")]
    [InlineData(StatementType.Update, 3UL, "UPDATE 3")]
    [InlineData(StatementType.Delete, 0UL, "DELETE 0")]
    [InlineData(StatementType.Merge, 7UL, "MERGE 7")]
    [InlineData(StatementType.Move, 2UL, "MOVE 2")]
    [InlineData(StatementType.Fetch, 2UL, "FETCH 2")]
    [InlineData(StatementType.Copy, 9UL, "COPY 9")]
    [InlineData(StatementType.Call, 0UL, "CALL")]
    public void RebuildsTagsFromNpgsqlStatementTypes(StatementType type, ulong rows, string expected) =>
        Assert.Equal(expected, StatementShape.CommandTag(type, rows, 0, 0, "ignored"));

    [Fact]
    public void TruncatedSelectUsesRowsRead() =>
        Assert.Equal("SELECT 10000", StatementShape.CommandTag(StatementType.Unknown, 0, 0, 10_000, "SELECT * FROM generate_series(1, 100000)"));

    [Theory]
    [InlineData("CREATE TABLE acme_orders (id int)", "CREATE TABLE")]
    [InlineData("create unique index acme_ix on acme_orders (id)", "CREATE INDEX")]
    [InlineData("CREATE INDEX ASYNC acme_ix ON acme_orders (id)", "CREATE INDEX")]
    [InlineData("CREATE OR REPLACE VIEW acme_v AS SELECT 1", "CREATE VIEW")]
    [InlineData("CREATE TEMP TABLE t (id int)", "CREATE TABLE")]
    [InlineData("CREATE MATERIALIZED VIEW mv AS SELECT 1", "CREATE MATERIALIZED VIEW")]
    [InlineData("DROP TABLE IF EXISTS acme_orders", "DROP TABLE")]
    [InlineData("ALTER TABLE acme_orders ADD COLUMN n int", "ALTER TABLE")]
    [InlineData("START TRANSACTION", "START TRANSACTION")]
    [InlineData("BEGIN", "BEGIN")]
    [InlineData("END", "COMMIT")]
    [InlineData("ABORT", "ROLLBACK")]
    [InlineData("TRUNCATE acme_orders", "TRUNCATE TABLE")]
    [InlineData("DISCARD PLANS", "DISCARD PLANS")]
    [InlineData("set search_path = acme", "SET")]
    [InlineData("EXPLAIN ANALYZE SELECT 1", "EXPLAIN")]
    [InlineData("/* c */ COMMIT", "COMMIT")]
    [InlineData("CREATE", "CREATE")]
    public void DerivesUtilityTagsFromLeadingWords(string statement, string expected)
    {
        Assert.Equal(expected, StatementShape.UtilityTag(statement));
        Assert.Equal(expected, StatementShape.CommandTag(StatementType.Other, 0, 0, 0, statement));
    }

    [Theory]
    [InlineData(StatementType.Insert, 5UL, 5L)]
    [InlineData(StatementType.Update, 3UL, 3L)]
    [InlineData(StatementType.Delete, 0UL, 0L)]
    [InlineData(StatementType.Merge, 2UL, 2L)]
    [InlineData(StatementType.Select, 25UL, null)]
    [InlineData(StatementType.Other, 0UL, null)]
    [InlineData(StatementType.Unknown, 0UL, null)]
    public void RowsAffectedOnlyForDml(StatementType type, ulong rows, long? expected) =>
        Assert.Equal(expected, StatementShape.RowsAffected(type, rows));
}
