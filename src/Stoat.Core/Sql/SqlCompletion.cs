using System.Globalization;
using Stoat.Core.Schema;

namespace Stoat.Core.Sql;

/// <summary>The catalogue completion reads: whatever has been introspected so far.</summary>
public interface ISchemaSnapshot
{
    /// <summary>The schemas, or null before they are loaded.</summary>
    IReadOnlyList<SchemaSummary>? Schemas { get; }

    /// <summary>The tables of a schema, or null before they are loaded.</summary>
    IReadOnlyList<TableSummary>? TablesOf(string schema);

    /// <summary>A table's columns and indexes, or null before its schema's detail is loaded.</summary>
    TableDetail? DetailOf(string schema, string table);
}

/// <summary>What kind of thing a completion inserts; also its rank among equal matches.</summary>
public enum CompletionKind
{
    Column,
    Table,
    View,
    Schema,
    Function,
    Keyword,
}

/// <summary>Where the caret is, which decides what is offered.</summary>
public enum CompletionContext
{
    /// <summary>Inside a string, comment or quoted identifier: nothing is offered.</summary>
    None,

    /// <summary>After FROM, JOIN, UPDATE, INTO or TABLE, or <c>schema.</c>: schemas and tables.</summary>
    Relation,

    /// <summary>After <c>alias.</c> or <c>table.</c>: that table's columns.</summary>
    Member,

    /// <summary>Anywhere else: columns of the tables in the statement, functions, then keywords.</summary>
    General,
}

/// <summary>One suggestion.</summary>
/// <param name="Kind">Table, column, ….</param>
/// <param name="Label">What the list shows, e.g. <c>customer_id</c>.</param>
/// <param name="InsertText">What replaces the typed word, quoted where SQL needs it.</param>
/// <param name="Detail">Right-aligned detail: a column's type, a table's schema and row estimate, a function's kind.</param>
/// <param name="Doc">The line under the list for the selected item: qualified name, type, nullability, FK target.</param>
/// <param name="MatchStart">Where in <see cref="Label"/> the typed text matched, for bolding; -1 when nothing was typed.</param>
/// <param name="MatchLength">How much of <see cref="Label"/> matched.</param>
public sealed record CompletionItem(
    CompletionKind Kind,
    string Label,
    string InsertText,
    string Detail,
    string Doc,
    int MatchStart,
    int MatchLength)
{
    /// <summary>The glyph shown before the label: T, V, C, S, ƒ or K.</summary>
    public string Glyph => Kind switch
    {
        CompletionKind.Table => "T",
        CompletionKind.View => "V",
        CompletionKind.Column => "C",
        CompletionKind.Schema => "S",
        CompletionKind.Function => "ƒ",
        _ => "K",
    };
}

/// <summary>The suggestions for one caret position.</summary>
/// <param name="Items">Ranked: prefix matches before substring matches, then columns and tables before functions before keywords.</param>
/// <param name="ReplaceStart">Start of the word the chosen item replaces.</param>
/// <param name="ReplaceLength">Length of that word (the whole word, also the part after the caret).</param>
/// <param name="Prefix">What was typed before the caret.</param>
/// <param name="Context">Where the caret is.</param>
/// <param name="Searched">What was searched, for the empty state: "tables and schemas", "columns of orders", ….</param>
/// <param name="MissingSchemas">
/// Schemas whose tables or columns this position needs but the catalogue has not loaded. While any are missing, only
/// keywords are offered; load them and ask again.
/// </param>
/// <param name="NeedsSchemaList">The schema list itself is not loaded yet.</param>
public sealed record CompletionResult(
    IReadOnlyList<CompletionItem> Items,
    int ReplaceStart,
    int ReplaceLength,
    string Prefix,
    CompletionContext Context,
    string Searched,
    IReadOnlyList<string> MissingSchemas,
    bool NeedsSchemaList)
{
    /// <summary>The catalogue is still being read for this position: show keywords with a spinner line.</summary>
    public bool IsIntrospecting => NeedsSchemaList || MissingSchemas.Count > 0;

    public static CompletionResult Empty(int caret) =>
        new([], caret, 0, string.Empty, CompletionContext.None, string.Empty, [], false);
}

/// <summary>A table named in the statement, with its alias if any.</summary>
public sealed record TableReference(string? Schema, string Table, string? Alias);

/// <summary>
/// Context-aware SQL completion over the cached catalogue. Pure and in-memory: it never waits for the network, so it
/// answers well under 50 ms; positions that need catalogue items not yet loaded return keywords only and name the
/// schemas to load.
/// </summary>
public static class SqlCompletion
{
    /// <summary>The schema unqualified names resolve to (DSQL's default search path).</summary>
    public const string DefaultSchema = "public";

    private static readonly HashSet<string> RelationKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "from", "join", "update", "into", "table",
    };

    /// <summary>Keywords that end a FROM list: after these a comma no longer introduces a table.</summary>
    private static readonly HashSet<string> ClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "from", "where", "group", "having", "order", "limit", "offset", "returning", "values", "set", "on",
        "using", "union", "intersect", "except", "with", "window", "join", "update", "into", "delete", "insert",
    };

    /// <summary>Words that cannot be an alias after a table name.</summary>
    private static readonly HashSet<string> NotAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "where", "join", "inner", "left", "right", "full", "cross", "natural", "on", "using", "group", "order", "limit",
        "offset", "having", "union", "intersect", "except", "set", "values", "returning", "window", "for", "lateral",
        "as", "select",
    };

    private static readonly CultureInfo NumberCulture = CultureInfo.GetCultureInfo("en-CA");

    /// <summary>Suggestions for the caret at <paramref name="caret"/> in <paramref name="text"/>.</summary>
    /// <param name="text">The editor's text.</param>
    /// <param name="caret">Caret offset.</param>
    /// <param name="catalog">The connection's catalogue so far, or null when not connected.</param>
    public static CompletionResult Complete(string text, int caret, ISchemaSnapshot? catalog)
    {
        ArgumentNullException.ThrowIfNull(text);
        caret = Math.Clamp(caret, 0, text.Length);
        var tokens = SqlTokenizer.Tokenize(text);

        // The token the caret is in or just after.
        var at = TokenAt(tokens, caret);
        if (at >= 0 && tokens[at] is { Kind: SqlTokenKind.StringLiteral or SqlTokenKind.LineComment or SqlTokenKind.BlockComment or SqlTokenKind.QuotedIdentifier } inside
            && (caret < inside.End || !IsClosed(text, inside)))
        {
            return CompletionResult.Empty(caret);
        }

        var wordIndex = at >= 0 && tokens[at].Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword ? at : -1;
        var replaceStart = wordIndex >= 0 ? tokens[wordIndex].Start : caret;
        var replaceLength = wordIndex >= 0 ? tokens[wordIndex].End - replaceStart : 0;
        var prefix = text[replaceStart..caret];

        // Significant tokens of the statement before the word.
        var cutoff = wordIndex >= 0 ? wordIndex : InsertionIndex(tokens, caret);
        var (stmtStart, stmtEnd) = StatementBounds(tokens, cutoff);
        var before = new List<int>();
        for (var i = stmtStart; i < cutoff; i++)
        {
            if (!tokens[i].IsTrivia)
            {
                before.Add(i);
            }
        }

        // The name being typed is not yet a reference: "FROM sales.|" names a schema, not a table "sales".
        var qualifierToken = before.Count > 1 && tokens[before[^1]].Kind == SqlTokenKind.Dot ? before[^2] : -1;
        var references = ReadReferences(text, tokens, stmtStart, stmtEnd)
            .Where(r => r.LastToken != qualifierToken)
            .Select(r => r.Reference)
            .ToList();

        // alias. / table. / schema. / schema.table.
        if (before.Count > 0 && tokens[before[^1]].Kind == SqlTokenKind.Dot && before.Count > 1 && IsName(tokens[before[^2]]))
        {
            var qualifier = NormalizeName(tokens[before[^2]], text);
            string? outer = before.Count > 3 && tokens[before[^3]].Kind == SqlTokenKind.Dot && IsName(tokens[before[^4]])
                ? NormalizeName(tokens[before[^4]], text)
                : null;
            return Qualified(catalog, references, outer, qualifier, prefix, replaceStart, replaceLength);
        }

        if (IsRelationPosition(text, tokens, before))
        {
            return Relations(catalog, schema: null, prefix, replaceStart, replaceLength);
        }

        return General(catalog, references, prefix, replaceStart, replaceLength);
    }

    /// <summary>Tables named after FROM, JOIN, UPDATE and INTO in the statement between two token indexes.</summary>
    public static IReadOnlyList<TableReference> TableReferences(string text, IReadOnlyList<SqlToken> tokens, int start, int end)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(tokens);
        return [.. ReadReferences(text, tokens, start, end).Select(r => r.Reference)];
    }

    /// <summary>References with the index of each one's last name token, so the name being typed can be left out.</summary>
    private static List<(TableReference Reference, int LastToken)> ReadReferences(string text, IReadOnlyList<SqlToken> tokens, int start, int end)
    {
        var significant = new List<SqlToken>();
        var indexes = new List<int>();
        for (var i = start; i < end; i++)
        {
            if (!tokens[i].IsTrivia)
            {
                significant.Add(tokens[i]);
                indexes.Add(i);
            }
        }

        var found = new List<(TableReference, int)>();
        for (var i = 0; i < significant.Count; i++)
        {
            if (significant[i].Kind != SqlTokenKind.Keyword || !RelationKeywords.Contains(significant[i].Text(text)))
            {
                continue;
            }

            var isFrom = significant[i].Text(text).Equals("from", StringComparison.OrdinalIgnoreCase);
            var j = i + 1;
            while (j < significant.Count)
            {
                var first = j;
                if (ReadReference(text, significant, ref j) is { } reference)
                {
                    found.Add((reference, indexes[LastNameToken(significant, first, j)]));
                }
                else
                {
                    break;
                }

                // FROM a, b, c
                if (isFrom && j < significant.Count && significant[j].Kind == SqlTokenKind.Comma)
                {
                    j++;
                    continue;
                }

                break;
            }
        }

        return found;
    }

    /// <summary>The significant-token index of the table name (after an optional schema) in a reference read from first to end.</summary>
    private static int LastNameToken(List<SqlToken> s, int first, int end) =>
        first + 2 < end && s[first + 1].Kind == SqlTokenKind.Dot ? first + 2 : first;

    private static TableReference? ReadReference(string text, List<SqlToken> s, ref int j)
    {
        if (j >= s.Count || !IsName(s[j]) || (s[j].Kind == SqlTokenKind.Keyword && s[j].Text(text) is var k && NotAliases.Contains(k)))
        {
            return null;
        }

        string? schema = null;
        var table = NormalizeName(s[j], text);
        j++;
        if (j + 1 < s.Count && s[j].Kind == SqlTokenKind.Dot && IsName(s[j + 1]))
        {
            schema = table;
            table = NormalizeName(s[j + 1], text);
            j += 2;
        }

        string? alias = null;
        if (j < s.Count && s[j].Kind == SqlTokenKind.Keyword && s[j].Text(text).Equals("as", StringComparison.OrdinalIgnoreCase))
        {
            j++;
        }

        if (j < s.Count && IsName(s[j]) && !(s[j].Kind == SqlTokenKind.Keyword && NotAliases.Contains(s[j].Text(text))))
        {
            alias = NormalizeName(s[j], text);
            j++;
        }

        return new TableReference(schema, table, alias);
    }

    private static CompletionResult Qualified(
        ISchemaSnapshot? catalog,
        List<TableReference> references,
        string? outer,
        string qualifier,
        string prefix,
        int replaceStart,
        int replaceLength)
    {
        // schema.table. → that table's columns.
        if (outer is not null)
        {
            return Members(catalog, outer, qualifier, prefix, replaceStart, replaceLength);
        }

        // alias. or table. → its columns.
        var reference = references.FirstOrDefault(r => string.Equals(r.Alias, qualifier, StringComparison.Ordinal))
            ?? references.FirstOrDefault(r => r.Alias is null && string.Equals(r.Table, qualifier, StringComparison.Ordinal));
        if (reference is not null)
        {
            return Members(catalog, reference.Schema ?? ResolveSchema(catalog, reference.Table), reference.Table, prefix, replaceStart, replaceLength);
        }

        // schema. → its tables.
        if (catalog?.Schemas is null || catalog.Schemas.Any(s => s.Name == qualifier))
        {
            return Relations(catalog, qualifier, prefix, replaceStart, replaceLength);
        }

        return new CompletionResult([], replaceStart, replaceLength, prefix, CompletionContext.Member, $"columns of {qualifier}", [], false);
    }

    private static CompletionResult Members(ISchemaSnapshot? catalog, string schema, string table, string prefix, int replaceStart, int replaceLength)
    {
        var searched = $"columns of {table}";
        if (catalog is null)
        {
            return new CompletionResult([], replaceStart, replaceLength, prefix, CompletionContext.Member, searched, [], true);
        }

        if (catalog.DetailOf(schema, table) is not { } detail)
        {
            var missing = catalog.TablesOf(schema) is { } tables && !tables.Any(t => t.Name == table) ? [] : new[] { schema };
            return new CompletionResult([], replaceStart, replaceLength, prefix, CompletionContext.Member, searched, missing, false);
        }

        var items = new List<Ranked>();
        foreach (var column in detail.Columns)
        {
            if (TryMatch(column.Name, prefix, out var at, out var cls))
            {
                items.Add(new Ranked(ColumnItem(schema, table, column, at, prefix.Length), cls));
            }
        }

        return Result(items, replaceStart, replaceLength, prefix, CompletionContext.Member, searched, [], false);
    }

    private static CompletionResult Relations(ISchemaSnapshot? catalog, string? schema, string prefix, int replaceStart, int replaceLength)
    {
        var searched = schema is null ? "tables and schemas" : $"tables in {schema}";
        if (catalog?.Schemas is not { } schemas)
        {
            return new CompletionResult(Keywords(prefix), replaceStart, replaceLength, prefix, CompletionContext.Relation, searched, [], true);
        }

        var items = new List<Ranked>();
        var missing = new List<string>();
        foreach (var s in schemas.Where(s => schema is null || s.Name == schema))
        {
            if (schema is null && TryMatch(s.Name, prefix, out var sAt, out var sCls))
            {
                items.Add(new Ranked(
                    new CompletionItem(
                        CompletionKind.Schema, s.Name, SqlIdentifier.Quote(s.Name), "schema",
                        $"schema {s.Name} · {s.TableCount} {(s.TableCount == 1 ? "table" : "tables")}" + (s.HasUsage ? string.Empty : " · no USAGE privilege"),
                        sAt, sAt >= 0 ? prefix.Length : 0),
                    sCls));
            }

            if (!s.HasUsage)
            {
                continue;
            }

            if (catalog.TablesOf(s.Name) is not { } tables)
            {
                missing.Add(s.Name);
                continue;
            }

            foreach (var t in tables)
            {
                if (!TryMatch(t.Name, prefix, out var tAt, out var tCls))
                {
                    continue;
                }

                // Unqualified in the default schema; qualified elsewhere unless the schema was typed.
                var insert = schema is not null || t.Schema == DefaultSchema
                    ? SqlIdentifier.Quote(t.Name)
                    : $"{SqlIdentifier.Quote(t.Schema)}.{SqlIdentifier.Quote(t.Name)}";
                items.Add(new Ranked(TableItem(t, insert, tAt, prefix.Length), tCls));
            }
        }

        if (missing.Count > 0)
        {
            return new CompletionResult(Keywords(prefix), replaceStart, replaceLength, prefix, CompletionContext.Relation, searched, missing, false);
        }

        return Result(items, replaceStart, replaceLength, prefix, CompletionContext.Relation, searched, [], false);
    }

    private static CompletionResult General(
        ISchemaSnapshot? catalog,
        List<TableReference> references,
        string prefix,
        int replaceStart,
        int replaceLength)
    {
        var items = new List<Ranked>();
        var missing = new List<string>();
        var needsSchemas = references.Count > 0 && catalog?.Schemas is null;
        if (catalog is not null)
        {
            var seenColumns = references.Count > 1 ? new HashSet<(string Schema, string Table, string Column)>() : null;
            foreach (var reference in references)
            {
                var schema = reference.Schema ?? ResolveSchema(catalog, reference.Table);
                if (catalog.DetailOf(schema, reference.Table) is { } detail)
                {
                    foreach (var column in detail.Columns)
                    {
                        if (seenColumns is not null && !seenColumns.Add((schema, reference.Table, column.Name)))
                        {
                            continue;
                        }

                        if (TryMatch(column.Name, prefix, out var cAt, out var cCls))
                        {
                            items.Add(new Ranked(ColumnItem(schema, reference.Table, column, cAt, prefix.Length), cCls));
                        }
                    }
                }
                else if ((catalog.TablesOf(schema) is not { } tables || tables.Any(t => t.Name == reference.Table))
                    && !missing.Contains(schema))
                {
                    // The table may exist; its columns are not loaded yet.
                    missing.Add(schema);
                }
            }
        }

        if (needsSchemas || missing.Count > 0)
        {
            return new CompletionResult(
                Keywords(prefix), replaceStart, replaceLength, prefix, CompletionContext.General, "columns, functions and keywords", missing, needsSchemas);
        }

        foreach (var f in SqlKeywords.Functions)
        {
            if (TryMatch(f.Name, prefix, out var fAt, out var fCls))
            {
                items.Add(new Ranked(
                    new CompletionItem(CompletionKind.Function, f.Name, f.Name, "function", f.Signature, fAt, fAt >= 0 ? prefix.Length : 0),
                    fCls));
            }
        }

        var lowerKeywords = IsLowerPrefix(prefix);
        foreach (var k in SqlKeywords.Keywords)
        {
            if (TryMatch(k, prefix, out var kAt, out var kCls))
            {
                var text = lowerKeywords ? k : k.ToUpperInvariant();
                items.Add(new Ranked(
                    new CompletionItem(CompletionKind.Keyword, text, text, string.Empty, "keyword", kAt, kAt >= 0 ? prefix.Length : 0),
                    kCls));
            }
        }

        return Result(items, replaceStart, replaceLength, prefix, CompletionContext.General, "columns, functions and keywords", [], false);
    }

    private static IReadOnlyList<CompletionItem> Keywords(string prefix)
    {
        var items = new List<Ranked>();
        var lowerKeywords = IsLowerPrefix(prefix);
        foreach (var k in SqlKeywords.Keywords)
        {
            if (TryMatch(k, prefix, out var at, out var cls))
            {
                var text = lowerKeywords ? k : k.ToUpperInvariant();
                items.Add(new Ranked(
                    new CompletionItem(CompletionKind.Keyword, text, text, string.Empty, "keyword", at, at >= 0 ? prefix.Length : 0),
                    cls));
            }
        }

        return Sort(items);
    }

    private static bool IsLowerPrefix(string prefix) =>
        prefix.Length > 0 && prefix.Any(char.IsLetter) && !prefix.Any(char.IsUpper);

    private static CompletionItem TableItem(TableSummary t, string insert, int matchStart, int matchLength)
    {
        var estimate = t.RowEstimate is { } n ? "~" + n.ToString("N0", NumberCulture) : null;
        var kind = t.Kind == TableKind.View ? CompletionKind.View : CompletionKind.Table;
        var detail = estimate is null ? t.Schema : $"{t.Schema} · {estimate}";
        var doc = $"{t.Schema}.{t.Name} · {(kind == CompletionKind.View ? "view" : "table")}" + (estimate is null ? string.Empty : $" · {estimate} rows");
        return new CompletionItem(kind, t.Name, insert, detail, doc, matchStart, matchStart >= 0 ? matchLength : 0);
    }

    private static CompletionItem ColumnItem(string schema, string table, ColumnInfo c, int matchStart, int matchLength)
    {
        var doc = $"{schema}.{table}.{c.Name} · {c.DataType} · {(c.IsNullable ? "nullable" : "not null")}"
            + (c.IsPrimaryKey ? " · primary key" : string.Empty)
            + (c.ForeignKey is { } fk ? $" · → {fk}" : string.Empty)
            + (c.IsUnique ? " · unique" : string.Empty);
        return new CompletionItem(CompletionKind.Column, c.Name, SqlIdentifier.Quote(c.Name), TypeNames.Abbreviate(c.DataType), doc, matchStart, matchStart >= 0 ? matchLength : 0);
    }

    /// <summary>The schema an unqualified table name resolves to: <c>public</c> if it has it, else the only schema that does.</summary>
    private static string ResolveSchema(ISchemaSnapshot? catalog, string table)
    {
        if (catalog?.Schemas is { } schemas)
        {
            if (catalog.TablesOf(DefaultSchema)?.Any(t => t.Name == table) == true)
            {
                return DefaultSchema;
            }

            var holders = schemas.Where(s => catalog.TablesOf(s.Name)?.Any(t => t.Name == table) == true).Take(2).ToList();
            if (holders.Count == 1)
            {
                return holders[0].Name;
            }
        }

        return DefaultSchema;
    }

    private readonly record struct Ranked(CompletionItem Item, int MatchClass);

    private static bool TryMatch(string label, string prefix, out int matchStart, out int matchClass)
    {
        if (prefix.Length == 0)
        {
            matchStart = -1;
            matchClass = 0;
            return true;
        }

        matchStart = label.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (matchStart < 0)
        {
            matchClass = 0;
            return false;
        }

        matchClass = matchStart == 0 ? 0 : 1;
        return true;
    }

    private static CompletionResult Result(
        List<Ranked> items, int replaceStart, int replaceLength, string prefix, CompletionContext context, string searched,
        IReadOnlyList<string> missing, bool needsSchemas) =>
        new(Sort(items), replaceStart, replaceLength, prefix, context, searched, missing, needsSchemas);

    /// <summary>Prefix matches first, then by kind (columns and tables, schemas, functions, keywords), then alphabetical.</summary>
    private static IReadOnlyList<CompletionItem> Sort(List<Ranked> items) =>
    [
        .. items
            .OrderBy(r => r.MatchClass)
            .ThenBy(r => KindRank(r.Item.Kind))
            .ThenBy(r => r.Item.Label, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Item),
    ];

    private static int KindRank(CompletionKind kind) => kind switch
    {
        CompletionKind.Column => 0,
        CompletionKind.Table or CompletionKind.View => 0,
        CompletionKind.Schema => 1,
        CompletionKind.Function => 2,
        _ => 3,
    };

    private static bool IsRelationPosition(string text, IReadOnlyList<SqlToken> tokens, List<int> before)
    {
        if (before.Count == 0)
        {
            return false;
        }

        var last = tokens[before[^1]];
        if (last.Kind == SqlTokenKind.Keyword && RelationKeywords.Contains(last.Text(text)))
        {
            return true;
        }

        // FROM a, |  : walk back at the same depth to the clause keyword.
        if (last.Kind == SqlTokenKind.Comma)
        {
            var depth = 0;
            for (var k = before.Count - 2; k >= 0; k--)
            {
                var t = tokens[before[k]];
                if (t.Kind == SqlTokenKind.CloseParen)
                {
                    depth++;
                }
                else if (t.Kind == SqlTokenKind.OpenParen)
                {
                    if (depth == 0)
                    {
                        return false;
                    }

                    depth--;
                }
                else if (depth == 0 && t.Kind == SqlTokenKind.Keyword && ClauseKeywords.Contains(t.Text(text)))
                {
                    return t.Text(text).Equals("from", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return false;
    }

    private static bool IsName(SqlToken t) =>
        t.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier
        || (t.Kind == SqlTokenKind.Keyword);

    private static string NormalizeName(SqlToken token, string text)
    {
        var raw = token.Text(text);
        return token.Kind == SqlTokenKind.QuotedIdentifier
            ? Unquote(raw)
            : raw.ToLowerInvariant();
    }

    private static string Unquote(string name) =>
        name.Length >= 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : name;

    private static bool IsClosed(string text, SqlToken token)
    {
        if (token.Kind == SqlTokenKind.LineComment)
        {
            return false; // Runs to the end of the line.
        }

        var span = text.AsSpan(token.Start, token.Length);
        return SqlTokenizer.TokenizeLine(span, SqlLexState.Normal, []).Mode == SqlLexMode.Normal;
    }

    /// <summary>The token containing <paramref name="caret"/>, or ending exactly at it; -1 if none.</summary>
    private static int TokenAt(IReadOnlyList<SqlToken> tokens, int caret)
    {
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            var t = tokens[i];
            if (t.Start < caret && caret <= t.End && t.Kind != SqlTokenKind.Whitespace)
            {
                return i;
            }

            if (t.End < caret)
            {
                break;
            }
        }

        return -1;
    }

    /// <summary>Index of the first token starting at or after <paramref name="caret"/>.</summary>
    private static int InsertionIndex(IReadOnlyList<SqlToken> tokens, int caret)
    {
        var i = 0;
        while (i < tokens.Count && tokens[i].Start < caret)
        {
            i++;
        }

        return i;
    }

    /// <summary>Token range of the statement containing token <paramref name="index"/>, between semicolons.</summary>
    private static (int Start, int End) StatementBounds(IReadOnlyList<SqlToken> tokens, int index)
    {
        var start = Math.Min(index, tokens.Count);
        while (start > 0 && tokens[start - 1].Kind != SqlTokenKind.Semicolon)
        {
            start--;
        }

        var end = Math.Min(index, tokens.Count);
        while (end < tokens.Count && tokens[end].Kind != SqlTokenKind.Semicolon)
        {
            end++;
        }

        return (start, end);
    }
}
