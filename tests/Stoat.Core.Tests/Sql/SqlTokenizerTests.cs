using Stoat.Core.Sql;

namespace Stoat.Core.Tests.Sql;

public sealed class SqlTokenizerTests
{
    private static (SqlTokenKind Kind, string Text)[] Significant(string sql) =>
        [.. SqlTokenizer.Tokenize(sql).Where(t => t.Kind != SqlTokenKind.Whitespace).Select(t => (t.Kind, t.Text(sql)))];

    private static (SqlTokenKind Kind, string Text) Single(string sql) => Assert.Single(Significant(sql));

    /// <summary>Inputs that stress every construct, for the coverage and line-by-line properties.</summary>
    public static readonly TheoryData<string> Tricky = new(
    [
        "",
        " ",
        "SELECT 1",
        "select a.b, \"C\"\"d\" from t where x <> 'it''s' -- done\nand y >= $1;",
        "SELECT E'it\\'s', E'a\\\\', 'plain\\' -- not a comment",
        "$$ body with $ and ' and \" $$ $fn$ inner $$ not end $fn$",
        "$1 $12 $a $ $$",
        "/* a /* b */ c */ SELECT /* unterminated",
        "/* one\ntwo /* nested\nthree */ four\n*/ x",
        "'multi\nline\nstring' after",
        "E'escape at end\\\nnext' after",
        "\"multi\nline ident\" x",
        "$tag$\nline one\nline two $ still\n$tag$ done",
        "-- comment\n-- another\nSELECT 1 -- trailing",
        "a<>b>=c::int->>'k'@>d||e!=f",
        "x+-- comment\ny",
        "x*/* comment */y",
        "1 1.5 .5 1e10 1.2E-3 0x1F 1_000 1..2 1e",
        "'unterminated",
        "\"unterminated",
        "$q$ unterminated",
        "/* unterminated",
        "{ } \\ ` # ?",
        "B'0101' X'1F' N'n' U&'d\\0061t' U&\"d\\0061t\"",
        "arr[1]=-1 AND b<-2",
        "\r\nSELECT\r\n  1;\r\n",
        "café_naïve ünïcode",
    ]);

    [Theory]
    [InlineData("SELECT", SqlTokenKind.Keyword)]
    [InlineData("orders", SqlTokenKind.Identifier)]
    [InlineData("\"Order Items\"", SqlTokenKind.QuotedIdentifier)]
    [InlineData("'text'", SqlTokenKind.StringLiteral)]
    [InlineData("42", SqlTokenKind.Number)]
    [InlineData("-- note", SqlTokenKind.LineComment)]
    [InlineData("/* note */", SqlTokenKind.BlockComment)]
    [InlineData("$1", SqlTokenKind.Parameter)]
    [InlineData("<=", SqlTokenKind.Operator)]
    [InlineData(",", SqlTokenKind.Comma)]
    [InlineData(";", SqlTokenKind.Semicolon)]
    [InlineData(".", SqlTokenKind.Dot)]
    [InlineData("(", SqlTokenKind.OpenParen)]
    [InlineData(")", SqlTokenKind.CloseParen)]
    [InlineData("{", SqlTokenKind.Other)]
    public void Recognises_every_kind(string sql, SqlTokenKind kind) => Assert.Equal((kind, sql), Single(sql));

    [Fact]
    public void Whitespace_runs_are_one_token()
    {
        var tokens = SqlTokenizer.Tokenize(" \t\r\n ");

        Assert.Equal(new SqlToken(SqlTokenKind.Whitespace, 0, 5), Assert.Single(tokens));
        Assert.True(tokens[0].IsTrivia);
    }

    [Theory]
    [InlineData("select")]
    [InlineData("SELECT")]
    [InlineData("SeLeCt")]
    [InlineData("from")]
    [InlineData("Where")]
    public void Keywords_are_case_insensitive(string word) => Assert.Equal(SqlTokenKind.Keyword, Single(word).Kind);

    [Theory]
    [InlineData("name")]
    [InlineData("value")]
    [InlineData("price$")]
    [InlineData("_tmp1")]
    [InlineData("t2$x")]
    [InlineData("café")]
    [InlineData("int4")]
    public void Identifiers_take_digits_and_dollars(string word) => Assert.Equal((SqlTokenKind.Identifier, word), Single(word));

    [Theory]
    [InlineData("\"a\"\"b\"")]
    [InlineData("\"\"\"\"")]
    [InlineData("\"select\"")]
    [InlineData("\"with space\"")]
    [InlineData("U&\"d\\0061t\"")]
    public void Quoted_identifiers_double_their_quotes(string sql) =>
        Assert.Equal((SqlTokenKind.QuotedIdentifier, sql), Single(sql));

    [Theory]
    [InlineData("'it''s'")]
    [InlineData("''")]
    [InlineData("''''")]
    [InlineData("'back\\'")]
    [InlineData("'-- not a comment'")]
    [InlineData("'/* nor this */'")]
    [InlineData("E'it\\'s'")]
    [InlineData("e'a\\\\'")]
    [InlineData("E'tab\\t and quote '' too'")]
    [InlineData("B'0101'")]
    [InlineData("X'1F'")]
    [InlineData("N'national'")]
    [InlineData("U&'d\\0061t'")]
    public void Strings_are_one_token(string sql) => Assert.Equal((SqlTokenKind.StringLiteral, sql), Single(sql));

    [Fact]
    public void A_backslash_ends_a_standard_string_but_not_an_escape_string()
    {
        Assert.Equal(
            [(SqlTokenKind.StringLiteral, "'a\\'"), (SqlTokenKind.Identifier, "b")],
            Significant("'a\\' b"));
        Assert.Equal((SqlTokenKind.StringLiteral, "E'a\\' b"), Single("E'a\\' b"));
    }

    [Theory]
    [InlineData("$$body$$")]
    [InlineData("$$ costs $5 $$")]
    [InlineData("$$it's \"fine\"$$")]
    [InlineData("$fn$ SELECT $$x$$; $fn$")]
    [InlineData("$fn$ a $ b $f$ c $fn$")]
    [InlineData("$_x1$ -- not a comment $_x1$")]
    public void Dollar_quoted_bodies_are_one_string(string sql) => Assert.Equal((SqlTokenKind.StringLiteral, sql), Single(sql));

    [Fact]
    public void Parameters_are_not_dollar_quotes()
    {
        Assert.Equal(
            [(SqlTokenKind.Parameter, "$1"), (SqlTokenKind.Operator, "+"), (SqlTokenKind.Parameter, "$23")],
            Significant("$1 + $23"));
        Assert.Equal(
            [(SqlTokenKind.Identifier, "x"), (SqlTokenKind.Operator, "="), (SqlTokenKind.Parameter, "$1"), (SqlTokenKind.Keyword, "and"), (SqlTokenKind.StringLiteral, "$$y$$")],
            Significant("x=$1 and $$y$$"));
    }

    [Fact]
    public void A_lone_dollar_is_other()
    {
        Assert.Equal([(SqlTokenKind.Other, "$"), (SqlTokenKind.Identifier, "a")], Significant("$ a"));
        Assert.Equal([(SqlTokenKind.Other, "$"), (SqlTokenKind.Identifier, "a")], Significant("$a"));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.5")]
    [InlineData(".5")]
    [InlineData("1.")]
    [InlineData("1e10")]
    [InlineData("1.2E-3")]
    [InlineData("4e+2")]
    [InlineData("0x1F")]
    [InlineData("0o17")]
    [InlineData("0b101")]
    [InlineData("1_000")]
    [InlineData("1_000.000_1")]
    public void Numbers(string sql) => Assert.Equal((SqlTokenKind.Number, sql), Single(sql));

    [Fact]
    public void Number_edges()
    {
        Assert.Equal([(SqlTokenKind.Number, "1"), (SqlTokenKind.Identifier, "e")], Significant("1e"));
        Assert.Equal([(SqlTokenKind.Number, "1"), (SqlTokenKind.Dot, "."), (SqlTokenKind.Number, ".2")], Significant("1..2"));
        Assert.Equal([(SqlTokenKind.Identifier, "a"), (SqlTokenKind.Dot, "."), (SqlTokenKind.Identifier, "b")], Significant("a.b"));
    }

    [Fact]
    public void Block_comments_nest()
    {
        Assert.Equal(
            [(SqlTokenKind.BlockComment, "/* a /* b */ c */"), (SqlTokenKind.Identifier, "x")],
            Significant("/* a /* b */ c */ x"));
    }

    [Fact]
    public void A_line_comment_stops_at_the_line_break()
    {
        Assert.Equal(
            [(SqlTokenKind.LineComment, "-- one"), (SqlTokenKind.Keyword, "SELECT"), (SqlTokenKind.LineComment, "--two")],
            Significant("-- one\nSELECT --two"));
    }

    [Fact]
    public void A_lone_carriage_return_ends_a_line_comment_as_in_postgres()
    {
        Assert.Equal(
            [(SqlTokenKind.Keyword, "SELECT"), (SqlTokenKind.Number, "1"), (SqlTokenKind.LineComment, "--x"), (SqlTokenKind.Semicolon, ";"), (SqlTokenKind.Keyword, "DELETE")],
            Significant("SELECT 1 --x\r; DELETE"));
    }

    [Theory]
    [InlineData("x€$ж$")]
    [InlineData("ж$")]
    [InlineData("a b")]
    [InlineData("€")]
    public void Every_non_ascii_character_is_an_identifier_character_as_in_postgres(string word) =>
        Assert.Equal((SqlTokenKind.Identifier, word), Single(word));

    [Fact]
    public void A_dollar_inside_an_identifier_never_opens_a_dollar_quote()
    {
        const string sql = "SELECT 1 AS x€$ж$; DELETE FROM t; SELECT 1 AS y€$ж$";
        var significant = Significant(sql);

        Assert.Equal(2, significant.Count(t => t.Kind == SqlTokenKind.Semicolon));
        Assert.DoesNotContain(significant, t => t.Kind == SqlTokenKind.StringLiteral);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData(" ")]
    public void Unicode_spaces_are_not_whitespace_to_postgres(string space) =>
        Assert.Equal(SqlTokenKind.Identifier, Single(space).Kind);

    [Theory]
    [InlineData("<>")]
    [InlineData(">=")]
    [InlineData("::")]
    [InlineData("->>")]
    [InlineData("@>")]
    [InlineData("||")]
    [InlineData("!=")]
    [InlineData("~*")]
    [InlineData("#>>")]
    [InlineData("@-")]
    public void Operators_are_maximal_runs(string op) => Assert.Equal((SqlTokenKind.Operator, op), Single(op));

    [Fact]
    public void Comment_starts_end_an_operator_run()
    {
        Assert.Equal(
            [(SqlTokenKind.Identifier, "x"), (SqlTokenKind.Operator, "+"), (SqlTokenKind.LineComment, "-- c")],
            Significant("x+-- c"));
        Assert.Equal(
            [(SqlTokenKind.Identifier, "x"), (SqlTokenKind.Operator, "*"), (SqlTokenKind.BlockComment, "/* c */"), (SqlTokenKind.Identifier, "y")],
            Significant("x*/* c */y"));
    }

    [Fact]
    public void Trailing_minus_or_plus_leaves_an_operator_like_postgres()
    {
        Assert.Equal(
            [(SqlTokenKind.Identifier, "x"), (SqlTokenKind.Operator, "="), (SqlTokenKind.Operator, "-"), (SqlTokenKind.Number, "1")],
            Significant("x=-1"));
        Assert.Equal(
            [(SqlTokenKind.Identifier, "x"), (SqlTokenKind.Operator, "<"), (SqlTokenKind.Operator, "-"), (SqlTokenKind.Number, "2")],
            Significant("x<-2"));

        // An operator with one of ~ ! @ # % ^ & | ` ? may end in - or +.
        Assert.Equal((SqlTokenKind.Operator, "@-"), Significant("x@-y")[1]);
    }

    [Fact]
    public void Subscript_brackets_are_single_tokens()
    {
        Assert.Equal(
            [
                (SqlTokenKind.Identifier, "a"), (SqlTokenKind.Operator, "["), (SqlTokenKind.Number, "1"), (SqlTokenKind.Operator, "]"),
                (SqlTokenKind.Operator, "="), (SqlTokenKind.Operator, "-"), (SqlTokenKind.Number, "1"),
            ],
            Significant("a[1]=-1"));
    }

    [Theory]
    [InlineData("'abc", SqlTokenKind.StringLiteral)]
    [InlineData("E'abc\\", SqlTokenKind.StringLiteral)]
    [InlineData("\"abc", SqlTokenKind.QuotedIdentifier)]
    [InlineData("/* abc /* def */", SqlTokenKind.BlockComment)]
    [InlineData("$$abc", SqlTokenKind.StringLiteral)]
    [InlineData("$t$abc $t", SqlTokenKind.StringLiteral)]
    public void Unterminated_constructs_run_to_the_end(string sql, SqlTokenKind kind) => Assert.Equal((kind, sql), Single(sql));

    [Theory]
    [MemberData(nameof(Tricky))]
    public void Tokens_cover_the_input_exactly(string sql) => AssertCovers(sql, SqlTokenizer.Tokenize(sql));

    [Fact]
    public void Random_inputs_are_covered_and_tokenize_the_same_line_by_line()
    {
        const string alphabet = "abcEexU&$1209_.'\"\\-/*+<>=:;,()[]@#!~ \t\n\r{}é";
        var random = new Random(20261205);
        for (var n = 0; n < 2000; n++)
        {
            var chars = new char[random.Next(0, 40)];
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = alphabet[random.Next(alphabet.Length)];
            }

            var sql = new string(chars);
            AssertCovers(sql, SqlTokenizer.Tokenize(sql));
            AssertLineByLineMatches(sql);
        }
    }

    [Theory]
    [MemberData(nameof(Tricky))]
    public void Line_by_line_tokenizing_matches_the_whole_text(string sql) => AssertLineByLineMatches(sql);

    [Theory]
    [InlineData("/* a\nb */ x", SqlLexMode.BlockComment)]
    [InlineData("/* a /* b\nc */ d\ne */ x", SqlLexMode.BlockComment)]
    [InlineData("'a\nb' x", SqlLexMode.StringLiteral)]
    [InlineData("E'a\\\nb' x", SqlLexMode.StringLiteral)]
    [InlineData("\"a\nb\" x", SqlLexMode.QuotedIdentifier)]
    [InlineData("$$a\nb$$ x", SqlLexMode.DollarString)]
    [InlineData("$fn$a\n$\nb$fn$ x", SqlLexMode.DollarString)]
    public void Each_multi_line_mode_carries_over(string sql, SqlLexMode mode)
    {
        var first = sql[..sql.IndexOf('\n', StringComparison.Ordinal)];

        var state = SqlTokenizer.TokenizeLine(first, SqlLexState.Normal, []);

        Assert.Equal(mode, state.Mode);
        AssertLineByLineMatches(sql);
    }

    [Fact]
    public void Nested_comment_depth_carries_over()
    {
        var state = SqlTokenizer.TokenizeLine("/* a /* b", SqlLexState.Normal, []);
        Assert.Equal(new SqlLexState(SqlLexMode.BlockComment, 2), state);

        state = SqlTokenizer.TokenizeLine("*/", state, []);
        Assert.Equal(new SqlLexState(SqlLexMode.BlockComment, 1), state);

        var tokens = new List<SqlToken>();
        state = SqlTokenizer.TokenizeLine("*/ x", state, tokens);
        Assert.Equal(SqlLexState.Normal, state);
        Assert.Equal(SqlTokenKind.Identifier, tokens[^1].Kind);
    }

    [Fact]
    public void Escape_strings_and_dollar_tags_carry_their_details()
    {
        Assert.Equal(new SqlLexState(SqlLexMode.StringLiteral, Escapes: true), SqlTokenizer.TokenizeLine("E'a", SqlLexState.Normal, []));
        Assert.Equal(new SqlLexState(SqlLexMode.StringLiteral), SqlTokenizer.TokenizeLine("'a", SqlLexState.Normal, []));
        Assert.Equal(new SqlLexState(SqlLexMode.DollarString, DollarTag: "$fn$"), SqlTokenizer.TokenizeLine("$fn$ a $$", SqlLexState.Normal, []));
    }

    [Fact]
    public void Empty_lines_keep_the_state()
    {
        var inside = new SqlLexState(SqlLexMode.DollarString, DollarTag: "$$");
        var tokens = new List<SqlToken>();

        Assert.Equal(inside, SqlTokenizer.TokenizeLine("", inside, tokens));
        Assert.Empty(tokens);
    }

    [Fact]
    public void A_line_comment_does_not_continue()
    {
        Assert.Equal(SqlLexState.Normal, SqlTokenizer.TokenizeLine("SELECT 1 -- note '", SqlLexState.Normal, []));
    }

    private static void AssertCovers(string sql, IReadOnlyList<SqlToken> tokens)
    {
        var at = 0;
        foreach (var token in tokens)
        {
            Assert.True(token.Start == at, $"Gap or overlap at {at} in {Show(sql)}");
            Assert.True(token.Length > 0, $"Empty token at {at} in {Show(sql)}");
            at = token.End;
        }

        Assert.True(at == sql.Length, $"Tokens end at {at}, not {sql.Length}, in {Show(sql)}");
    }

    /// <summary>
    /// Tokenizes <paramref name="sql"/> one line at a time, carrying the state, and checks every character gets the
    /// same kind as when the whole text is tokenized. Line breaks themselves are not compared.
    /// </summary>
    private static void AssertLineByLineMatches(string sql)
    {
        var whole = KindPerChar(sql.Length, SqlTokenizer.Tokenize(sql), 0, null);

        var byLine = new SqlTokenKind?[sql.Length];
        var state = SqlLexState.Normal;
        var lineStart = 0;
        while (true)
        {
            var lineEnd = sql.IndexOf('\n', lineStart);
            var end = lineEnd < 0 ? sql.Length : lineEnd;
            var tokens = new List<SqlToken>();
            state = SqlTokenizer.TokenizeLine(sql.AsSpan(lineStart, end - lineStart), state, tokens);
            AssertCovers(sql[lineStart..end], tokens);
            KindPerChar(sql.Length, tokens, lineStart, byLine);
            if (lineEnd < 0)
            {
                break;
            }

            lineStart = lineEnd + 1;
        }

        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] != '\n')
            {
                Assert.True(whole[i] == byLine[i], $"Char {i} is {whole[i]} whole but {byLine[i]} by line in {Show(sql)}");
            }
        }
    }

    private static SqlTokenKind?[] KindPerChar(int length, IEnumerable<SqlToken> tokens, int offset, SqlTokenKind?[]? into)
    {
        into ??= new SqlTokenKind?[length];
        foreach (var token in tokens)
        {
            for (var i = token.Start; i < token.End; i++)
            {
                into[offset + i] = token.Kind;
            }
        }

        return into;
    }

    private static string Show(string sql) => "\"" + sql.Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal) + "\"";
}
