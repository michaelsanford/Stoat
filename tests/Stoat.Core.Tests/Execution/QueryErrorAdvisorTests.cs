using Stoat.Core.Auth;
using Stoat.Core.Execution;
using Stoat.Core.Schema;
using Stoat.Core.Sql;

namespace Stoat.Core.Tests.Execution;

public sealed class QueryErrorAdvisorTests
{
    private static readonly FakeSnapshot Catalogue = new();

    private static QueryError Error(QueryErrorKind kind, string? state, string message, int? position = null, string? hint = null) =>
        new(0, state, message, null, hint, position, kind);

    /// <summary>1-based position of <paramref name="word"/> in <paramref name="text"/>.</summary>
    private static int At(string text, string word) => text.IndexOf(word, StringComparison.Ordinal) + 1;

    private static string Apply(string text, ErrorFix fix) =>
        string.Concat(text.AsSpan(0, fix.Start), fix.Replacement, text.AsSpan(fix.Start + fix.Length));

    [Fact]
    public void Conflict_is_a_retryable_warning()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Conflict, "40001", "change conflicts with another transaction"), "UPDATE t SET a = 1", null);
        Assert.True(advice.IsWarning);
        Assert.StartsWith("Aurora DSQL uses optimistic concurrency", advice.Hint, StringComparison.Ordinal);
        Assert.Equal([new ErrorFix(FixKind.Retry, "Retry")], advice.Fixes);
        Assert.Null(advice.Line);
        Assert.Null(advice.Column);
        Assert.Equal(1, advice.CaretLength);
    }

    [Fact]
    public void Local_postgres_advice_avoids_dsql_specific_wording()
    {
        var local = Stoat.Core.Connections.ConnectionKind.LocalPostgres;

        var conflict = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Conflict, "40001", "could not serialize access"), "UPDATE t SET a = 1", null, local);
        Assert.True(conflict.IsWarning);
        Assert.DoesNotContain("DSQL", conflict.Hint, StringComparison.OrdinalIgnoreCase);

        var unsupported = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Unsupported, "0A000", "not supported"), "CREATE INDEX idx ON t (a)", null, local);
        Assert.DoesNotContain("ASYNC", unsupported.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DSQL", unsupported.Hint, StringComparison.OrdinalIgnoreCase);

        var limit = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Limit, "54000", "program limit exceeded"), "SELECT 1", null, local);
        Assert.DoesNotContain("DSQL", limit.Hint, StringComparison.OrdinalIgnoreCase);

        var passwordRequired = QueryErrorAdvisor.Advise(
            Error(QueryErrorKind.Auth, null, "Password required") with { AuthFailure = AuthFailureKind.PasswordRequired },
            "SELECT 1",
            null,
            local);
        Assert.Contains("password", passwordRequired.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(FixKind.Retry, passwordRequired.Fixes[0].Kind);

        var loginRefused = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, "28P01", "password authentication failed"), "SELECT 1", null, local);
        Assert.Contains("password", loginRefused.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(FixKind.EditConnection, loginRefused.Fixes[0].Kind);
    }

    [Theory]
    [InlineData("SELECT * FORM sales.orders", "FORM", "FROM")]
    [InlineData("select * form sales.orders", "form", "from")]
    [InlineData("SELECT * Form sales.orders", "Form", "FROM")]
    [InlineData("SELECT * FROM sales.orders WHER id = 1", "WHER", "WHERE")]
    [InlineData("SELEC * FROM sales.orders", "SELEC", "SELECT")]
    [InlineData("SELECT * FROM sales.orders ORDR BY id", "ORDR", "ORDER")]
    public void Keyword_typos_get_a_fix_in_the_users_case(string sql, string typo, string expected)
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Syntax, "42601", $"syntax error at or near \"{typo}\"", At(sql, typo)), sql, null);
        Assert.Equal($"Did you mean {expected}?", advice.Hint);
        var fix = advice.Fixes[0];
        Assert.Equal(FixKind.ReplaceText, fix.Kind);
        Assert.Equal($"Fix: replace with {expected}", fix.Label);
        Assert.Equal(sql.IndexOf(typo, StringComparison.Ordinal), fix.Start);
        Assert.Equal(typo.Length, fix.Length);
        Assert.Equal(sql.Replace(typo, expected, StringComparison.Ordinal), Apply(sql, fix));
        Assert.Contains(advice.Fixes, f => f.Kind == FixKind.GoToLine && f.Label == "Go to Ln 1");
        Assert.Equal(typo.Length, advice.CaretLength);
    }

    [Fact]
    public void Keyword_typo_without_position_finds_the_token()
    {
        const string Sql = "SELECT * FORM t";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Syntax, "42601", "syntax error at or near \"FORM\""), Sql, null);
        Assert.Equal("Did you mean FROM?", advice.Hint);
        Assert.Equal(9, advice.Fixes[0].Start);
        Assert.Single(advice.Fixes);
    }

    [Fact]
    public void Short_words_need_distance_one()
    {
        Assert.Null(QueryErrorAdvisor.ClosestKeyword("xy"));
        Assert.Equal("and", QueryErrorAdvisor.ClosestKeyword("adn"));
        Assert.Null(QueryErrorAdvisor.ClosestKeyword("from"));
        Assert.Null(QueryErrorAdvisor.ClosestKeyword("zzzzzz"));
        Assert.Equal("select", QueryErrorAdvisor.ClosestKeyword("slect"));
    }

    [Fact]
    public void Syntax_without_a_typo_points_at_the_position()
    {
        const string Sql = "SELECT *\r\nFROM t\r\nWHERE (a = 1";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Syntax, "42601", "syntax error at end of input", Sql.Length + 1), Sql, null);
        Assert.Equal("Check the statement near Ln 3, Col 13.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.GoToLine, "Go to Ln 3")], advice.Fixes);
        Assert.Equal(3, advice.Line);
        Assert.Equal(13, advice.Column);
        Assert.Equal(1, advice.CaretLength);
    }

    [Fact]
    public void Syntax_keyword_in_the_wrong_place_is_not_a_typo()
    {
        const string Sql = "SELECT FROM FROM t";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Syntax, "42601", "syntax error at or near \"FROM\"", 13), Sql, null);
        Assert.Equal("Check the statement near Ln 1, Col 13.", advice.Hint);
    }

    [Fact]
    public void Syntax_without_position_offers_docs()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Syntax, "42601", "syntax error"), "SELECT", null);
        Assert.Equal("Check the statement's syntax.", advice.Hint);
        Assert.Equal(FixKind.Docs, advice.Fixes[0].Kind);
    }

    [Theory]
    [InlineData("SELECT 1", 1, 1, 1)]
    [InlineData("SELECT 1\nFROM t", 10, 2, 1)]
    [InlineData("SELECT 1\r\nFROM t", 11, 2, 1)]
    [InlineData("SELECT 1\r\nFROM t", 13, 2, 3)]
    [InlineData("a\r\n\r\nb", 6, 3, 1)]
    [InlineData("a\rb", 3, 2, 1)]
    [InlineData("short", 999, 1, 6)]
    [InlineData("short", 0, 1, 1)]
    [InlineData("", 5, 1, 1)]
    public void Line_and_column(string sql, int position, int line, int column)
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, "XX000", "boom", position), sql, null);
        Assert.Equal(line, advice.Line);
        Assert.Equal(column, advice.Column);
        Assert.True(advice.CaretLength >= 1);
    }

    [Fact]
    public void Caret_covers_the_token()
    {
        const string Sql = "SELECT custmer_id FROM t";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, "XX000", "boom", At(Sql, "custmer_id")), Sql, null);
        Assert.Equal("custmer_id".Length, advice.CaretLength);
    }

    [Fact]
    public void Misspelt_qualified_column_suggests_the_closest()
    {
        const string Sql = "SELECT o.totl FROM sales.orders o";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42703", "column o.totl does not exist", At(Sql, "o.totl")), Sql, Catalogue);
        Assert.Equal("Closest match in sales.orders: total numeric(12,2).", advice.Hint);
        var fix = advice.Fixes[0];
        Assert.Equal(FixKind.ReplaceText, fix.Kind);
        Assert.Equal("Fix: o.total", fix.Label);
        Assert.Equal("SELECT o.total FROM sales.orders o", Apply(Sql, fix));
        Assert.Contains(new ErrorFix(FixKind.ShowTable, "Show sales.orders", Target: "sales.orders"), advice.Fixes);
        Assert.Contains(advice.Fixes, f => f.Kind == FixKind.GoToLine);
    }

    [Fact]
    public void Misspelt_unqualified_column_across_joined_tables()
    {
        const string Sql = "select statsu from sales.orders join sales.customers c on c.id = orders.id";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42703", "column \"statsu\" does not exist", At(Sql, "statsu")), Sql, Catalogue);
        Assert.Equal("Closest match in sales.orders: status text.", advice.Hint);
        Assert.Equal("Fix: status", advice.Fixes[0].Label);
        Assert.Equal("select status from sales.orders join sales.customers c on c.id = orders.id", Apply(Sql, advice.Fixes[0]));
    }

    [Fact]
    public void Column_prefix_matches_count()
    {
        const string Sql = "SELECT cust FROM sales.customers";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42703", "column \"cust\" does not exist", At(Sql, "cust")), Sql, Catalogue);
        Assert.Equal("Closest match in sales.customers: customer_name varchar(80).", advice.Hint);
    }

    [Fact]
    public void Column_in_an_unqualified_table_resolves_its_schema()
    {
        const string Sql = "SELECT totl FROM orders";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42703", "column \"totl\" does not exist", At(Sql, "totl")), Sql, Catalogue);
        Assert.Equal("Closest match in sales.orders: total numeric(12,2).", advice.Hint);
    }

    [Fact]
    public void Column_with_no_close_match()
    {
        const string Sql = "SELECT zzzzzz FROM sales.orders";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42703", "column \"zzzzzz\" does not exist", At(Sql, "zzzzzz")), Sql, Catalogue);
        Assert.Equal("No column of that name in the tables this statement reads.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.GoToLine, "Go to Ln 1")], advice.Fixes);
    }

    [Fact]
    public void Column_without_catalogue()
    {
        const string Sql = "SELECT totl FROM sales.orders";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42703", "column \"totl\" does not exist"), Sql, null);
        Assert.Equal("No column of that name in the tables this statement reads.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.Retry, "Retry")], advice.Fixes);
    }

    [Fact]
    public void Column_of_relation_message_form()
    {
        const string Sql = "INSERT INTO sales.orders (totl) VALUES (1)";
        var advice = QueryErrorAdvisor.Advise(
            Error(QueryErrorKind.UndefinedObject, "42703", "column \"totl\" of relation \"orders\" does not exist", At(Sql, "totl")), Sql, Catalogue);
        Assert.Equal("Closest match in sales.orders: total numeric(12,2).", advice.Hint);
        Assert.Equal("INSERT INTO sales.orders (total) VALUES (1)", Apply(Sql, advice.Fixes[0]));
    }

    [Fact]
    public void Misspelt_table_suggests_the_closest()
    {
        const string Sql = "SELECT * FROM sales.ordrs";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42P01", "relation \"sales.ordrs\" does not exist", At(Sql, "sales")), Sql, Catalogue);
        Assert.Equal("Did you mean sales.orders?", advice.Hint);
        Assert.Equal("SELECT * FROM sales.orders", Apply(Sql, advice.Fixes[0]));
        Assert.Contains(advice.Fixes, f => f.Kind == FixKind.ShowTable && f.Target == "sales.orders");
    }

    [Fact]
    public void Unqualified_table_in_another_schema_is_qualified()
    {
        const string Sql = "select * from customers";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42P01", "relation \"customers\" does not exist", At(Sql, "customers")), Sql, Catalogue);
        Assert.Equal("Did you mean sales.customers?", advice.Hint);
        Assert.Equal("select * from sales.customers", Apply(Sql, advice.Fixes[0]));
    }

    [Fact]
    public void Unqualified_misspelling_prefers_the_default_schema()
    {
        const string Sql = "SELECT * FROM widgts";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42P01", "relation \"widgts\" does not exist", At(Sql, "widgts")), Sql, Catalogue);
        Assert.Equal("Did you mean public.widgets?", advice.Hint);
        Assert.Equal("SELECT * FROM widgets", Apply(Sql, advice.Fixes[0]));
    }

    [Fact]
    public void Unknown_table()
    {
        const string Sql = "SELECT * FROM nothing_like_it";
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42P01", "relation \"nothing_like_it\" does not exist", 15), Sql, Catalogue);
        Assert.Equal("No table or view of that name. The catalogue may be stale: refresh the explorer.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.GoToLine, "Go to Ln 1")], advice.Fixes);
    }

    [Fact]
    public void Unknown_table_without_catalogue()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42P01", "relation \"sales.ordrs\" does not exist", 15), "SELECT * FROM sales.ordrs", null);
        Assert.Equal("No table or view of that name. The catalogue may be stale: refresh the explorer.", advice.Hint);
    }

    [Fact]
    public void Other_undefined_objects()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.UndefinedObject, "42883", "function nope(integer) does not exist", 8), "SELECT nope(1)", null);
        Assert.Equal("PostgreSQL could not find that object. Check the name and its argument types.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.GoToLine, "Go to Ln 1")], advice.Fixes);
        Assert.Equal(4, advice.CaretLength);
    }

    [Fact]
    public void Permission_offers_another_role()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Permission, "42501", "permission denied for table orders", 15), "SELECT * FROM orders", null);
        Assert.Equal("The role lacks the privilege. An administrator can GRANT it.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.EditConnection, "Use another role"), new ErrorFix(FixKind.GoToLine, "Go to Ln 1")], advice.Fixes);
    }

    [Fact]
    public void Permission_without_position()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Permission, "42501", "permission denied"), "SELECT 1", null);
        Assert.Equal([new ErrorFix(FixKind.EditConnection, "Use another role")], advice.Fixes);
    }

    [Fact]
    public void Read_only()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.ReadOnly, "25006", "cannot execute INSERT in a read-only transaction"), "INSERT INTO t VALUES (1)", null);
        Assert.Equal("This connection is read-only. Edit the connection to allow writes.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.EditConnection, "Edit connection")], advice.Fixes);
        Assert.False(advice.IsWarning);
    }

    [Theory]
    [InlineData(QueryErrorKind.Limit, "54000", "anything")]
    [InlineData(QueryErrorKind.Other, "54000", "transaction exceeds the maximum number of modified rows")]
    [InlineData(QueryErrorKind.Other, null, "too many modified rows in one transaction")]
    public void Row_limits(QueryErrorKind kind, string? state, string message)
    {
        var advice = QueryErrorAdvisor.Advise(Error(kind, state, message), "DELETE FROM t", null);
        Assert.StartsWith("Aurora DSQL limits how many rows one transaction may modify.", advice.Hint, StringComparison.Ordinal);
        Assert.Equal([new ErrorFix(FixKind.Docs, "Docs: quotas", Target: QueryErrorAdvisor.QuotasUrl)], advice.Fixes);
    }

    [Theory]
    [InlineData("CREATE INDEX idx ON sales.orders (status)", "CREATE INDEX ASYNC idx ON sales.orders (status)")]
    [InlineData("create unique index idx on t (a)", "create unique index async idx on t (a)")]
    [InlineData("  -- note\n  CREATE  INDEX\tidx ON t (a)", "  -- note\n  CREATE  INDEX ASYNC\tidx ON t (a)")]
    public void Create_index_needs_async(string sql, string expected)
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Unsupported, "0A000", "unsupported"), sql, null);
        Assert.Equal("On Aurora DSQL, CREATE INDEX on a table builds asynchronously. Use CREATE INDEX ASYNC and track the job in sys.jobs.", advice.Hint);
        var fix = Assert.Single(advice.Fixes);
        Assert.Equal(FixKind.ReplaceText, fix.Kind);
        Assert.Equal("Fix: CREATE INDEX ASYNC", fix.Label);
        Assert.Equal(0, fix.Length);
        Assert.Equal(sql.IndexOf("ndex", StringComparison.OrdinalIgnoreCase) + 4, fix.Start);
        Assert.Equal(expected, Apply(sql, fix));
    }

    [Theory]
    [InlineData("CREATE INDEX ASYNC idx ON t (a)")]
    [InlineData("CREATE TEMPORARY TABLE t (a int)")]
    [InlineData("SELECT 1")]
    public void Other_unsupported_features(string sql)
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Unsupported, "0A000", "unsupported"), sql, null);
        Assert.Equal("Aurora DSQL does not support this PostgreSQL feature.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.Docs, "Docs: unsupported features", Target: QueryErrorAdvisor.UnsupportedUrl)], advice.Fixes);
    }

    [Fact]
    public void Timeout()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Timeout, "57014", "canceling statement due to statement timeout"), "SELECT pg_sleep(999)", null);
        Assert.Equal("The server cancelled the statement because it ran too long.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.Retry, "Retry")], advice.Fixes);
    }

    [Fact]
    public void Connection()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Connection, null, "The connection was reset."), "SELECT 1", null);
        Assert.Equal("The connection failed. Check the network and the cluster's status, then retry.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.Retry, "Retry")], advice.Fixes);
    }

    [Fact]
    public void An_expired_sso_session_offers_sign_in()
    {
        var error = Error(QueryErrorKind.Auth, null, "The SSO session has expired.") with { AuthFailure = AuthFailureKind.SsoExpired };
        var advice = QueryErrorAdvisor.Advise(error, "SELECT 1", null);
        Assert.StartsWith("The AWS SSO session", advice.Hint, StringComparison.Ordinal);
        Assert.Equal([new ErrorFix(FixKind.SignIn, "Sign in with AWS SSO")], advice.Fixes);
        Assert.False(advice.IsWarning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AuthFailureKind.Unknown)]
    [InlineData(AuthFailureKind.Network)]
    [InlineData(AuthFailureKind.AccessDenied)]
    [InlineData(AuthFailureKind.ProfileNotFound)]
    [InlineData(AuthFailureKind.CredentialSource)]
    public void Other_auth_failures_offer_refresh_token_first(AuthFailureKind? kind)
    {
        var error = Error(QueryErrorKind.Auth, null, "No token.") with { AuthFailure = kind };
        var advice = QueryErrorAdvisor.Advise(error, "SELECT 1", null);
        Assert.Equal(new ErrorFix(FixKind.RefreshToken, "Refresh token"), advice.Fixes[0]);
        Assert.DoesNotContain("connection failed", advice.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("22012", "A division by zero.")]
    [InlineData("22001", "A value is longer than its column allows.")]
    [InlineData("22P02", "A value could not be read as its type.")]
    [InlineData("22023", "A value is not valid for its type or for the operation")]
    [InlineData("23505", "A row with the same unique key already exists.")]
    [InlineData("23503", "The change would leave a reference to a row that does not exist.")]
    [InlineData("23502", "A column that does not allow NULL would be NULL.")]
    [InlineData("23514", "A row would fail a CHECK constraint.")]
    [InlineData("23P01", "The change breaks an integrity constraint.")]
    public void Data_and_integrity_errors_explain_the_class_and_point_at_the_line(string state, string hint)
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, state, "failed", 8), "SELECT 1/0", null);
        Assert.StartsWith(hint, advice.Hint, StringComparison.Ordinal);
        Assert.Equal([new ErrorFix(FixKind.GoToLine, "Go to Ln 1")], advice.Fixes);
        Assert.False(advice.IsWarning);
    }

    [Theory]
    [InlineData("28000")]
    [InlineData("28P01")]
    public void Authorization_errors_offer_a_token_refresh(string state)
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, state, "password authentication failed for user \"admin\""), "SELECT 1", null);
        Assert.StartsWith("The server refused the login.", advice.Hint, StringComparison.Ordinal);
        Assert.Equal([new ErrorFix(FixKind.RefreshToken, "Refresh token"), new ErrorFix(FixKind.EditConnection, "Edit connection")], advice.Fixes);
    }

    [Theory]
    [InlineData("08006", QueryErrorKind.Connection, "The connection to the cluster broke.")]
    [InlineData("08P01", QueryErrorKind.Connection, "The connection to the cluster broke.")]
    [InlineData("53200", QueryErrorKind.Limit, "The server ran short of a resource")]
    [InlineData("53300", QueryErrorKind.Limit, "The server ran short of a resource")]
    [InlineData("53100", QueryErrorKind.Other, "The server ran short of a resource")]
    public void Connection_and_resource_errors_offer_retry(string state, QueryErrorKind kind, string hint)
    {
        var advice = QueryErrorAdvisor.Advise(Error(kind, state, "failed"), "SELECT 1", null);
        Assert.StartsWith(hint, advice.Hint, StringComparison.Ordinal);
        Assert.Equal([new ErrorFix(FixKind.Retry, "Retry")], advice.Fixes);
    }

    [Fact]
    public void A_server_hint_is_more_specific_than_the_class_hint()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, "23505", "duplicate key", hint: "Use ON CONFLICT."), "INSERT INTO t VALUES (1)", null);
        Assert.Equal("Use ON CONFLICT.", advice.Hint);
    }

    [Fact]
    public void Fallback_uses_the_server_hint()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, "22012", "division by zero", 8, hint: "Check the divisor."), "SELECT 1/0", null);
        Assert.Equal("Check the divisor.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.GoToLine, "Go to Ln 1")], advice.Fixes);
    }

    [Fact]
    public void Fallback_without_hint_or_position()
    {
        var advice = QueryErrorAdvisor.Advise(Error(QueryErrorKind.Other, "XX000", "internal error"), "SELECT 1", null);
        Assert.Equal("See the server's message above.", advice.Hint);
        Assert.Equal([new ErrorFix(FixKind.Retry, "Retry")], advice.Fixes);
    }

    [Fact]
    public void Odd_input_never_throws()
    {
        foreach (var kind in Enum.GetValues<QueryErrorKind>())
        {
            foreach (var position in new int?[] { null, -5, 0, 1, 10_000 })
            {
                foreach (var message in new[] { "", "column \"\" does not exist", "relation \"\" does not exist", "syntax error at or near \"\"", "column . does not exist" })
                {
                    var advice = QueryErrorAdvisor.Advise(new QueryError(0, null, message, null, null, position, kind), "", Catalogue);
                    Assert.False(string.IsNullOrWhiteSpace(advice.Hint));
                    Assert.NotEmpty(advice.Fixes);
                }
            }
        }
    }

    [Fact]
    public void Edit_distance_counts_transpositions()
    {
        Assert.Equal(1, QueryErrorAdvisor.Distance("form", "from", 2));
        Assert.Equal(0, QueryErrorAdvisor.Distance("FROM", "from", 2));
        Assert.Equal(1, QueryErrorAdvisor.Distance("totl", "total", 2));
        Assert.Equal(1, QueryErrorAdvisor.Distance("statsu", "status", 2));
        Assert.Equal(3, QueryErrorAdvisor.Distance("abc", "xyzuvw", 2));
    }

    private sealed class FakeSnapshot : ISchemaSnapshot
    {
        private static readonly TableDetail Orders = new(
            [
                new ColumnInfo("id", 1, "uuid", false, true, false, null),
                new ColumnInfo("total", 2, "numeric(12,2)", false, false, false, null),
                new ColumnInfo("status", 3, "text", false, false, false, null),
            ],
            []);

        private static readonly TableDetail Customers = new(
            [
                new ColumnInfo("id", 1, "uuid", false, true, false, null),
                new ColumnInfo("customer_name", 2, "character varying(80)", false, false, false, null),
            ],
            []);

        private static readonly TableDetail Widgets = new([new ColumnInfo("id", 1, "bigint", false, true, false, null)], []);

        public IReadOnlyList<SchemaSummary>? Schemas { get; } =
        [
            new SchemaSummary("public", 1, true),
            new SchemaSummary("sales", 2, true),
            new SchemaSummary("zeta", 1, true),
        ];

        public IReadOnlyList<TableSummary>? TablesOf(string schema) => schema switch
        {
            "public" => [new TableSummary("public", "widgets", TableKind.Table, null)],
            "sales" =>
            [
                new TableSummary("sales", "customers", TableKind.Table, 10),
                new TableSummary("sales", "orders", TableKind.Table, 100),
            ],
            "zeta" => [new TableSummary("zeta", "widgetz", TableKind.Table, null)],
            _ => null,
        };

        public TableDetail? DetailOf(string schema, string table) => (schema, table) switch
        {
            ("sales", "orders") => Orders,
            ("sales", "customers") => Customers,
            ("public", "widgets") => Widgets,
            _ => null,
        };
    }
}
