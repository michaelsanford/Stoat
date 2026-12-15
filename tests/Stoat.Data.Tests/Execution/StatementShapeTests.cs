using Npgsql;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Execution;

public sealed class StatementShapeTests
{
    [Fact]
    public void UtilityTagHandlesEmptyAndForeignTable()
    {
        Assert.Equal(string.Empty, StatementShape.UtilityTag("-- only comment"));
        Assert.Equal("CREATE FOREIGN TABLE", StatementShape.UtilityTag("CREATE FOREIGN TABLE t (id int)"));
    }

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
