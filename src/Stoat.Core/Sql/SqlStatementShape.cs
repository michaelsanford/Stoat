namespace Stoat.Core.Sql;

/// <summary>
/// Reads the shape of a statement from its words (keywords and bare identifiers, upper-cased; comments, strings and
/// quoted identifiers skipped) with <see cref="SqlTokenizer"/>. Pure, so every rule is unit tested. These are
/// deliberately simple lexical checks, not a parser: each errs on the side of refusing or of the slower, safer path.
/// They back the read-only guard and are stricter than <see cref="SqlStatements.Classify"/> in places (a bare
/// <c>START</c> counts as transaction control; the first word is taken as written, not after opening parentheses),
/// so they stay separate from it on purpose.
/// </summary>
public static class SqlStatementShape
{
    private static readonly HashSet<string> TransactionControlWords = new(StringComparer.Ordinal)
    {
        "BEGIN", "START", "COMMIT", "END", "ROLLBACK", "ABORT", "SAVEPOINT", "RELEASE",
    };

    private static readonly HashSet<string> QueryWords = new(StringComparer.Ordinal) { "SELECT", "VALUES", "TABLE", "WITH", "SHOW" };

    private static readonly HashSet<string> WritingWords = new(StringComparer.Ordinal) { "INTO", "INSERT", "UPDATE", "DELETE", "MERGE" };

    /// <summary>The statement's words, upper-cased, in order.</summary>
    public static IReadOnlyList<string> Words(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var words = new List<string>();
        foreach (var token in SqlTokenizer.Tokenize(statement).Where(t => t.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier))
        {
            words.Add(token.Text(statement).ToUpperInvariant());
        }

        return words;
    }

    /// <summary>Whether <paramref name="statement"/> contains a semicolon outside strings, comments and dollar quotes.</summary>
    public static bool HasSemicolon(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        foreach (var token in SqlTokenizer.Tokenize(statement))
        {
            if (token.Kind == SqlTokenKind.Semicolon)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The first word, upper-cased, or an empty string when the statement has none.</summary>
    public static string FirstWord(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        foreach (var token in SqlTokenizer.Tokenize(statement))
        {
            if (token.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier)
            {
                return token.Text(statement).ToUpperInvariant();
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Whether the statement starts or ends a transaction or manages a savepoint: its first word is BEGIN, START,
    /// COMMIT, END, ROLLBACK, ABORT, SAVEPOINT, RELEASE or PREPARE TRANSACTION.
    /// </summary>
    public static bool IsTransactionControl(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        string? first = null;
        foreach (var token in SqlTokenizer.Tokenize(statement))
        {
            if (token.Kind is not (SqlTokenKind.Keyword or SqlTokenKind.Identifier))
            {
                continue;
            }

            var word = token.Text(statement).ToUpperInvariant();
            if (first is null)
            {
                if (TransactionControlWords.Contains(word))
                {
                    return true;
                }

                if (word == "PREPARE")
                {
                    first = word;
                    continue;
                }

                return false;
            }

            return word == "TRANSACTION";
        }

        return false;
    }

    /// <summary>
    /// Whether the statement could switch a read-only session or transaction to read-write:
    /// <c>SET</c>/<c>RESET</c> of transaction characteristics (<c>SET TRANSACTION</c>,
    /// <c>SET SESSION CHARACTERISTICS</c>) or quoted/escaped settings, <c>RESET ALL</c>, <c>DISCARD ALL</c>,
    /// <c>BEGIN</c> or <c>START TRANSACTION</c> with <c>READ WRITE</c>, <c>set_config</c> or <c>pg_settings</c> updates,
    /// or multi-statement text with a semicolon.
    /// </summary>
    public static bool CouldLeaveReadOnly(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var tokens = SqlTokenizer.Tokenize(statement);
        var words = new List<string>();
        var hasQuotedIdentifier = false;
        foreach (var token in tokens)
        {
            if (token.Kind == SqlTokenKind.Semicolon)
            {
                return true;
            }

            if (token.Kind == SqlTokenKind.QuotedIdentifier)
            {
                hasQuotedIdentifier = true;
            }
            else if (token.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier)
            {
                words.Add(token.Text(statement).ToUpperInvariant());
            }
        }

        if (words.Count == 0)
        {
            return false;
        }

        if (statement.Contains("transaction_read_only", StringComparison.OrdinalIgnoreCase)
            && (words[0] is "SET" or "RESET"
                || statement.Contains("set_config", StringComparison.OrdinalIgnoreCase)
                || statement.Contains("pg_settings", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (words[0] is "SET" or "RESET" && hasQuotedIdentifier)
        {
            return true;
        }

        if (words[0] is "UPDATE" or "DELETE" && words.Contains("PG_SETTINGS"))
        {
            return true;
        }

        return words[0] switch
        {
            "SET" => words.Contains("TRANSACTION") || words.Contains("CHARACTERISTICS"),
            "RESET" => words.Contains("TRANSACTION") || words.Contains("CHARACTERISTICS") || words.Contains("ALL"),
            "DISCARD" => words.Contains("ALL"),
            _ when TransactionControlWords.Contains(words[0]) => words.Contains("WRITE"),
            _ => false,
        };
    }

    /// <summary>
    /// Whether the statement can execute dynamic SQL or modify session settings (<c>DO</c>, <c>CALL</c>, <c>EXECUTE</c>,
    /// <c>SET</c>, <c>RESET</c>, <c>DISCARD</c>, <c>set_config</c>, <c>pg_settings</c>), requiring post-statement
    /// verification that the session remains read-only.
    /// </summary>
    public static bool MayAlterSessionState(string statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var first = true;
        foreach (var token in SqlTokenizer.Tokenize(statement))
        {
            if (token.Kind is not (SqlTokenKind.Keyword or SqlTokenKind.Identifier))
            {
                continue;
            }

            var word = token.Text(statement).ToUpperInvariant();
            if (first)
            {
                first = false;
                if (word is "DO" or "CALL" or "EXECUTE" or "SET" or "RESET" or "DISCARD")
                {
                    return true;
                }
            }

            if (word is "SET_CONFIG" or "PG_SETTINGS")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether stopping the statement early is harmless: it reads (starts with SELECT, VALUES, TABLE, WITH or SHOW)
    /// and mentions none of INTO, INSERT, UPDATE, DELETE or MERGE, so cancelling it cannot undo a write.
    /// </summary>
    public static bool IsCancellableQuery(string statement)
    {
        var words = Words(statement);
        return words.Count > 0 && QueryWords.Contains(words[0]) && !words.Any(WritingWords.Contains);
    }
}
