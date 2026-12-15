using Stoat.Core.Sql;

namespace Stoat.Core.Tests.Sql;

public sealed class SqlStatementsTests
{
    private static string[] Texts(string sql) => [.. SqlStatements.Split(sql).Select(s => s.Text(sql))];

    // Split

    [Fact]
    public void Splits_at_semicolons()
    {
        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], Texts("SELECT 1; SELECT 2;\nSELECT 3;"));
    }

    [Theory]
    [InlineData("SELECT 1 AS x€$ж$; DELETE FROM t; SELECT 1 AS y€$ж$")]
    [InlineData("SELECT 1 --x\r; DELETE FROM t")]
    public void Splits_like_postgres_so_a_write_is_never_hidden(string sql)
    {
        var statements = SqlStatements.Split(sql);

        Assert.Contains(statements, s => s.Text(sql) == "DELETE FROM t" && s.IsWrite);
    }

    [Fact]
    public void Keeps_a_trailing_statement_without_semicolon()
    {
        Assert.Equal(["SELECT 1", "SELECT 2"], Texts("SELECT 1;\nSELECT 2  \n"));
    }

    [Fact]
    public void Single_statement_without_semicolon()
    {
        var statement = Assert.Single(SqlStatements.Split("  SELECT 1  "));
        Assert.Equal(2, statement.Start);
        Assert.Equal(8, statement.Length);
        Assert.Equal(10, statement.End);
    }

    [Theory]
    [InlineData("SELECT ';' AS a; SELECT 2", "SELECT ';' AS a")]
    [InlineData("SELECT E'\\';' ; SELECT 2", "SELECT E'\\';'")]
    [InlineData("SELECT \"a;b\" FROM t; SELECT 2", "SELECT \"a;b\" FROM t")]
    [InlineData("SELECT 1 -- ; not here\n; SELECT 2", "SELECT 1")]
    [InlineData("SELECT /* ; */ 1; SELECT 2", "SELECT /* ; */ 1")]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$; SELECT 2", "DO $$ BEGIN PERFORM 1; END $$")]
    [InlineData("DO $fn$ x; $$ y; $fn$; SELECT 2", "DO $fn$ x; $$ y; $fn$")]
    [InlineData("CREATE RULE r AS ON INSERT TO t DO (DELETE FROM u; DELETE FROM v); SELECT 2", "CREATE RULE r AS ON INSERT TO t DO (DELETE FROM u; DELETE FROM v)")]
    public void Ignores_semicolons_inside_constructs(string sql, string first)
    {
        var texts = Texts(sql);
        Assert.Equal(2, texts.Length);
        Assert.Equal(first, texts[0]);
        Assert.Equal("SELECT 2", texts[1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData(";;;")]
    [InlineData("-- only a comment")]
    [InlineData("/* block */ ; -- line\n;")]
    public void Omits_empty_statements(string sql) => Assert.Empty(SqlStatements.Split(sql));

    [Fact]
    public void Omits_empty_statements_between_real_ones()
    {
        Assert.Equal(["SELECT 1", "SELECT 2"], Texts(";; SELECT 1;;  ; SELECT 2;;"));
    }

    [Fact]
    public void Excludes_leading_comments_and_includes_inner_ones()
    {
        const string sql = "-- first\n/* note */ SELECT 1 /* inner */ + 2 -- trailing\n; -- second\nSELECT 3";
        Assert.Equal(["SELECT 1 /* inner */ + 2", "SELECT 3"], Texts(sql));
    }

    [Fact]
    public void Handles_crlf()
    {
        const string sql = "SELECT 1;\r\n\r\nSELECT\r\n  2;\r\n";
        Assert.Equal(["SELECT 1", "SELECT\r\n  2"], Texts(sql));
    }

    [Fact]
    public void Unbalanced_close_paren_does_not_swallow_later_statements()
    {
        Assert.Equal(["SELECT 1)", "SELECT 2"], Texts("SELECT 1); SELECT 2"));
    }

    [Theory]
    [InlineData("SELECT 'unterminated; SELECT 2")]
    [InlineData("SELECT 1 /* unterminated; SELECT 2")]
    [InlineData("SELECT $$ unterminated; SELECT 2")]
    [InlineData("SELECT \"unterminated; SELECT 2")]
    [InlineData("SELECT (1; SELECT 2")]
    public void Malformed_input_never_throws(string sql) => Assert.Single(SqlStatements.Split(sql));

    [Fact]
    public void Classifies_each_split_statement()
    {
        var statements = SqlStatements.Split("SELECT 1; INSERT INTO t VALUES (1); EXPLAIN ANALYZE DELETE FROM t; EXPLAIN SELECT 1");
        Assert.Equal(
            [StatementKind.Query, StatementKind.Write, StatementKind.Explain, StatementKind.Explain],
            statements.Select(s => s.Kind));
        Assert.Equal(["SELECT", "INSERT", "EXPLAIN ANALYZE", "EXPLAIN"], statements.Select(s => s.Verb));
        Assert.Equal([false, true, true, false], statements.Select(s => s.IsWrite));
    }

    [Fact]
    public void Splits_a_large_script_quickly()
    {
        var sql = string.Concat(Enumerable.Repeat("SELECT a, 'x;y' FROM t WHERE b = (SELECT 1); -- c\n", 25_000));
        Assert.True(sql.Length > 1_000_000);
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(25_000, SqlStatements.Split(sql).Count);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), started.Elapsed.ToString());
    }

    // At

    private const string Script = "SELECT 1;\n\nSELECT 2; -- two\n-- before three\nSELECT\n  3";

    private static string? TextAt(string sql, int caret) => SqlStatements.At(sql, caret)?.Text(sql);

    [Theory]
    [InlineData(0, "SELECT 1")] // start
    [InlineData(4, "SELECT 1")] // middle
    [InlineData(8, "SELECT 1")] // end, before the semicolon
    [InlineData(9, "SELECT 1")] // right after the semicolon
    [InlineData(10, "SELECT 2")] // blank line between statements
    [InlineData(11, "SELECT 2")] // start of the second
    [InlineData(20, "SELECT 2")] // after the semicolon, before the trailing comment, same line
    [InlineData(27, "SELECT 2")] // end of the trailing comment, same line
    [InlineData(30, "SELECT\n  3")] // on the comment line before the third
    [InlineData(23, "SELECT 2")] // inside the trailing comment
    [InlineData(54, "SELECT\n  3")] // end of text
    public void Picks_the_statement_at_the_caret(int caret, string expected)
    {
        Assert.Equal(expected, TextAt(Script, caret));
    }

    [Fact]
    public void Right_after_semicolon_with_no_space_picks_the_earlier_statement()
    {
        Assert.Equal("SELECT 1", TextAt("SELECT 1;SELECT 2", 9));
        Assert.Equal("SELECT 2", TextAt("SELECT 1;SELECT 2", 10));
    }

    [Fact]
    public void Semicolon_after_whitespace_still_belongs_to_the_statement()
    {
        const string sql = "SELECT 1\n  ;\n\nSELECT 2";
        Assert.Equal("SELECT 1", TextAt(sql, 12));
        Assert.Equal("SELECT 2", TextAt(sql, 13));
    }

    [Fact]
    public void After_the_last_statement_on_later_lines_picks_the_last()
    {
        const string sql = "SELECT 1;\nSELECT 2;\n\n\n-- done\n";
        Assert.Equal("SELECT 2", TextAt(sql, sql.Length));
    }

    [Fact]
    public void Before_the_first_statement_picks_it()
    {
        const string sql = "-- header\n\nSELECT 1;";
        Assert.Equal("SELECT 1", TextAt(sql, 0));
        Assert.Equal("SELECT 1", TextAt(sql, 5));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("  \n -- nothing\n", 3)]
    [InlineData(";;", 1)]
    public void No_statement_gives_null(string sql, int caret) => Assert.Null(SqlStatements.At(sql, caret));

    [Fact]
    public void Caret_outside_the_text_is_clamped()
    {
        Assert.Equal("SELECT 1", TextAt("SELECT 1; SELECT 2", -5));
        Assert.Equal("SELECT 2", TextAt("SELECT 1; SELECT 2", 500));
    }

    [Fact]
    public void At_carries_the_classification()
    {
        var statement = SqlStatements.At("SELECT 1;\nDROP TABLE t;", 12);
        Assert.NotNull(statement);
        Assert.Equal(StatementKind.Ddl, statement.Value.Kind);
        Assert.Equal("DROP TABLE", statement.Value.Verb);
        Assert.True(statement.Value.IsWrite);
    }

    // Classify

    [Theory]
    // Queries
    [InlineData("SELECT 1", StatementKind.Query, "SELECT")]
    [InlineData("select * from t", StatementKind.Query, "SELECT")]
    [InlineData("SeLeCt 1", StatementKind.Query, "SELECT")]
    [InlineData("(SELECT 1) UNION (SELECT 2)", StatementKind.Query, "SELECT")]
    [InlineData("((select 1))", StatementKind.Query, "SELECT")]
    [InlineData("-- note\n/* block */ SELECT 1", StatementKind.Query, "SELECT")]
    [InlineData("VALUES (1), (2)", StatementKind.Query, "VALUES")]
    [InlineData("TABLE orders", StatementKind.Query, "TABLE")]
    [InlineData("SHOW search_path", StatementKind.Query, "SHOW")]
    [InlineData("SELECT a FROM (SELECT 1 AS a) s", StatementKind.Query, "SELECT")]
    [InlineData("SELECT 'INTO x' AS a", StatementKind.Query, "SELECT")]
    [InlineData("SELECT \"into\" FROM t", StatementKind.Query, "SELECT")]
    [InlineData("SELECT a FROM t FOR UPDATE", StatementKind.Query, "SELECT")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", StatementKind.Query, "WITH")]
    [InlineData("with recursive r(n) as (select 1 union all select n + 1 from r where n < 5) select * from r", StatementKind.Query, "WITH")]
    [InlineData("WITH a AS MATERIALIZED (SELECT 1), b AS NOT MATERIALIZED (VALUES (2)) TABLE b", StatementKind.Query, "WITH")]
    [InlineData("WITH x AS (SELECT 1) (SELECT * FROM x)", StatementKind.Query, "WITH")]
    [InlineData("WITH RECURSIVE t(id) AS (SELECT 1) SEARCH DEPTH FIRST BY id SET ord SELECT * FROM t", StatementKind.Query, "WITH")]
    [InlineData("COPY t TO STDOUT", StatementKind.Query, "COPY")]
    [InlineData("COPY (SELECT a FROM t) TO STDOUT WITH (FORMAT csv)", StatementKind.Query, "COPY")]
    // Writes
    [InlineData("INSERT INTO t VALUES (1)", StatementKind.Write, "INSERT")]
    [InlineData("update t set a = 1", StatementKind.Write, "UPDATE")]
    [InlineData("DELETE FROM t", StatementKind.Write, "DELETE")]
    [InlineData("MERGE INTO t USING s ON t.id = s.id WHEN MATCHED THEN DELETE", StatementKind.Write, "MERGE")]
    [InlineData("COPY t (a, b) FROM STDIN", StatementKind.Write, "COPY")]
    [InlineData("copy t from '/tmp/x.csv'", StatementKind.Write, "COPY")]
    [InlineData("COPY (DELETE FROM t RETURNING *) TO STDOUT", StatementKind.Write, "COPY")]
    [InlineData("COPY (WITH d AS (DELETE FROM t RETURNING *) SELECT * FROM d) TO STDOUT", StatementKind.Write, "COPY")]
    [InlineData("COPY (INSERT INTO t VALUES (1) RETURNING id) TO STDOUT", StatementKind.Write, "COPY")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO t SELECT * FROM x", StatementKind.Write, "INSERT")]
    [InlineData("WITH d AS (DELETE FROM t RETURNING *) SELECT * FROM d", StatementKind.Write, "DELETE")]
    [InlineData("WITH a AS (SELECT 1), u AS (UPDATE t SET a = 1 RETURNING a) SELECT * FROM u", StatementKind.Write, "UPDATE")]
    [InlineData("WITH a AS (WITH b AS (INSERT INTO t VALUES (1) RETURNING 1) SELECT * FROM b) SELECT * FROM a", StatementKind.Write, "INSERT")]
    [InlineData("WITH d AS (DELETE FROM t RETURNING *) UPDATE u SET a = 1", StatementKind.Write, "UPDATE")]
    [InlineData("WITH RECURSIVE t(id) AS (SELECT 1) CYCLE id SET is_cycle TO 'Y' DEFAULT 'N' USING path DELETE FROM orders", StatementKind.Write, "DELETE")]
    [InlineData("WITH RECURSIVE t(id) AS (SELECT 1) CYCLE id SET is_cycle USING path DELETE FROM orders", StatementKind.Write, "DELETE")]
    [InlineData("WITH RECURSIVE t(id) AS (SELECT 1) SEARCH DEPTH FIRST BY a, b SET seq UPDATE orders SET x = 1", StatementKind.Write, "UPDATE")]
    [InlineData("WITH a AS (SELECT 1) stray_token DELETE FROM orders", StatementKind.Write, "DELETE")]
    [InlineData("WITH a NOT_AS (SELECT 1) UPDATE orders SET x = 1", StatementKind.Write, "UPDATE")]
    [InlineData("WITH a AS not_paren INSERT INTO orders VALUES (1)", StatementKind.Write, "INSERT")]
    [InlineData("-- c\n(WITH x AS (SELECT 1) DELETE FROM t)", StatementKind.Write, "DELETE")]
    // DDL
    [InlineData("SELECT a INTO new_table FROM t", StatementKind.Ddl, "SELECT INTO")]
    [InlineData("select * into temp t2 from t", StatementKind.Ddl, "SELECT INTO")]
    [InlineData("WITH x AS (SELECT 1) SELECT * INTO t2 FROM x", StatementKind.Ddl, "SELECT INTO")]
    [InlineData("CREATE TABLE t (a int)", StatementKind.Ddl, "CREATE TABLE")]
    [InlineData("create temporary table t (a int)", StatementKind.Ddl, "CREATE TABLE")]
    [InlineData("CREATE TEMP TABLE t AS SELECT 1", StatementKind.Ddl, "CREATE TABLE")]
    [InlineData("CREATE TABLE IF NOT EXISTS t (a int)", StatementKind.Ddl, "CREATE TABLE")]
    [InlineData("CREATE INDEX i ON t (a)", StatementKind.Ddl, "CREATE INDEX")]
    [InlineData("CREATE UNIQUE INDEX i ON t (a)", StatementKind.Ddl, "CREATE INDEX")]
    [InlineData("CREATE INDEX ASYNC i ON t (a)", StatementKind.Ddl, "CREATE INDEX ASYNC")]
    [InlineData("create unique index async if not exists i on t (a)", StatementKind.Ddl, "CREATE UNIQUE INDEX ASYNC")]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT 1", StatementKind.Ddl, "CREATE VIEW")]
    [InlineData("CREATE MATERIALIZED VIEW v AS SELECT 1", StatementKind.Ddl, "CREATE MATERIALIZED VIEW")]
    [InlineData("CREATE SCHEMA acme", StatementKind.Ddl, "CREATE SCHEMA")]
    [InlineData("CREATE OR REPLACE FUNCTION f() RETURNS int AS $$ SELECT 1; $$ LANGUAGE sql", StatementKind.Ddl, "CREATE FUNCTION")]
    [InlineData("CREATE", StatementKind.Ddl, "CREATE")]
    [InlineData("ALTER TABLE t ADD COLUMN b int", StatementKind.Ddl, "ALTER TABLE")]
    [InlineData("ALTER DEFAULT PRIVILEGES GRANT SELECT ON TABLES TO r", StatementKind.Ddl, "ALTER DEFAULT PRIVILEGES")]
    [InlineData("DROP TABLE IF EXISTS t", StatementKind.Ddl, "DROP TABLE")]
    [InlineData("drop index i", StatementKind.Ddl, "DROP INDEX")]
    [InlineData("TRUNCATE t", StatementKind.Ddl, "TRUNCATE")]
    [InlineData("GRANT SELECT ON t TO r", StatementKind.Ddl, "GRANT")]
    [InlineData("REVOKE SELECT ON t FROM r", StatementKind.Ddl, "REVOKE")]
    [InlineData("COMMENT ON TABLE t IS 'x'", StatementKind.Ddl, "COMMENT ON")]
    [InlineData("REINDEX TABLE t", StatementKind.Ddl, "REINDEX")]
    // Transactions
    [InlineData("BEGIN", StatementKind.Transaction, "BEGIN")]
    [InlineData("begin isolation level repeatable read", StatementKind.Transaction, "BEGIN")]
    [InlineData("START TRANSACTION READ ONLY", StatementKind.Transaction, "START TRANSACTION")]
    [InlineData("COMMIT", StatementKind.Transaction, "COMMIT")]
    [InlineData("END", StatementKind.Transaction, "END")]
    [InlineData("ROLLBACK TO SAVEPOINT s", StatementKind.Transaction, "ROLLBACK")]
    [InlineData("ABORT", StatementKind.Transaction, "ABORT")]
    [InlineData("SAVEPOINT s", StatementKind.Transaction, "SAVEPOINT")]
    [InlineData("RELEASE SAVEPOINT s", StatementKind.Transaction, "RELEASE")]
    [InlineData("PREPARE TRANSACTION 'tx1'", StatementKind.Transaction, "PREPARE TRANSACTION")]
    [InlineData("COMMIT PREPARED 'tx1'", StatementKind.Transaction, "COMMIT PREPARED")]
    [InlineData("ROLLBACK PREPARED 'tx1'", StatementKind.Transaction, "ROLLBACK PREPARED")]
    // Session
    [InlineData("SET search_path = acme", StatementKind.Session, "SET")]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY", StatementKind.Session, "SET")]
    [InlineData("reset all", StatementKind.Session, "RESET")]
    [InlineData("DISCARD ALL", StatementKind.Session, "DISCARD")]
    // Explain
    [InlineData("EXPLAIN SELECT 1", StatementKind.Explain, "EXPLAIN")]
    [InlineData("EXPLAIN DELETE FROM t", StatementKind.Explain, "EXPLAIN")]
    [InlineData("EXPLAIN VERBOSE SELECT 1", StatementKind.Explain, "EXPLAIN")]
    [InlineData("EXPLAIN ANALYZE SELECT 1", StatementKind.Explain, "EXPLAIN ANALYZE")]
    [InlineData("explain analyse verbose select 1", StatementKind.Explain, "EXPLAIN ANALYZE")]
    [InlineData("EXPLAIN (ANALYZE) SELECT 1", StatementKind.Explain, "EXPLAIN ANALYZE")]
    [InlineData("EXPLAIN (FORMAT JSON, ANALYZE true, BUFFERS) SELECT 1", StatementKind.Explain, "EXPLAIN ANALYZE")]
    [InlineData("EXPLAIN (ANALYZE on) SELECT 1", StatementKind.Explain, "EXPLAIN ANALYZE")]
    [InlineData("EXPLAIN (ANALYZE 1) SELECT 1", StatementKind.Explain, "EXPLAIN ANALYZE")]
    [InlineData("EXPLAIN (ANALYZE false) DELETE FROM t", StatementKind.Explain, "EXPLAIN")]
    [InlineData("EXPLAIN (analyze off, costs) DELETE FROM t", StatementKind.Explain, "EXPLAIN")]
    [InlineData("EXPLAIN (ANALYZE 0) DELETE FROM t", StatementKind.Explain, "EXPLAIN")]
    // Other
    [InlineData("CALL p()", StatementKind.Other, "CALL")]
    [InlineData("DO $$ BEGIN DELETE FROM t; END $$", StatementKind.Other, "DO")]
    [InlineData("ANALYZE t", StatementKind.Other, "ANALYZE")]
    [InlineData("VACUUM", StatementKind.Other, "VACUUM")]
    [InlineData("LOCK TABLE t", StatementKind.Other, "LOCK")]
    [InlineData("START", StatementKind.Other, "START")]
    [InlineData("frobnicate everything", StatementKind.Other, "FROBNICATE")]
    [InlineData("orders", StatementKind.Other, "ORDERS")]
    [InlineData("COPY", StatementKind.Other, "COPY")]
    [InlineData("WITH", StatementKind.Other, "WITH")]
    [InlineData("42", StatementKind.Other, "")]
    [InlineData("", StatementKind.Other, "")]
    [InlineData("-- only a comment", StatementKind.Other, "")]
    [InlineData("((", StatementKind.Other, "")]
    [InlineData("'unterminated", StatementKind.Other, "")]
    public void Classifies(string sql, StatementKind kind, string verb)
    {
        Assert.Equal((kind, verb), SqlStatements.Classify(sql));
    }

    [Theory]
    [InlineData("SELECT 1", false)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", false)]
    [InlineData("COPY t TO STDOUT", false)]
    [InlineData("INSERT INTO t VALUES (1)", true)]
    [InlineData("WITH d AS (DELETE FROM t RETURNING *) SELECT * FROM d", true)]
    [InlineData("COPY t FROM STDIN", true)]
    [InlineData("SELECT * INTO t2 FROM t", true)]
    [InlineData("CREATE INDEX ASYNC i ON t (a)", true)]
    [InlineData("DROP TABLE t", true)]
    [InlineData("TRUNCATE t", true)]
    [InlineData("GRANT SELECT ON t TO r", true)]
    [InlineData("BEGIN", false)]
    [InlineData("SET search_path = acme", false)]
    [InlineData("EXPLAIN DELETE FROM t", false)]
    [InlineData("EXPLAIN ANALYZE SELECT 1", false)]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t", true)]
    [InlineData("EXPLAIN (ANALYZE, BUFFERS) UPDATE t SET a = 1", true)]
    [InlineData("EXPLAIN (ANALYZE true) WITH d AS (DELETE FROM t RETURNING 1) SELECT * FROM d", true)]
    [InlineData("EXPLAIN ANALYZE CREATE TABLE t2 AS SELECT 1", true)]
    [InlineData("EXPLAIN (ANALYZE false) DELETE FROM t", false)]
    [InlineData("CALL p()", false)]
    [InlineData("VACUUM", false)]
    public void Reports_writes(string sql, bool isWrite)
    {
        var statement = Assert.Single(SqlStatements.Split(sql));
        Assert.Equal(isWrite, statement.IsWrite);
    }

    [Fact]
    public void Statement_text_and_end()
    {
        const string sql = "  SELECT 1 ;";
        var statement = new SqlStatement(2, 8, StatementKind.Query, "SELECT");
        Assert.Equal(10, statement.End);
        Assert.Equal("SELECT 1", statement.Text(sql));
        Assert.Equal(statement, Assert.Single(SqlStatements.Split(sql)));
    }

    [Fact]
    public void Write_flag_is_ignored_unless_explain()
    {
        Assert.False(new SqlStatement(0, 1, StatementKind.Query, "SELECT", analyzesWrite: true).IsWrite);
        Assert.True(new SqlStatement(0, 1, StatementKind.Explain, "EXPLAIN ANALYZE", analyzesWrite: true).IsWrite);
        Assert.False(new SqlStatement(0, 1, StatementKind.Explain, "EXPLAIN ANALYZE").IsWrite);
    }

    [Fact]
    public void Detects_bypasses_and_additional_statement_kinds()
    {
        var unbalanced = Assert.Single(SqlStatements.Split("SELECT (; DELETE FROM prod"));
        Assert.Equal(StatementKind.Write, unbalanced.Kind);
        Assert.True(unbalanced.IsWrite);

        var searchCte = Assert.Single(SqlStatements.Split(
            "WITH RECURSIVE t(a, b) AS (SELECT 1, 2) SEARCH DEPTH FIRST BY a, b SET ord, del AS (DELETE FROM users RETURNING *) SELECT * FROM t"));
        Assert.Equal(StatementKind.Write, searchCte.Kind);
        Assert.True(searchCte.IsWrite);

        var refresh = Assert.Single(SqlStatements.Split("REFRESH MATERIALIZED VIEW mv"));
        Assert.Equal(StatementKind.Ddl, refresh.Kind);
        Assert.True(refresh.IsWrite);

        var prepareTx = Assert.Single(SqlStatements.Split("PREPARE TRANSACTION 'tx1'"));
        Assert.Equal(StatementKind.Transaction, prepareTx.Kind);

        var doStmt = Assert.Single(SqlStatements.Split("DO $$ BEGIN PERFORM 1; END $$"));
        Assert.False(doStmt.IsWrite);
        Assert.True(doStmt.MayWrite);

        var callStmt = Assert.Single(SqlStatements.Split("CALL p()"));
        Assert.False(callStmt.IsWrite);
        Assert.True(callStmt.MayWrite);
    }
}
