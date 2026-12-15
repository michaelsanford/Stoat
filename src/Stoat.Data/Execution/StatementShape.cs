using Npgsql;
using Stoat.Core.Sql;

namespace Stoat.Data.Execution;

/// <summary>
/// The parts of statement classification that need Npgsql: command tags rebuilt from <see cref="StatementType"/>.
/// The lexical checks (transaction control, read-only escapes, cancellability) live in <see cref="SqlStatementShape"/>.
/// </summary>
internal static class StatementShape
{
    // Words between CREATE/DROP/ALTER and the object type that PostgreSQL leaves out of the command tag.
    private static readonly HashSet<string> TagModifiers = new(StringComparer.Ordinal)
    {
        "OR", "REPLACE", "UNIQUE", "TEMP", "TEMPORARY", "UNLOGGED", "GLOBAL", "LOCAL", "RECURSIVE", "TRUSTED", "PROCEDURAL",
    };

    // Object types whose tag takes two words, e.g. CREATE MATERIALIZED VIEW.
    private static readonly HashSet<string> TwoWordObjects = new(StringComparer.Ordinal) { "MATERIALIZED", "FOREIGN", "EVENT", "DEFAULT" };

    /// <summary>
    /// The command tag PostgreSQL would send, rebuilt from what Npgsql reports. Npgsql parses the tag into a
    /// <see cref="StatementType"/>, a row count and an OID without exposing the text; for statements it does not
    /// classify the tag is derived from the statement's leading words (see <see cref="UtilityTag"/>).
    /// </summary>
    /// <param name="type">Npgsql's statement type; <see cref="StatementType.Unknown"/> when the tag was never read.</param>
    /// <param name="rows">The row count from the tag.</param>
    /// <param name="oid">The OID from an INSERT tag (always 0 on current servers).</param>
    /// <param name="rowsRead">Rows read by the client, used for SELECT when the tag was never read (truncated and cancelled).</param>
    /// <param name="statement">The statement text.</param>
    public static string CommandTag(StatementType type, ulong rows, uint oid, long rowsRead, string statement) => type switch
    {
        StatementType.Select or StatementType.CreateTableAs => $"SELECT {rows}",
        StatementType.Insert => $"INSERT {oid} {rows}",
        StatementType.Update => $"UPDATE {rows}",
        StatementType.Delete => $"DELETE {rows}",
        StatementType.Merge => $"MERGE {rows}",
        StatementType.Move => $"MOVE {rows}",
        StatementType.Fetch => $"FETCH {rows}",
        StatementType.Copy => $"COPY {rows}",
        StatementType.Call => "CALL",
        StatementType.Unknown when IsQueryShaped(statement) => $"SELECT {rowsRead}",
        _ => UtilityTag(statement),
    };

    /// <summary>Rows inserted, updated, deleted or merged; null for any other statement.</summary>
    public static long? RowsAffected(StatementType type, ulong rows) => type switch
    {
        StatementType.Insert or StatementType.Update or StatementType.Delete or StatementType.Merge => (long)Math.Min(rows, long.MaxValue),
        _ => null,
    };

    /// <summary>
    /// The tag of a utility statement from its leading words: <c>CREATE TABLE</c>, <c>DROP INDEX</c>,
    /// <c>ALTER TABLE</c> (modifiers such as <c>OR REPLACE</c>, <c>UNIQUE</c> or <c>TEMP</c> dropped; two words for
    /// <c>MATERIALIZED VIEW</c> and similar), <c>START TRANSACTION</c>, <c>COMMIT</c> for <c>END</c>,
    /// <c>ROLLBACK</c> for <c>ABORT</c>, <c>TRUNCATE TABLE</c>, <c>DISCARD ALL</c>; otherwise the first word
    /// (<c>SET</c>, <c>BEGIN</c>, <c>EXPLAIN</c>, ...). An approximation: the server's real tag is not exposed.
    /// </summary>
    public static string UtilityTag(string statement)
    {
        var words = SqlStatementShape.Words(statement);
        if (words.Count == 0)
        {
            return string.Empty;
        }

        var first = words[0];
        switch (first)
        {
            case "CREATE" or "DROP" or "ALTER":
                var i = 1;
                while (i < words.Count && TagModifiers.Contains(words[i]))
                {
                    i++;
                }

                if (i >= words.Count)
                {
                    return first;
                }

                return TwoWordObjects.Contains(words[i]) && i + 1 < words.Count
                    ? $"{first} {words[i]} {words[i + 1]}"
                    : $"{first} {words[i]}";
            case "START":
                return "START TRANSACTION";
            case "END":
                return "COMMIT";
            case "ABORT":
                return "ROLLBACK";
            case "TRUNCATE":
                return "TRUNCATE TABLE";
            case "DISCARD" when words.Count > 1:
                return $"DISCARD {words[1]}";
            default:
                return first;
        }
    }

    private static bool IsQueryShaped(string statement) => SqlStatementShape.FirstWord(statement) is "SELECT" or "VALUES" or "TABLE" or "WITH";
}
