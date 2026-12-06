using System.Diagnostics;
using Stoat.Core.Schema;
using Stoat.Core.Sql;

namespace Stoat.Core.Tests.Sql;

public sealed class SqlCompletionTests
{
    private readonly Snapshot _catalog = Snapshot.Sample();

    [Fact]
    public void After_from_offers_tables_then_schemas()
    {
        var r = Complete("SELECT * FROM |");

        Assert.Equal(CompletionContext.Relation, r.Context);
        Assert.False(r.IsIntrospecting);
        Assert.Equal(["accounts", "customers", "orders", "audit", "public", "sales"], r.Items.Select(i => i.Label));
        Assert.Equal(["T", "T", "T", "S", "S", "S"], r.Items.Select(i => i.Glyph));
        var orders = r.Items.Single(i => i.Label == "orders");
        Assert.Equal("sales.orders", orders.InsertText);
        Assert.Equal("sales · ~62,410", orders.Detail);
        Assert.Equal("sales.orders · table · ~62,410 rows", orders.Doc);
        Assert.Equal("accounts", r.Items[0].InsertText);
    }

    [Theory]
    [InlineData("SELECT * FROM a JOIN |")]
    [InlineData("UPDATE |")]
    [InlineData("INSERT INTO |")]
    [InlineData("DELETE FROM |")]
    [InlineData("SELECT * FROM accounts, |")]
    [InlineData("select * from accounts a, sales.orders o, |")]
    public void Relation_positions(string sql) => Assert.Equal(CompletionContext.Relation, Complete(sql).Context);

    [Fact]
    public void A_comma_in_the_select_list_is_not_a_relation_position()
    {
        var r = Complete("SELECT id, | FROM public.accounts");

        Assert.Equal(CompletionContext.General, r.Context);
        Assert.Equal("id", r.Items[0].Label);
    }

    [Fact]
    public void Prefix_matches_come_before_substring_matches()
    {
        var r = Complete("SELECT * FROM cust|");

        Assert.Equal(["customers"], r.Items.Select(i => i.Label));
        Assert.Equal((0, 4), (r.Items[0].MatchStart, r.Items[0].MatchLength));
        Assert.Equal(14, r.ReplaceStart);
        Assert.Equal(4, r.ReplaceLength);

        var s = Complete("SELECT * FROM o|");
        Assert.Equal(["orders", "accounts", "customers"], s.Items.Select(i => i.Label));
    }

    [Fact]
    public void The_whole_word_is_replaced_even_with_the_caret_inside_it()
    {
        var r = Complete("SELECT * FROM ord|ers");

        Assert.Equal("ord", r.Prefix);
        Assert.Equal(6, r.ReplaceLength);
    }

    [Fact]
    public void After_an_alias_dot_offers_that_tables_columns()
    {
        var r = Complete("SELECT o.| FROM sales.orders o JOIN sales.customers c ON c.id = o.customer_id");

        Assert.Equal(CompletionContext.Member, r.Context);
        Assert.Equal(["customer_id", "id", "note"], r.Items.Select(i => i.Label));
        var fk = r.Items.Single(i => i.Label == "customer_id");
        Assert.Equal("uuid", fk.Detail);
        Assert.Equal("sales.orders.customer_id · uuid · not null · → sales.customers.id", fk.Doc);
        Assert.Equal("columns of orders", r.Searched);
    }

    [Theory]
    [InlineData("SELECT accounts.| FROM accounts")]
    [InlineData("SELECT a.| FROM accounts AS a")]
    [InlineData("SELECT public.accounts.| FROM public.accounts")]
    public void Table_name_alias_and_schema_qualified_members(string sql)
    {
        var r = Complete(sql);
        Assert.Equal(CompletionContext.Member, r.Context);
        Assert.Equal(["id", "owner_name"], r.Items.Select(i => i.Label));
    }

    [Fact]
    public void After_a_schema_dot_offers_its_tables_unqualified()
    {
        var r = Complete("SELECT * FROM sales.|");

        Assert.Equal(CompletionContext.Relation, r.Context);
        Assert.Equal(["customers", "orders"], r.Items.Select(i => i.Label));
        Assert.Equal("customers", r.Items[0].InsertText);
    }

    [Fact]
    public void Elsewhere_columns_in_scope_come_before_functions_and_keywords()
    {
        var r = Complete("SELECT cu| FROM sales.orders");

        Assert.Equal(CompletionContext.General, r.Context);
        Assert.Equal(
            ["customer_id", "current_setting", "current_date", "current_time", "current_timestamp", "current_user"],
            r.Items.Take(6).Select(i => i.Label));
        Assert.Equal([CompletionKind.Column, CompletionKind.Function], r.Items.Take(2).Select(i => i.Kind));

        // Then substring matches, in the same kind order.
        Assert.Equal("concurrently", r.Items[6].Label);
    }

    [Fact]
    public void A_prefix_match_of_any_kind_beats_a_substring_match_of_a_better_kind()
    {
        var r = Complete("SELECT no| FROM sales.orders");

        Assert.Equal("note", r.Items[0].Label);
        var nowAt = r.Items.ToList().FindIndex(i => i.Label == "now");
        var substringColumn = r.Items.ToList().FindIndex(i => i.Label == "customer_id");
        Assert.Equal(-1, substringColumn); // "customer_id" does not contain "no".
        Assert.True(nowAt > 0);
    }

    [Fact]
    public void Keywords_follow_the_case_being_typed()
    {
        Assert.Contains(Complete("sel|").Items, i => i.Label == "select");
        Assert.Contains(Complete("SEL|").Items, i => i.Label == "SELECT");
        Assert.Contains(Complete("|").Items, i => i.Label == "SELECT");
    }

    [Fact]
    public void Nothing_is_offered_inside_strings_comments_or_quoted_identifiers()
    {
        Assert.Equal(CompletionContext.None, Complete("SELECT 'ab|").Context);
        Assert.Equal(CompletionContext.None, Complete("SELECT 'a|b'").Context);
        Assert.Equal(CompletionContext.None, Complete("-- from |").Context);
        Assert.Equal(CompletionContext.None, Complete("/* from | */").Context);
        Assert.Equal(CompletionContext.None, Complete("SELECT \"Or|").Context);
        Assert.NotEqual(CompletionContext.None, Complete("SELECT 'a' |").Context);
    }

    [Fact]
    public void While_tables_are_not_loaded_only_keywords_are_offered_and_the_schemas_are_named()
    {
        var partial = Snapshot.Sample();
        partial.Tables.Remove("sales");

        var r = SqlCompletion.Complete("SELECT * FROM ", 14, partial);

        Assert.True(r.IsIntrospecting);
        Assert.Equal(["sales"], r.MissingSchemas);
        Assert.All(r.Items, i => Assert.Equal(CompletionKind.Keyword, i.Kind));
    }

    [Fact]
    public void While_columns_are_not_loaded_the_schema_is_named()
    {
        var partial = Snapshot.Sample();
        partial.Details.Remove("sales");

        var r = SqlCompletion.Complete("SELECT  FROM sales.orders", 7, partial);

        Assert.True(r.IsIntrospecting);
        Assert.Equal(["sales"], r.MissingSchemas);
    }

    [Fact]
    public void Without_a_catalogue_relation_positions_ask_for_the_schema_list()
    {
        var r = SqlCompletion.Complete("SELECT * FROM ", 14, null);

        Assert.True(r.NeedsSchemaList);
        Assert.NotEmpty(r.Items);
    }

    [Fact]
    public void Without_a_catalogue_general_positions_still_offer_functions_and_keywords()
    {
        var r = SqlCompletion.Complete("SELECT cou", 10, null);

        Assert.False(r.IsIntrospecting);
        Assert.Equal("count", r.Items[0].Label);
    }

    [Fact]
    public void Schemas_without_usage_are_listed_but_their_tables_are_not_requested()
    {
        var r = Complete("SELECT * FROM aud|");

        var audit = Assert.Single(r.Items);
        Assert.Equal(CompletionKind.Schema, audit.Kind);
        Assert.EndsWith("no USAGE privilege", audit.Doc, StringComparison.Ordinal);
        Assert.False(r.IsIntrospecting);
    }

    [Fact]
    public void Names_that_need_quotes_are_inserted_quoted()
    {
        var catalog = Snapshot.Sample();
        catalog.Tables["public"].Add(new TableSummary("public", "Order Items", TableKind.Table, null));

        var r = SqlCompletion.Complete("SELECT * FROM Ord", 17, catalog);

        Assert.Equal("\"Order Items\"", r.Items.Single(i => i.Label == "Order Items").InsertText);
    }

    [Fact]
    public void Only_the_statement_at_the_caret_is_in_scope()
    {
        var r = Complete("SELECT * FROM sales.orders; SELECT cu| FROM public.accounts");

        Assert.DoesNotContain(r.Items, i => i.Label == "customer_id");
    }

    [Fact]
    public void Table_references_read_aliases_and_comma_lists()
    {
        const string sql = "SELECT * FROM public.accounts a, sales.orders AS o LEFT JOIN \"Weird\" w ON true WHERE x = 1";
        var tokens = SqlTokenizer.Tokenize(sql);

        var refs = SqlCompletion.TableReferences(sql, tokens, 0, tokens.Count);

        Assert.Equal(
            [new TableReference("public", "accounts", "a"), new TableReference("sales", "orders", "o"), new TableReference(null, "Weird", "w")],
            refs);
    }

    [Fact]
    public void Answers_from_a_large_cached_catalogue_well_under_50_ms()
    {
        var big = Snapshot.Large(schemas: 20, tablesPerSchema: 200, columnsPerTable: 25);
        const string sql = "SELECT t.c1, | FROM s3.t42 t JOIN s7.t9 u ON u.c1 = t.c1 WHERE t.c2 > 0";
        var caret = sql.IndexOf('|', StringComparison.Ordinal);
        var text = sql.Remove(caret, 1);
        SqlCompletion.Complete("SELECT * FROM t1", 16, big); // Warm up.
        SqlCompletion.Complete(text, caret, big);

        var times = new List<double>();
        for (var i = 0; i < 9; i++)
        {
            var sw = Stopwatch.StartNew();
            SqlCompletion.Complete("SELECT * FROM t1", 16, big);
            SqlCompletion.Complete(text, caret, big);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        var limitMs = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) ? 250 : 50;
        Assert.True(times[4] < limitMs, $"Median {times[4]:F1} ms for two completions over 4,000 tables.");
    }

    [Fact]
    public void Unquoted_identifiers_fold_to_lower_case()
    {
        var fromAlias = Complete("SELECT O.| FROM sales.ORDERS O");
        Assert.Equal(CompletionContext.Member, fromAlias.Context);
        Assert.Equal(["customer_id", "id", "note"], fromAlias.Items.Select(i => i.Label));

        var fromSchema = Complete("SELECT * FROM PUBLIC.|");
        Assert.Equal(CompletionContext.Relation, fromSchema.Context);
        Assert.Equal(["accounts"], fromSchema.Items.Select(i => i.Label));
    }

    [Fact]
    public void Self_join_does_not_duplicate_columns()
    {
        var r = Complete("SELECT | FROM public.accounts a JOIN public.accounts b ON a.id = b.id");
        Assert.Single(r.Items, i => i.Kind == CompletionKind.Column && i.Label == "owner_name");
    }

    [Theory]
    [InlineData("SELECT E'|")]
    [InlineData("SELECT 'foo''|")]
    [InlineData("SELECT E'foo\\'|")]
    [InlineData("SELECT /* /* */ |")]
    [InlineData("SELECT \"foo\"\"|")]
    [InlineData("SELECT $tag$|")]
    [InlineData("SELECT $tag$abc$|")]
    public void Unterminated_constructs_suppress_completion(string sqlWithCaret) =>
        Assert.Equal(CompletionContext.None, Complete(sqlWithCaret).Context);

    private CompletionResult Complete(string withCaret)
    {
        var caret = withCaret.IndexOf('|', StringComparison.Ordinal);
        return SqlCompletion.Complete(withCaret.Remove(caret, 1), caret, _catalog);
    }

    private sealed class Snapshot : ISchemaSnapshot
    {
        public List<SchemaSummary> SchemaList { get; } = [];

        public Dictionary<string, List<TableSummary>> Tables { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Dictionary<string, TableDetail>> Details { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<SchemaSummary>? Schemas => SchemaList;

        public static Snapshot Sample()
        {
            var s = new Snapshot();
            s.SchemaList.AddRange([new("audit", 3, false), new("public", 1, true), new("sales", 2, true)]);
            s.Tables["public"] = [new("public", "accounts", TableKind.Table, 6)];
            s.Tables["sales"] = [new("sales", "orders", TableKind.Table, 62410), new("sales", "customers", TableKind.Table, 18204)];
            s.Details["public"] = new(StringComparer.Ordinal)
            {
                ["accounts"] = new([new("id", 1, "uuid", false, true, false, null), new("owner_name", 2, "text", true, false, false, null)], []),
            };
            s.Details["sales"] = new(StringComparer.Ordinal)
            {
                ["orders"] = new(
                    [
                        new("id", 1, "uuid", false, true, false, null),
                        new("customer_id", 2, "uuid", false, false, false, new ForeignKeyTarget("sales", "customers", "id")),
                        new("note", 3, "text", true, false, false, null),
                    ],
                    []),
                ["customers"] = new([new("id", 1, "uuid", false, true, false, null), new("email", 2, "character varying(255)", false, false, true, null)], []),
            };
            return s;
        }

        public static Snapshot Large(int schemas, int tablesPerSchema, int columnsPerTable)
        {
            var s = new Snapshot();
            for (var i = 0; i < schemas; i++)
            {
                var name = "s" + i;
                s.SchemaList.Add(new(name, tablesPerSchema, true));
                s.Tables[name] = [.. Enumerable.Range(0, tablesPerSchema).Select(t => new TableSummary(name, "t" + t, TableKind.Table, t * 10L))];
                s.Details[name] = Enumerable.Range(0, tablesPerSchema).ToDictionary(
                    t => "t" + t,
                    _ => new TableDetail([.. Enumerable.Range(0, columnsPerTable).Select(c => new ColumnInfo("c" + c, c + 1, "integer", true, c == 0, false, null))], []),
                    StringComparer.Ordinal);
            }

            return s;
        }

        public IReadOnlyList<TableSummary>? TablesOf(string schema) => Tables.GetValueOrDefault(schema);

        public TableDetail? DetailOf(string schema, string table) => Details.GetValueOrDefault(schema)?.GetValueOrDefault(table);
    }
}
