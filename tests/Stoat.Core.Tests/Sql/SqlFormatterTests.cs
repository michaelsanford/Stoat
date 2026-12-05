using Stoat.Core.Sql;

namespace Stoat.Core.Tests.Sql;

public sealed class SqlFormatterTests
{
    /// <summary>Every input used below, plus extra awkward ones, for the property tests.</summary>
    public static readonly TheoryData<string> Inputs = new(
    [
        "",
        "   \n\n  ",
        "select 1",
        "select id, name from public.accounts a join public.owners o on o.account_id = a.id and o.active where a.id = $1 order by name;",
        "SELECT * FROM t WHERE a BETWEEN 1 AND 10 AND b OR c",
        "select a, (select max(x) from y where y.id = t.id) as m from t where id in (select id from z) and exists (select 1 from w)",
        "with recent as (select * from orders where created > now() - interval '1 day'), big as (select * from recent where total > 100) select count(*) from big",
        "insert into sales.orders (id, total) values ($1, 10.5), ($2, -3) on conflict (id) do update set total = excluded.total returning id;",
        "update t set a = 1, b = 'x' where id = $1 returning *",
        "delete from t where id = any($1)",
        "select a from t left outer join u on u.id = t.id cross join v natural join w full join x using (id) inner join y on y.k = x.k or y.j = x.j",
        "select a, count(*) from t group by a, b having count(*) > 1 order by a desc, b limit 10 offset 5",
        "select 1 union all select 2 intersect select 3 except select 4",
        "SELECT x::int, a.b::text[], arr[1], arr[1:2], -1, (-a), f(-b), c - -d, 3*-4 FROM t",
        "select row_number() over (partition by a order by b) from t",
        "select extract(year from d), substring(s from 2 for 3), trim(both from s) from t",
        "select left(name, 3), LEFT(name, 1), cast(x as varchar(10)), coalesce(a, b) from t",
        "select 'it''s', E'a\\'b', $$ body ; $$, $fn$ x $fn$, \"Mixed Case\", U&'d\\0061t', B'0101' from \"Weird\"\"Table\"",
        "select a -- first\n, b /* inline */ from t -- trailing\nwhere x = 1",
        "-- header\n/* block\n   header */\nselect 1;\n-- between\nselect 2; -- after two\n",
        "select 1;;select 2",
        "select (a, b) = (1, 2), (select 1)",
        "select * from t where (a = 1 and b = 2) or (c = 3)",
        "select distinct a, b from t",
        "select distinct on (a, b) a, b, c from t",
        "select case when a > 0 then 'pos' else 'neg' end as sign from t",
        "create table acme.items (id uuid primary key, name varchar(100) not null, price numeric(10, 2) default 0);",
        "create index items_name on acme.items (name) where price > 0",
        "grant select, insert, update on acme.items to acme_reader",
        "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY",
        "select a from t for update",
        "select x from t where y is distinct from z",
        "select * from (select 1) s join (select 2) r on true",
        "select * from t where a = 1 -- c\n;",
        "select ((select 1))",
        "select a from t where b in (select c from u where d in (select e from v))",
        "SELECT a.\"b\".c, t.* FROM t",
        "select timestamp with time zone '2026-12-05', now()::timestamptz at time zone 'utc'",
        "select (1",
        "select 1)",
        "select 'unterminated",
        "select \"unterminated",
        "select /* unterminated",
        "select $$ unterminated\n\n",
        ") ( ( select",
        "{ \\ ? # `",
        "SELECT a FROM t WHERE x <> 1 AND y >= 2 AND z::text ->> 'k' @> '{}' AND w ~* 'a' AND v || u = 'x'",
        "select\r\n  a,\r\n  b\r\nfrom t -- crlf\r\n",
        "values (1, 2), (3, 4)",
        "explain analyze select 1",
        "select a from t where b = 1 and c = (select d from u where e = 1 and f = 2) and g = 3",
        "select f(a, (select 1), b)",
        "select 1 -- c",
        "with x as materialized (select 1) select * from x",
        "select * from t order by a nulls last fetch first 10 rows only",
        "select a from t window w as (partition by b)",
        "select x from t where a = b and -- why\n c = d",
        "select\n-- own line\na, b from t",
        "SELECT a FROM t\n  /* own line block */\nWHERE b = 1",
    ]);

    [Fact]
    public void Formats_the_example()
    {
        const string sql = "select id, name from public.accounts a join public.owners o on o.account_id = a.id and o.active where a.id = $1 order by name;";

        Assert.Equal(
            """
            SELECT
              id,
              name
            FROM public.accounts a
            JOIN public.owners o ON o.account_id = a.id
              AND o.active
            WHERE a.id = $1
            ORDER BY name;

            """,
            SqlFormatter.Format(sql));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("  \n\n ", "")]
    [InlineData("select 1", "SELECT 1\n")]
    [InlineData("\n\n  select   1  \n\n", "SELECT 1\n")]
    [InlineData("SeLeCt Name FROM Accounts", "SELECT Name\nFROM Accounts\n")]
    public void Trims_and_ends_with_one_newline(string sql, string expected) => Assert.Equal(expected, SqlFormatter.Format(sql));

    [Fact]
    public void Single_item_select_list_stays_on_the_select_line()
    {
        Assert.Equal("SELECT count(*)\nFROM t\n", SqlFormatter.Format("select count(*) from t"));
    }

    [Fact]
    public void Between_and_does_not_break()
    {
        Assert.Equal(
            """
            SELECT *
            FROM t
            WHERE a BETWEEN 1 AND 10
              AND b
              OR c

            """,
            SqlFormatter.Format("SELECT * FROM t WHERE a BETWEEN 1 AND 10 AND b OR c"));
    }

    [Fact]
    public void Subqueries_indent_and_close_on_their_own_line()
    {
        Assert.Equal(
            """
            SELECT
              a,
              (
                SELECT max(x)
                FROM y
                WHERE y.id = t.id
              ) AS m
            FROM t
            WHERE id IN (
              SELECT id
              FROM z
            )
              AND EXISTS (
                SELECT 1
                FROM w
              )

            """,
            SqlFormatter.Format("select a, (select max(x) from y where y.id = t.id) as m from t where id in (select id from z) and exists (select 1 from w)"));
    }

    [Fact]
    public void Nested_subqueries()
    {
        Assert.Equal(
            """
            SELECT a
            FROM t
            WHERE b IN (
              SELECT c
              FROM u
              WHERE d IN (
                SELECT e
                FROM v
              )
            )

            """,
            SqlFormatter.Format("select a from t where b in (select c from u where d in (select e from v))"));
    }

    [Fact]
    public void Common_table_expressions()
    {
        Assert.Equal(
            """
            WITH recent AS (
              SELECT *
              FROM orders
              WHERE created > now() - interval '1 day'
            ), big AS (
              SELECT *
              FROM recent
              WHERE total > 100
            )
            SELECT count(*)
            FROM big

            """,
            SqlFormatter.Format("with recent as (select * from orders where created > now() - interval '1 day'), big as (select * from recent where total > 100) select count(*) from big"));
    }

    [Fact]
    public void Insert_with_conflict_and_returning()
    {
        Assert.Equal(
            """
            INSERT INTO sales.orders (id, total)
            VALUES ($1, 10.5), ($2, -3)
            ON CONFLICT (id) DO UPDATE
            SET total = excluded.total
            RETURNING id;

            """,
            SqlFormatter.Format("insert into sales.orders (id, total) values ($1, 10.5), ($2, -3) on conflict (id) do update set total = excluded.total returning id;"));
    }

    [Fact]
    public void Update_and_delete()
    {
        Assert.Equal(
            "UPDATE t\nSET a = 1, b = 'x'\nWHERE id = $1\nRETURNING *\n",
            SqlFormatter.Format("update t set a = 1, b = 'x' where id = $1 returning *"));
        Assert.Equal("DELETE FROM t\nWHERE id = ANY($1)\n", SqlFormatter.Format("delete from t where id = any($1)"));
    }

    [Fact]
    public void Every_join_variant_starts_a_line()
    {
        Assert.Equal(
            """
            SELECT a
            FROM t
            LEFT OUTER JOIN u ON u.id = t.id
            CROSS JOIN v
            NATURAL JOIN w
            FULL JOIN x USING (id)
            INNER JOIN y ON y.k = x.k
              OR y.j = x.j

            """,
            SqlFormatter.Format("select a from t left outer join u on u.id = t.id cross join v natural join w full join x using (id) inner join y on y.k = x.k or y.j = x.j"));
    }

    [Fact]
    public void Group_and_order_lists_stay_on_one_line()
    {
        Assert.Equal(
            """
            SELECT
              a,
              count(*)
            FROM t
            GROUP BY a, b
            HAVING count(*) > 1
            ORDER BY a DESC, b
            LIMIT 10
            OFFSET 5

            """,
            SqlFormatter.Format("select a, count(*) from t group by a, b having count(*) > 1 order by a desc, b limit 10 offset 5"));
    }

    [Fact]
    public void Set_operations()
    {
        Assert.Equal(
            "SELECT 1\nUNION ALL\nSELECT 2\nINTERSECT\nSELECT 3\nEXCEPT\nSELECT 4\n",
            SqlFormatter.Format("select 1 union all select 2 intersect select 3 except select 4"));
    }

    [Fact]
    public void Operator_spacing()
    {
        Assert.Equal(
            """
            SELECT
              x::int,
              a.b::text[],
              arr[1],
              arr[1:2],
              -1,
              (-a),
              f(-b),
              c - -d,
              3 * -4
            FROM t

            """,
            SqlFormatter.Format("SELECT x::int, a.b::text[], arr[1], arr[1:2], -1, (-a), f(-b), c - -d, 3*-4 FROM t"));
        Assert.Equal("SELECT *\nFROM t\nWHERE a = -1\n", SqlFormatter.Format("select * from t where a=-1"));
        Assert.Equal("SELECT\n  a.\"b\".c,\n  t.*\nFROM t\n", SqlFormatter.Format("SELECT a.\"b\".c, t.* FROM t"));
    }

    [Fact]
    public void Clause_words_inside_parentheses_do_not_break()
    {
        Assert.Equal(
            "SELECT row_number() OVER (PARTITION BY a ORDER BY b)\nFROM t\n",
            SqlFormatter.Format("select row_number() over (partition by a order by b) from t"));
        Assert.Equal(
            "SELECT\n  extract(year FROM d),\n  substring(s FROM 2 FOR 3),\n  trim(BOTH FROM s)\nFROM t\n",
            SqlFormatter.Format("select extract(year from d), substring(s from 2 for 3), trim(both from s) from t"));
    }

    [Fact]
    public void Function_names_and_types_keep_their_case()
    {
        Assert.Equal(
            "SELECT\n  left(name, 3),\n  LEFT(name, 1),\n  CAST(x AS varchar(10)),\n  coalesce(a, b)\nFROM t\n",
            SqlFormatter.Format("select left(name, 3), LEFT(name, 1), cast(x as varchar(10)), coalesce(a, b) from t"));
        Assert.Equal(
            "SELECT\n  timestamp WITH time zone '2026-12-05',\n  now()::timestamptz at time zone 'utc'\n",
            SqlFormatter.Format("select timestamp with time zone '2026-12-05', now()::timestamptz at time zone 'utc'"));
    }

    [Fact]
    public void Literals_and_quoted_identifiers_are_untouched()
    {
        Assert.Equal(
            """
            SELECT
              'it''s',
              E'a\'b',
              $$ body ; $$,
              $fn$ x $fn$,
              "Mixed Case",
              U&'d\0061t',
              B'0101'
            FROM "Weird""Table"

            """,
            SqlFormatter.Format("select 'it''s', E'a\\'b', $$ body ; $$, $fn$ x $fn$, \"Mixed Case\", U&'d\\0061t', B'0101' from \"Weird\"\"Table\""));
    }

    [Fact]
    public void Comments_stay_where_they_were()
    {
        Assert.Equal(
            """
            SELECT
              a -- first
              ,
              b /* inline */
            FROM t -- trailing
            WHERE x = 1

            """,
            SqlFormatter.Format("select a -- first\n, b /* inline */ from t -- trailing\nwhere x = 1"));
        Assert.Equal(
            "SELECT x\nFROM t\nWHERE a = b\n  AND -- why\n  c = d\n",
            SqlFormatter.Format("select x from t where a = b and -- why\n c = d"));
        Assert.Equal(
            "SELECT\n  -- own line\n  a,\n  b\nFROM t\n",
            SqlFormatter.Format("select\n-- own line\na, b from t"));
        Assert.Equal(
            "SELECT a\nFROM t\n/* own line block */\nWHERE b = 1\n",
            SqlFormatter.Format("SELECT a FROM t\n  /* own line block */\nWHERE b = 1"));
    }

    [Fact]
    public void A_line_comment_never_swallows_what_follows()
    {
        Assert.Equal("SELECT *\nFROM t\nWHERE a = 1 -- c\n;\n", SqlFormatter.Format("select * from t where a = 1 -- c\n;"));
        Assert.Equal("SELECT 1 -- c\n", SqlFormatter.Format("select 1 -- c"));
    }

    [Fact]
    public void Statements_are_separated_by_a_blank_line()
    {
        Assert.Equal(
            """
            -- header
            /* block
               header */
            SELECT 1;

            -- between
            SELECT 2; -- after two

            """,
            SqlFormatter.Format("-- header\n/* block\n   header */\nselect 1;\n-- between\nselect 2; -- after two\n"));
        Assert.Equal("SELECT 1;\n\n;\n\nSELECT 2\n", SqlFormatter.Format("select 1;;select 2"));
    }

    [Fact]
    public void Distinct_stays_on_the_select_line()
    {
        Assert.Equal("SELECT DISTINCT\n  a,\n  b\nFROM t\n", SqlFormatter.Format("select distinct a, b from t"));
        Assert.Equal("SELECT DISTINCT ON (a, b)\n  a,\n  b,\n  c\nFROM t\n", SqlFormatter.Format("select distinct on (a, b) a, b, c from t"));
    }

    [Fact]
    public void Ddl_and_grant()
    {
        Assert.Equal(
            "CREATE TABLE acme.items (id uuid PRIMARY KEY, name varchar(100) NOT NULL, price numeric(10, 2) DEFAULT 0);\n",
            SqlFormatter.Format("create table acme.items (id uuid primary key, name varchar(100) not null, price numeric(10, 2) default 0);"));
        Assert.Equal("CREATE INDEX items_name ON acme.items (name)\nWHERE price > 0\n", SqlFormatter.Format("create index items_name on acme.items (name) where price > 0"));
        Assert.Equal("GRANT SELECT, INSERT, UPDATE ON acme.items TO acme_reader\n", SqlFormatter.Format("grant select, insert, update on acme.items to acme_reader"));
        Assert.Equal("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY\n", SqlFormatter.Format("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY"));
    }

    [Fact]
    public void Locking_and_distinct_from_are_not_clauses()
    {
        Assert.Equal("SELECT a\nFROM t FOR UPDATE\n", SqlFormatter.Format("select a from t for update"));
        Assert.Equal("SELECT x\nFROM t\nWHERE y IS DISTINCT FROM z\n", SqlFormatter.Format("select x from t where y is distinct from z"));
    }

    [Theory]
    [InlineData("select (1", "SELECT (1\n")]
    [InlineData("select 1)", "SELECT 1)\n")]
    [InlineData("select 'unterminated", "SELECT 'unterminated")]
    [InlineData("select /* open\n", "SELECT /* open\n")]
    [InlineData("select $$ unterminated\n\n", "SELECT $$ unterminated\n\n")]
    [InlineData(") ( ( select", ") ((\n  SELECT\n")]
    public void Tolerates_broken_sql(string sql, string expected) => Assert.Equal(expected, SqlFormatter.Format(sql));

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Is_idempotent(string sql)
    {
        var once = SqlFormatter.Format(sql);

        Assert.Equal(once, SqlFormatter.Format(once));
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Keeps_every_token_except_keyword_case(string sql)
    {
        var output = SqlFormatter.Format(sql);

        Assert.Equal(Normalised(sql), Normalised(output));
        Assert.Equal(WithoutWhitespace(sql), WithoutWhitespace(output));
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Has_no_blank_edges_or_trailing_spaces(string sql)
    {
        var output = SqlFormatter.Format(sql);
        if (output.Length == 0)
        {
            return;
        }

        // A string or comment left open at the end keeps whatever it holds, line breaks included.
        var open = SqlTokenizer.TokenizeLine(sql, SqlLexState.Normal, []).Mode != SqlLexMode.Normal;
        Assert.True(open || output.EndsWith('\n'), "No final newline");
        Assert.True(open || !output.EndsWith("\n\n", StringComparison.Ordinal), "Trailing blank line");
        Assert.False(char.IsWhiteSpace(output[0]), "Leading whitespace");
        Assert.DoesNotContain(" \n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Random_inputs_never_throw_and_keep_their_tokens()
    {
        const string alphabet = "abcEe$1.'\"\\-/*+<>=:;,()[] \n";
        string[] words = ["select ", "from ", "where ", "and ", "or ", "join ", "on ", "between ", "(select ", "with ", "--", "/*", "*/", "$$", "group by ", "order by "];
        var random = new Random(20261205);
        for (var n = 0; n < 1000; n++)
        {
            var parts = new List<string>();
            var count = random.Next(0, 25);
            for (var i = 0; i < count; i++)
            {
                parts.Add(random.Next(3) == 0 ? words[random.Next(words.Length)] : alphabet[random.Next(alphabet.Length)].ToString());
            }

            var sql = string.Concat(parts);
            var once = SqlFormatter.Format(sql);

            Assert.True(Normalised(sql).SequenceEqual(Normalised(once)), $"Tokens changed for \"{sql}\" -> \"{once}\"");
            Assert.True(once == SqlFormatter.Format(once), $"Not idempotent for \"{sql}\"");
        }
    }

    /// <summary>Non-whitespace tokens, keywords in upper case, line comments without trailing whitespace.</summary>
    private static List<(SqlTokenKind Kind, string Text)> Normalised(string sql) =>
    [
        .. SqlTokenizer.Tokenize(sql)
            .Where(t => t.Kind != SqlTokenKind.Whitespace)
            .Select(t => t.Kind switch
            {
                SqlTokenKind.Keyword => (t.Kind, t.Text(sql).ToUpperInvariant()),
                SqlTokenKind.LineComment => (t.Kind, t.Text(sql).TrimEnd()),
                _ => (t.Kind, t.Text(sql)),
            }),
    ];

    private static string WithoutWhitespace(string sql) =>
        new([.. Normalised(sql).SelectMany(t => t.Text).Where(c => !char.IsWhiteSpace(c))]);
}
