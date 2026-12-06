using System.Collections.Frozen;

namespace Stoat.Core.Schema;

/// <summary>PostgreSQL identifier quoting for SQL that Stoat writes, such as <c>SELECT * FROM sales.orders LIMIT 100</c>.</summary>
public static class SqlIdentifier
{
    // PostgreSQL's reserved key words (those that cannot be a column or table name unquoted).
    private static readonly FrozenSet<string> Reserved = new[]
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric", "authorization", "binary", "both",
        "case", "cast", "check", "collate", "collation", "column", "concurrently", "constraint", "create", "cross",
        "current_catalog", "current_date", "current_role", "current_schema", "current_time", "current_timestamp",
        "current_user", "default", "deferrable", "desc", "distinct", "do", "else", "end", "except", "false", "fetch",
        "for", "foreign", "freeze", "from", "full", "grant", "group", "having", "ilike", "in", "initially", "inner",
        "intersect", "into", "is", "isnull", "join", "lateral", "leading", "left", "like", "limit", "localtime",
        "localtimestamp", "natural", "not", "notnull", "null", "offset", "on", "only", "or", "order", "outer", "overlaps",
        "placing", "primary", "references", "returning", "right", "select", "session_user", "similar", "some",
        "symmetric", "system_user", "table", "tablesample", "then", "to", "trailing", "true", "union", "unique", "user",
        "using", "variadic", "verbose", "when", "where", "window", "with",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The identifier as SQL text: unchanged when it is a lower-case unreserved name (<c>orders</c>), otherwise in
    /// double quotes with embedded quotes doubled (<c>"Order Items"</c>, <c>"user"</c>).
    /// </summary>
    public static string Quote(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        if (identifier.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("SQL identifiers cannot contain NUL characters.", nameof(identifier));
        }

        return NeedsQuotes(identifier) ? "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : identifier;
    }

    /// <summary>Whether <paramref name="identifier"/> must be quoted to keep its exact spelling.</summary>
    public static bool NeedsQuotes(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        if (identifier.Length == 0 || Reserved.Contains(identifier))
        {
            return true;
        }

        var first = identifier[0];
        if (!(first is (>= 'a' and <= 'z') or '_'))
        {
            return true;
        }

        foreach (var c in identifier)
        {
            if (!(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '$'))
            {
                return true;
            }
        }

        return false;
    }
}
