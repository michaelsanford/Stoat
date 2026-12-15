namespace Stoat.Core.Sql;

/// <summary>What a statement does, read from its leading keywords.</summary>
public enum StatementKind
{
    /// <summary>Reads data: <c>SELECT</c>, <c>VALUES</c>, <c>TABLE</c>, <c>SHOW</c>, a read-only <c>WITH</c>, <c>COPY ... TO</c>.</summary>
    Query,

    /// <summary>Changes data: <c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, <c>COPY ... FROM</c>, a <c>WITH</c> holding any of these.</summary>
    Write,

    /// <summary>Changes schema or privileges: <c>CREATE</c>, <c>ALTER</c>, <c>DROP</c>, <c>TRUNCATE</c>, <c>GRANT</c>, <c>REVOKE</c>, <c>COMMENT</c>, <c>REINDEX</c>, <c>SELECT ... INTO</c>.</summary>
    Ddl,

    /// <summary>Transaction control: <c>BEGIN</c>, <c>START TRANSACTION</c>, <c>COMMIT</c>, <c>END</c>, <c>ROLLBACK</c>, <c>ABORT</c>, <c>SAVEPOINT</c>, <c>RELEASE</c>.</summary>
    Transaction,

    /// <summary>Session state: <c>SET</c>, <c>RESET</c>, <c>DISCARD</c>.</summary>
    Session,

    /// <summary><c>EXPLAIN</c>, with or without <c>ANALYZE</c>.</summary>
    Explain,

    /// <summary>Anything else: <c>CALL</c>, <c>DO</c>, <c>ANALYZE</c>, <c>VACUUM</c>, <c>LOCK</c>, unknown words.</summary>
    Other,
}

/// <summary>
/// One statement in a script: where it is (from its first token to its last, without the terminating semicolon or
/// any comment before it), what kind it is and a short upper-case verb such as <c>SELECT</c> or <c>CREATE TABLE</c>.
/// </summary>
public readonly record struct SqlStatement(int Start, int Length, StatementKind Kind, string Verb)
{
    private readonly bool _analyzesWrite;

    /// <summary>A statement that may be an <c>EXPLAIN ANALYZE</c> of a write.</summary>
    /// <param name="start">Offset of the first token.</param>
    /// <param name="length">Length up to the end of the last token.</param>
    /// <param name="kind">What the statement does.</param>
    /// <param name="verb">Short upper-case verb.</param>
    /// <param name="analyzesWrite">
    /// True when this is an <c>EXPLAIN ANALYZE</c> whose explained statement is a <see cref="StatementKind.Write"/> or
    /// <see cref="StatementKind.Ddl"/>; ignored for other kinds.
    /// </param>
    public SqlStatement(int start, int length, StatementKind kind, string verb, bool analyzesWrite)
        : this(start, length, kind, verb) => _analyzesWrite = analyzesWrite;

    public int End => Start + Length;

    /// <summary>
    /// Changes data or schema: a <see cref="StatementKind.Write"/> or <see cref="StatementKind.Ddl"/>, or an
    /// <c>EXPLAIN ANALYZE</c> of one (which executes the statement).
    /// </summary>
    public bool IsWrite => Kind is StatementKind.Write or StatementKind.Ddl || (Kind == StatementKind.Explain && _analyzesWrite);

    /// <summary>
    /// Whether the statement writes or can invoke arbitrary write/DDL work (<c>DO</c>, <c>CALL</c>, <c>EXECUTE</c>):
    /// used by confirmation guards on writable connections.
    /// </summary>
    public bool MayWrite => IsWrite || Verb is "DO" or "CALL" or "EXECUTE";

    public string Text(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Substring(Start, Length);
    }
}

/// <summary>
/// Splits a script into statements and classifies them, on top of <see cref="SqlTokenizer"/>. Never throws on malformed
/// SQL: unterminated strings and comments run to the end as the tokenizer reads them. Linear in the text length.
/// </summary>
public static class SqlStatements
{
    /// <summary>
    /// The statements in <paramref name="text"/>, in order. Statements end at semicolons outside parentheses (semicolons
    /// in strings, quoted identifiers, comments and dollar-quoted bodies do not count). Each range runs from the first
    /// token to the last token, so comments before a statement are excluded and comments inside it are included.
    /// Empty statements (only comments or whitespace, or <c>;;</c>) are omitted.
    /// </summary>
    public static IReadOnlyList<SqlStatement> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = SplitCore(text);
        var statements = new SqlStatement[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            statements[i] = parts[i].Statement;
        }

        return statements;
    }

    /// <summary>
    /// The statement to run for a caret position, or null when the text has no statements.
    /// </summary>
    /// <remarks>
    /// A statement owns the caret from its start to just after its terminating semicolon (or its last token when it has
    /// none); when two ranges touch, the earlier statement wins, so a caret right after <c>;</c> picks the statement the
    /// semicolon ends. A caret in whitespace or comments between statements picks the preceding statement when it is
    /// still on the line where that statement ends, otherwise the next statement. After the last statement it picks
    /// the last statement. A caret outside the text is clamped to it.
    /// </remarks>
    public static SqlStatement? At(string text, int caret)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = SplitCore(text);
        if (parts.Count == 0)
        {
            return null;
        }

        caret = Math.Clamp(caret, 0, text.Length);
        Part? previous = null;
        foreach (var part in parts)
        {
            if (caret < part.Statement.Start)
            {
                return previous is { } before && text.AsSpan(before.Reach, caret - before.Reach).IndexOfAny('\n', '\r') < 0
                    ? before.Statement
                    : part.Statement;
            }

            if (caret <= part.Reach)
            {
                return part.Statement;
            }

            previous = part;
        }

        return parts[^1].Statement;
    }

    /// <summary>
    /// The kind and verb of one statement, read from its first keywords (case-insensitive, after leading comments and
    /// opening parentheses). See <see cref="StatementKind"/> for the rules.
    /// </summary>
    public static (StatementKind Kind, string Verb) Classify(string statementText)
    {
        ArgumentNullException.ThrowIfNull(statementText);
        var significant = Significant(SqlTokenizer.Tokenize(statementText));
        var result = new Reader(statementText, significant).Classify(0, significant.Count);
        return (result.Kind, result.Verb);
    }

    /// <summary>A statement and where its caret range ends (after its semicolon, when it has one).</summary>
    private readonly record struct Part(SqlStatement Statement, int Reach);

    private readonly record struct Classification(StatementKind Kind, string Verb, bool AnalyzesWrite = false);

    private static List<SqlToken> Significant(IReadOnlyList<SqlToken> tokens) =>
        [.. tokens.Where(t => !t.IsTrivia)];

    private static List<Part> SplitCore(string text)
    {
        var tokens = Significant(SqlTokenizer.Tokenize(text));
        var reader = new Reader(text, tokens);
        var parts = new List<Part>();
        var depth = 0;
        var first = -1;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            switch (token.Kind)
            {
                case SqlTokenKind.OpenParen:
                    depth++;
                    break;
                case SqlTokenKind.CloseParen:
                    depth = Math.Max(0, depth - 1);
                    break;
                case SqlTokenKind.Semicolon when depth == 0:
                    if (first >= 0)
                    {
                        parts.Add(Make(reader, first, i, token.End));
                        first = -1;
                    }

                    continue;
                default:
                    break;
            }

            if (first < 0)
            {
                first = i;
            }
        }

        if (first >= 0)
        {
            parts.Add(Make(reader, first, tokens.Count, reach: -1));
        }

        return parts;
    }

    private static Part Make(Reader reader, int from, int to, int reach)
    {
        var start = reader.Tokens[from].Start;
        var end = reader.Tokens[to - 1].End;
        var c = reader.Classify(from, to);
        return new Part(new SqlStatement(start, end - start, c.Kind, c.Verb, c.AnalyzesWrite), reach < 0 ? end : reach);
    }

    /// <summary>Reads statement shapes from significant (non-trivia) tokens; ranges are [from, to) token indexes.</summary>
    private readonly struct Reader(string text, List<SqlToken> tokens)
    {
        public List<SqlToken> Tokens => tokens;

        public Classification Classify(int from, int to)
        {
            var c = ClassifySingle(from, to);

            // If unbalanced '(' caused SplitCore to keep trailing '; <stmt>' in one piece (outside CREATE RULE),
            // classify any write/DDL segment after ';' so safety guards cannot be bypassed.
            if (c.Kind is not (StatementKind.Write or StatementKind.Ddl)
                && !(c.Kind == StatementKind.Ddl && c.Verb == "CREATE RULE"))
            {
                for (var k = from; k < to; k++)
                {
                    if (tokens[k].Kind == SqlTokenKind.Semicolon && k + 1 < to)
                    {
                        var tail = ClassifySingle(k + 1, to);
                        if (tail.Kind is StatementKind.Write or StatementKind.Ddl
                            || (tail.Kind == StatementKind.Explain && tail.AnalyzesWrite)
                            || tail.Verb is "DO" or "CALL" or "EXECUTE")
                        {
                            return tail;
                        }
                    }
                }
            }

            return c;
        }

        private Classification ClassifySingle(int from, int to)
        {
            var i = from;
            while (i < to && tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                i++;
            }

            if (!IsWord(i, to))
            {
                return new(StatementKind.Other, string.Empty);
            }

            var word = Upper(i);
            return word switch
            {
                "SELECT" => HasTopLevel(i + 1, to, "INTO")
                    ? new(StatementKind.Ddl, "SELECT INTO")
                    : new(StatementKind.Query, word),
                "VALUES" or "TABLE" or "SHOW" => new(StatementKind.Query, word),
                "WITH" => ClassifyWith(i, to),
                "INSERT" or "UPDATE" or "DELETE" or "MERGE" => new(StatementKind.Write, word),
                "COPY" => ClassifyCopy(i, to),
                "CREATE" or "ALTER" or "DROP" => ClassifyObjectDdl(word, i, to),
                "TRUNCATE" or "GRANT" or "REVOKE" or "REINDEX" or "REFRESH" or "CLUSTER" or "REASSIGN" or "IMPORT" or "SECURITY" =>
                    new(StatementKind.Ddl, word),
                "COMMENT" => new(StatementKind.Ddl, "COMMENT ON"),
                "PREPARE" when Is(i + 1, to, "TRANSACTION") => new(StatementKind.Transaction, "PREPARE TRANSACTION"),
                "COMMIT" when Is(i + 1, to, "PREPARED") => new(StatementKind.Transaction, "COMMIT PREPARED"),
                "ROLLBACK" when Is(i + 1, to, "PREPARED") => new(StatementKind.Transaction, "ROLLBACK PREPARED"),
                "BEGIN" or "COMMIT" or "END" or "ROLLBACK" or "ABORT" or "SAVEPOINT" or "RELEASE" =>
                    new(StatementKind.Transaction, word),
                "START" when Is(i + 1, to, "TRANSACTION") => new(StatementKind.Transaction, "START TRANSACTION"),
                "SET" or "RESET" or "DISCARD" => new(StatementKind.Session, word),
                "EXPLAIN" => ClassifyExplain(i, to),
                _ => new(StatementKind.Other, word),
            };
        }

        // WITH [RECURSIVE] name [(cols)] AS [[NOT] MATERIALIZED] (body) [SEARCH ...] [CYCLE ...], ... main
        private Classification ClassifyWith(int with, int to)
        {
            var j = with + 1;
            if (Is(j, to, "RECURSIVE"))
            {
                j++;
            }

            string? cteWrite = null;
            while (j < to && tokens[j].Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword or SqlTokenKind.QuotedIdentifier)
            {
                j++;
                if (j < to && tokens[j].Kind == SqlTokenKind.OpenParen)
                {
                    j = SkipGroup(j, to);
                }

                if (!Is(j, to, "AS"))
                {
                    break;
                }

                j++;
                if (Is(j, to, "NOT"))
                {
                    j++;
                }

                if (Is(j, to, "MATERIALIZED"))
                {
                    j++;
                }

                if (j >= to || tokens[j].Kind != SqlTokenKind.OpenParen)
                {
                    break;
                }

                var after = SkipGroup(j, to);
                var bodyEnd = after > j + 1 && tokens[after - 1].Kind == SqlTokenKind.CloseParen ? after - 1 : after;
                var body = Classify(j + 1, bodyEnd);
                if (cteWrite is null && body.Kind == StatementKind.Write)
                {
                    cteWrite = body.Verb;
                }

                j = after;

                // SEARCH {BREADTH|DEPTH} FIRST BY col1, col2 SET ord
                // CYCLE col1, col2 SET mark [TO val DEFAULT val] USING path
                // Skip past BY column-list commas so multi-column SEARCH/CYCLE does not split the CTE list prematurely.
                while (j < to)
                {
                    if (Is(j, to, "SEARCH") || Is(j, to, "CYCLE"))
                    {
                        var isCycle = Is(j, to, "CYCLE");
                        j++;
                        if (isCycle)
                        {
                            while (j < to && !Is(j, to, "SET"))
                            {
                                j++;
                            }
                        }
                        else
                        {
                            while (j < to && !Is(j, to, "BY"))
                            {
                                j++;
                            }

                            if (Is(j, to, "BY"))
                            {
                                j++;
                                while (j < to && !Is(j, to, "SET"))
                                {
                                    j++;
                                }
                            }
                        }

                        if (Is(j, to, "SET"))
                        {
                            j = Math.Min(j + 2, to);
                            if (isCycle)
                            {
                                if (Is(j, to, "TO"))
                                {
                                    while (j < to && !Is(j, to, "USING"))
                                    {
                                        j++;
                                    }
                                }

                                if (Is(j, to, "USING"))
                                {
                                    j = Math.Min(j + 2, to);
                                }
                            }
                        }

                        continue;
                    }

                    if (tokens[j].Kind is SqlTokenKind.Comma or SqlTokenKind.OpenParen || IsMainVerb(j, to))
                    {
                        break;
                    }

                    j++;
                }

                if (j < to && tokens[j].Kind == SqlTokenKind.Comma)
                {
                    j++;
                    continue;
                }

                break;
            }

            if (cteWrite is null && j < to && tokens[j].Kind != SqlTokenKind.OpenParen && !IsMainVerb(j, to))
            {
                for (var k = j; k < to; k++)
                {
                    if (IsWord(k, to) && Upper(k) is "INSERT" or "UPDATE" or "DELETE" or "MERGE")
                    {
                        cteWrite = Upper(k);
                        break;
                    }
                }
            }

            var main = ClassifySingle(j, to);
            if (main.Kind == StatementKind.Write)
            {
                return main;
            }

            if (cteWrite is not null)
            {
                return new(StatementKind.Write, cteWrite);
            }

            return main.Kind switch
            {
                StatementKind.Query => new(StatementKind.Query, "WITH"),
                StatementKind.Other => new(StatementKind.Other, "WITH"),
                _ => main,
            };
        }

        private Classification ClassifyCopy(int copy, int to)
        {
            // COPY (query) TO ...: the query may be a write with RETURNING, which runs.
            if (copy + 1 < to && tokens[copy + 1].Kind == SqlTokenKind.OpenParen)
            {
                var end = SkipGroup(copy + 1, to);
                var inner = Classify(copy + 2, Math.Max(copy + 2, end - 1));
                if (inner.Kind is StatementKind.Write or StatementKind.Ddl)
                {
                    return new(StatementKind.Write, "COPY");
                }
            }

            var depth = 0;
            for (var k = copy + 1; k < to; k++)
            {
                switch (tokens[k].Kind)
                {
                    case SqlTokenKind.OpenParen:
                        depth++;
                        break;
                    case SqlTokenKind.CloseParen:
                        depth--;
                        break;
                    default:
                        if (depth <= 0 && Is(k, to, "FROM"))
                        {
                            return new(StatementKind.Write, "COPY");
                        }

                        if (depth <= 0 && Is(k, to, "TO"))
                        {
                            return new(StatementKind.Query, "COPY");
                        }

                        break;
                }
            }

            return new(StatementKind.Other, "COPY");
        }

        private Classification ClassifyObjectDdl(string word, int at, int to)
        {
            var j = at + 1;
            var unique = false;
            while (j < to)
            {
                if (Is(j, to, "OR") && Is(j + 1, to, "REPLACE"))
                {
                    j += 2;
                }
                else if (Is(j, to, "UNIQUE"))
                {
                    unique = true;
                    j++;
                }
                else if (Is(j, to, "TEMP") || Is(j, to, "TEMPORARY") || Is(j, to, "GLOBAL") || Is(j, to, "LOCAL")
                    || Is(j, to, "UNLOGGED") || Is(j, to, "RECURSIVE") || Is(j, to, "TRUSTED") || Is(j, to, "PROCEDURAL"))
                {
                    j++;
                }
                else
                {
                    break;
                }
            }

            if (!IsWord(j, to))
            {
                return new(StatementKind.Ddl, word);
            }

            var obj = Upper(j);
            if (obj == "INDEX" && Is(j + 1, to, "ASYNC"))
            {
                return new(StatementKind.Ddl, unique ? $"{word} UNIQUE INDEX ASYNC" : $"{word} INDEX ASYNC");
            }

            var twoWords = obj switch
            {
                "MATERIALIZED" or "FOREIGN" or "EVENT" or "ACCESS" or "DEFAULT" or "TEXT" or "CONSTRAINT" => IsWord(j + 1, to),
                "OPERATOR" => Is(j + 1, to, "CLASS") || Is(j + 1, to, "FAMILY"),
                "USER" => Is(j + 1, to, "MAPPING"),
                _ => false,
            };
            return new(StatementKind.Ddl, twoWords ? $"{word} {obj} {Upper(j + 1)}" : $"{word} {obj}");
        }

        // EXPLAIN [ANALYZE] [VERBOSE] statement, or EXPLAIN (option [value], ...) statement.
        private Classification ClassifyExplain(int explain, int to)
        {
            var j = explain + 1;
            var analyze = false;
            if (j < to && tokens[j].Kind == SqlTokenKind.OpenParen)
            {
                var after = SkipGroup(j, to);
                var end = after > j + 1 && tokens[after - 1].Kind == SqlTokenKind.CloseParen ? after - 1 : after;
                var k = j + 1;
                while (k < end)
                {
                    if (Is(k, end, "ANALYZE") || Is(k, end, "ANALYSE"))
                    {
                        analyze = !(k + 1 < end && tokens[k + 1].Kind != SqlTokenKind.Comma && Upper(k + 1) is "FALSE" or "OFF" or "0");
                    }

                    // Next option.
                    var depth = 0;
                    while (k < end && !(depth == 0 && tokens[k].Kind == SqlTokenKind.Comma))
                    {
                        depth += tokens[k].Kind switch
                        {
                            SqlTokenKind.OpenParen => 1,
                            SqlTokenKind.CloseParen => -1,
                            _ => 0,
                        };
                        k++;
                    }

                    k++;
                }

                j = after;
            }
            else
            {
                while (Is(j, to, "ANALYZE") || Is(j, to, "ANALYSE") || Is(j, to, "VERBOSE"))
                {
                    analyze |= !Is(j, to, "VERBOSE");
                    j++;
                }
            }

            if (!analyze)
            {
                return new(StatementKind.Explain, "EXPLAIN");
            }

            var explained = ClassifySingle(j, to);
            return new(StatementKind.Explain, "EXPLAIN ANALYZE", explained.Kind is StatementKind.Write or StatementKind.Ddl);
        }

        private bool HasTopLevel(int from, int to, string word)
        {
            var depth = 0;
            for (var k = from; k < to; k++)
            {
                switch (tokens[k].Kind)
                {
                    case SqlTokenKind.OpenParen:
                        depth++;
                        break;
                    case SqlTokenKind.CloseParen:
                        depth--;
                        break;
                    default:
                        if (depth <= 0 && Is(k, to, word))
                        {
                            return true;
                        }

                        break;
                }
            }

            return false;
        }

        /// <summary>The index after the parenthesis group opening at <paramref name="open"/>, or <paramref name="to"/>.</summary>
        private int SkipGroup(int open, int to)
        {
            var depth = 0;
            for (var k = open; k < to; k++)
            {
                if (tokens[k].Kind == SqlTokenKind.OpenParen)
                {
                    depth++;
                }
                else if (tokens[k].Kind == SqlTokenKind.CloseParen)
                {
                    depth--;
                    if (depth == 0)
                    {
                        return k + 1;
                    }
                }
            }

            return to;
        }

        private bool IsMainVerb(int k, int to) =>
            IsWord(k, to) && Upper(k) is "SELECT" or "VALUES" or "TABLE" or "INSERT" or "UPDATE" or "DELETE" or "MERGE";

        private bool IsWord(int k, int to) => k < to && tokens[k].Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier;

        private bool Is(int k, int to, string word) =>
            IsWord(k, to) && text.AsSpan(tokens[k].Start, tokens[k].Length).Equals(word, StringComparison.OrdinalIgnoreCase);

        private string Upper(int k) => text.Substring(tokens[k].Start, tokens[k].Length).ToUpperInvariant();
    }
}
