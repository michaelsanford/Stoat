using System.Globalization;
using System.Text.RegularExpressions;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Core.Sql;

namespace Stoat.Core.Execution;

/// <summary>What a one-click fix does.</summary>
public enum FixKind
{
    /// <summary>Replaces text in the failing statement.</summary>
    ReplaceText,

    /// <summary>Moves the caret to the error's line and column.</summary>
    GoToLine,

    /// <summary>Runs the statement again.</summary>
    Retry,

    /// <summary>Opens the connection's settings (another role, writes allowed).</summary>
    EditConnection,

    /// <summary>Reveals a table in the explorer; <see cref="ErrorFix.Target"/> is <c>schema.table</c>.</summary>
    ShowTable,

    /// <summary>Opens documentation; <see cref="ErrorFix.Target"/> is the URL.</summary>
    Docs,

    /// <summary>Starts AWS SSO sign-in for the connection's profile.</summary>
    SignIn,

    /// <summary>Generates a fresh auth token for the connection.</summary>
    RefreshToken,
}

/// <summary>
/// A one-click action. For <see cref="FixKind.ReplaceText"/>, <paramref name="Start"/> and <paramref name="Length"/>
/// are offsets in the failing statement's text and <paramref name="Replacement"/> is the new text.
/// </summary>
/// <param name="Kind">What the action does.</param>
/// <param name="Label">The button's text, e.g. <c>Fix: o.total</c>.</param>
/// <param name="Start">Offset of the text to replace.</param>
/// <param name="Length">Length of the text to replace; 0 to insert.</param>
/// <param name="Replacement">The new text.</param>
/// <param name="Target">The table (<c>schema.table</c>) or URL for <see cref="FixKind.ShowTable"/> and <see cref="FixKind.Docs"/>.</param>
public sealed record ErrorFix(FixKind Kind, string Label, int Start = 0, int Length = 0, string Replacement = "", string? Target = null);

/// <summary>Plain-language advice for a failed statement.</summary>
/// <param name="Hint">One sentence or two on what went wrong and what to do; never empty.</param>
/// <param name="Fixes">At least one action, the most useful first.</param>
/// <param name="IsWarning">Shown as a warning rather than an error (a retryable conflict).</param>
/// <param name="Line">1-based line of the error in the statement, when the server reported a position.</param>
/// <param name="Column">1-based column of the error, when the server reported a position.</param>
/// <param name="CaretLength">Characters to underline at the position: the token there, at least 1.</param>
public sealed record ErrorAdvice(string Hint, IReadOnlyList<ErrorFix> Fixes, bool IsWarning, int? Line, int? Column, int CaretLength);

/// <summary>
/// Turns a <see cref="QueryError"/> into a hint and actions for the Messages tab: a likely keyword for a typo, the
/// closest column or table from the catalogue, <c>CREATE INDEX ASYNC</c> on Aurora DSQL, and so on. Pure and fast;
/// never throws for odd input (positions past the text are clamped).
/// </summary>
public static partial class QueryErrorAdvisor
{
    /// <summary>Aurora DSQL quotas, including the rows one transaction may modify.</summary>
    public const string QuotasUrl = "https://docs.aws.amazon.com/aurora-dsql/latest/userguide/CHAP_quotas.html";

    /// <summary>PostgreSQL features Aurora DSQL does not support.</summary>
    public const string UnsupportedUrl = "https://docs.aws.amazon.com/aurora-dsql/latest/userguide/working-with-postgresql-compatibility-unsupported-features.html";

    /// <summary>PostgreSQL's SQL syntax chapter.</summary>
    public const string SyntaxUrl = "https://www.postgresql.org/docs/current/sql-syntax.html";

    /// <summary>Clause keywords preferred when a typo is close to several keywords.</summary>
    private static readonly string[] CommonKeywords =
    [
        "select", "from", "where", "group", "order", "by", "having", "limit", "join", "insert", "into", "values",
        "update", "set", "delete", "create", "table", "alter", "drop", "and", "or", "not", "null",
    ];

    /// <summary>Advice for <paramref name="error"/>, raised by <paramref name="statementText"/>.</summary>
    /// <param name="error">The failure.</param>
    /// <param name="statementText">The failing statement as the user wrote it (positions refer to it).</param>
    /// <param name="catalogue">The connection's catalogue so far, for name suggestions; null when not available.</param>
    /// <param name="connectionKind">Whether the connection is Aurora DSQL or local PostgreSQL.</param>
    public static ErrorAdvice Advise(
        QueryError error,
        string statementText,
        ISchemaSnapshot? catalogue,
        ConnectionKind connectionKind = ConnectionKind.Dsql)
    {
        ArgumentNullException.ThrowIfNull(error);
        var context = new Context(error, statementText ?? string.Empty, catalogue, connectionKind);
        var (hint, fixes, warning) = Rule(context);
        if (fixes.Count == 0)
        {
            fixes.Add(context.GoTo ?? new ErrorFix(FixKind.Retry, "Retry"));
        }

        return new ErrorAdvice(
            string.IsNullOrWhiteSpace(hint) ? "See the server's message above." : hint,
            fixes,
            warning,
            context.Line,
            context.Column,
            context.CaretLength);
    }

    private static (string Hint, List<ErrorFix> Fixes, bool Warning) Rule(Context c)
    {
        var e = c.Error;
        var state = e.SqlState ?? string.Empty;
        var message = e.Message ?? string.Empty;
        var isLocal = c.ConnectionKind == ConnectionKind.LocalPostgres;

        if (e.Kind == QueryErrorKind.Conflict || state is "40001" or "40P01")
        {
            return (
                isLocal
                    ? "Serialization or deadlock conflict: another transaction changed the same rows first. Safe to retry when the statement is idempotent."
                    : "Aurora DSQL uses optimistic concurrency: another transaction changed the same rows first. Nothing from this transaction was applied. Safe to retry when the statement is idempotent.",
                [new ErrorFix(FixKind.Retry, "Retry")],
                true);
        }

        if (e.Kind == QueryErrorKind.Syntax || state == "42601")
        {
            return Syntax(c, message);
        }

        if (state == "42703")
        {
            return Column(c, message);
        }

        if (state == "42P01")
        {
            return Relation(c, message);
        }

        if (e.Kind == QueryErrorKind.UndefinedObject)
        {
            return ("PostgreSQL could not find that object. Check the name and its argument types.", c.GoToOrNone(), false);
        }

        if (e.Kind == QueryErrorKind.Permission || state == "42501")
        {
            var fixes = new List<ErrorFix> { new(FixKind.EditConnection, "Use another role") };
            fixes.AddRange(c.GoToOrNone());
            return ("The role lacks the privilege. An administrator can GRANT it.", fixes, false);
        }

        if (e.Kind == QueryErrorKind.ReadOnly || state == "25006")
        {
            return ("This connection is read-only. Edit the connection to allow writes.", [new ErrorFix(FixKind.EditConnection, "Edit connection")], false);
        }

        // The mapper files 53xxx (insufficient resources) under Limit too; those get their own class hint below.
        if ((e.Kind == QueryErrorKind.Limit && !state.StartsWith("53", StringComparison.Ordinal)) || (!isLocal && LooksLikeRowLimit(message)))
        {
            return isLocal
                ? ("PostgreSQL reported a size or resource limit.", c.GoToOrNone(), false)
                : (
                    "Aurora DSQL limits how many rows one transaction may modify. Split the work into batches, for example by primary key range.",
                    [new ErrorFix(FixKind.Docs, "Docs: quotas", Target: QuotasUrl)],
                    false);
        }

        if (e.Kind == QueryErrorKind.Unsupported || state == "0A000")
        {
            return isLocal
                ? ("PostgreSQL does not support this feature.", c.GoToOrNone(), false)
                : Unsupported(c);
        }

        if (e.Kind == QueryErrorKind.Timeout || state == "57014")
        {
            return ("The server cancelled the statement because it ran too long.", [new ErrorFix(FixKind.Retry, "Retry")], false);
        }

        if (e.Kind == QueryErrorKind.Auth)
        {
            return Auth(e);
        }

        if (state.Length == 5 && ByClass(c, state) is { } byClass)
        {
            return byClass;
        }

        if (e.Kind == QueryErrorKind.Connection)
        {
            return (
                isLocal
                    ? "The connection failed. Check that the local PostgreSQL server is running, then retry."
                    : "The connection failed. Check the network and the cluster's status, then retry.",
                [new ErrorFix(FixKind.Retry, "Retry")],
                false);
        }

        var fallback = string.IsNullOrWhiteSpace(e.Hint) ? "See the server's message above." : e.Hint;
        return (fallback, c.GoToOrNone(), false);
    }

    private static (string, List<ErrorFix>, bool) Auth(QueryError e) => e.AuthFailure switch
    {
        AuthFailureKind.PasswordRequired => (
            "Password authentication is required for this connection. Enter the password in the banner below, then retry.",
            [new ErrorFix(FixKind.Retry, "Retry")],
            false),
        AuthFailureKind.SsoExpired => (
            "The AWS SSO session for this connection's profile has expired. Sign in, then run again. Open tabs and results are kept.",
            [new ErrorFix(FixKind.SignIn, "Sign in with AWS SSO")],
            false),
        AuthFailureKind.AccessDenied => (
            "AWS refused the auth token request. The profile's identity needs dsql:DbConnect (or dsql:DbConnectAdmin for admin). Refresh the token once the policy allows it.",
            [new ErrorFix(FixKind.RefreshToken, "Refresh token"), new ErrorFix(FixKind.EditConnection, "Edit connection")],
            false),
        AuthFailureKind.ProfileNotFound or AuthFailureKind.CredentialSource => (
            "The AWS profile could not produce credentials. Check it in ~/.aws/config, then refresh the token.",
            [new ErrorFix(FixKind.RefreshToken, "Refresh token"), new ErrorFix(FixKind.EditConnection, "Edit connection")],
            false),
        _ => (
            "Stoat could not get an auth token for this connection, so nothing was sent. Refresh the token, then run again.",
            [new ErrorFix(FixKind.RefreshToken, "Refresh token")],
            false),
    };

    /// <summary>
    /// Advice by SQLSTATE class for data (22), integrity (23), authorization (28), connection (08) and resource (53)
    /// errors; the server's own HINT, when it sent one, is more specific and wins. Null for other classes.
    /// </summary>
    private static (string, List<ErrorFix>, bool)? ByClass(Context c, string state)
    {
        var serverHint = string.IsNullOrWhiteSpace(c.Error.Hint) ? null : c.Error.Hint;
        var isLocal = c.ConnectionKind == ConnectionKind.LocalPostgres;
        (string, List<ErrorFix>, bool) Hint(string hint, List<ErrorFix> fixes) => (serverHint ?? hint, fixes, false);
        return state[..2] switch
        {
            "22" => Hint(
                state switch
                {
                    "22012" => "A division by zero. Guard the divisor, for example with NULLIF(divisor, 0).",
                    "22001" => "A value is longer than its column allows. Shorten it, or widen the column.",
                    "22003" => "A number is out of range for its type. Use a wider type, or check the values.",
                    "22P02" or "22007" or "22008" => "A value could not be read as its type. Check the literal's format and any casts.",
                    _ => "A value is not valid for its type or for the operation (a data exception). Check the literals, the casts and the values in the rows involved.",
                },
                c.GoToOrNone()),
            "23" => Hint(
                state switch
                {
                    "23505" => "A row with the same unique key already exists. The server's detail names the key.",
                    "23503" => "The change would leave a reference to a row that does not exist. Insert or keep the referenced row first.",
                    "23502" => "A column that does not allow NULL would be NULL. Give it a value.",
                    "23514" => "A row would fail a CHECK constraint. The server's detail names the row.",
                    _ => "The change breaks an integrity constraint. The server's detail names it.",
                },
                c.GoToOrNone()),
            "28" => isLocal
                ? Hint(
                    "The server refused the login. Check the username and password in the connection settings.",
                    [new ErrorFix(FixKind.EditConnection, "Edit connection")])
                : Hint(
                    "The server refused the login. The auth token may have expired, or the database role may not exist or not be allowed to connect. Refresh the token, or check the connection's role.",
                    [new ErrorFix(FixKind.RefreshToken, "Refresh token"), new ErrorFix(FixKind.EditConnection, "Edit connection")]),
            "08" => Hint(
                isLocal
                    ? "The connection to the server broke. Check that the server is running, then retry. A write that was running may or may not have committed: check before running it again."
                    : "The connection to the cluster broke. Check the network and the cluster's status, then retry. A write that was running may or may not have committed: check before running it again.",
                [new ErrorFix(FixKind.Retry, "Retry")]),
            "53" => Hint(
                "The server ran short of a resource, such as memory or connections. Retry in a moment, or ask for less: add a LIMIT, narrow the WHERE clause or split the work.",
                [new ErrorFix(FixKind.Retry, "Retry")]),
            _ => null,
        };
    }

    private static bool LooksLikeRowLimit(string message) =>
        message.Contains("exceeds the maximum", StringComparison.OrdinalIgnoreCase)
        || message.Contains("modified rows", StringComparison.OrdinalIgnoreCase)
        || message.Contains("rows modified", StringComparison.OrdinalIgnoreCase)
        || message.Contains("row limit", StringComparison.OrdinalIgnoreCase);

    // Syntax

    private static (string, List<ErrorFix>, bool) Syntax(Context c, string message)
    {
        if (SyntaxNear().Match(message) is { Success: true } match
            && match.Groups["word"].Value is { Length: > 1 } word
            && word.All(char.IsAsciiLetter)
            && ClosestKeyword(word) is { } keyword
            && c.FindTokens([word]) is [var token])
        {
            var replacement = MatchCase(keyword, word);
            var fixes = new List<ErrorFix>
            {
                new(FixKind.ReplaceText, $"Fix: replace with {replacement}", token.Start, token.Length, replacement),
            };
            fixes.AddRange(c.GoToOrNone());
            return ($"Did you mean {replacement}?", fixes, false);
        }

        if (c.Line is { } line && c.Column is { } column)
        {
            return (string.Create(CultureInfo.InvariantCulture, $"Check the statement near Ln {line}, Col {column}."), c.GoToOrNone(), false);
        }

        return (
            string.IsNullOrWhiteSpace(c.Error.Hint) ? "Check the statement's syntax." : c.Error.Hint,
            [new ErrorFix(FixKind.Docs, "Docs: SQL syntax", Target: SyntaxUrl)],
            false);
    }

    /// <summary>
    /// The keyword within edit distance 1 (words of up to 4 letters) or 2 of <paramref name="word"/>, preferring the
    /// common clause keywords; null when the word is itself a keyword, shorter than 3 letters (too many keywords are
    /// one edit from any two letters) or nothing is close.
    /// </summary>
    internal static string? ClosestKeyword(string word)
    {
        if (word.Length < 3 || SqlKeywords.IsKeyword(word))
        {
            return null;
        }

        var max = word.Length <= 4 ? 1 : 2;
        return Closest(CommonKeywords, word, max) ?? Closest(SqlKeywords.Keywords, word, max);
    }

    private static string? Closest(IEnumerable<string> candidates, string word, int max)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var candidate in candidates)
        {
            var distance = Distance(word, candidate, max);
            if (distance <= max && distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>Lower case when the user wrote lower case; otherwise upper case.</summary>
    private static string MatchCase(string suggestion, string original) =>
        original.Any(char.IsLetter) && !original.Any(char.IsUpper)
            ? suggestion.ToLowerInvariant()
            : suggestion.ToUpperInvariant();

    // 42703

    private static (string, List<ErrorFix>, bool) Column(Context c, string message)
    {
        string? qualifier = null;
        string name;
        if (QuotedColumn().Match(message) is { Success: true } quoted)
        {
            name = UnescapeQuoted(quoted.Groups["name"].Value);
        }
        else if (QualifiedColumn().Match(message) is { Success: true } qualified)
        {
            qualifier = qualified.Groups["q"].Value;
            name = qualified.Groups["name"].Value;
        }
        else
        {
            return ("No column of that name in the tables this statement reads.", c.GoToOrNone(), false);
        }

        var tables = c.TablesInScope(qualifier);
        if (tables.Count == 0)
        {
            return ("No column of that name in the tables this statement reads.", c.GoToOrNone(), false);
        }

        (string Schema, string Table, ColumnInfo Column, int Rank)? best = null;
        foreach (var (schema, table, detail) in tables)
        {
            foreach (var column in detail.Columns)
            {
                if (string.Equals(column.Name, name, StringComparison.Ordinal))
                {
                    continue;
                }

                var rank = NameRank(name, column.Name);
                if (rank is { } r && (best is null || r < best.Value.Rank))
                {
                    best = (schema, table, column, r);
                }
            }
        }

        if (best is not { } match)
        {
            return ("No column of that name in the tables this statement reads.", c.GoToOrNone(), false);
        }

        var qualifiedTable = $"{match.Schema}.{match.Table}";
        var replacement = SqlIdentifier.Quote(match.Column.Name);
        var fixes = new List<ErrorFix>();
        var parts = qualifier is null ? new[] { name } : [qualifier, name];
        if (c.FindTokens(parts) is { Count: > 0 } found)
        {
            var token = found[^1];
            var label = qualifier is null ? replacement : $"{c.Text.Substring(found[0].Start, found[^1].Start - found[0].Start)}{replacement}";
            fixes.Add(new ErrorFix(FixKind.ReplaceText, $"Fix: {label}", token.Start, token.Length, replacement));
        }

        fixes.Add(new ErrorFix(FixKind.ShowTable, $"Show {qualifiedTable}", Target: qualifiedTable));
        fixes.AddRange(c.GoToOrNone());
        return ($"Closest match in {qualifiedTable}: {match.Column.Name} {TypeNames.Abbreviate(match.Column.DataType)}.", fixes, false);
    }

    /// <summary>Edit distance up to 2 ranks by distance; a prefix match beyond that ranks 3; anything else null.</summary>
    private static int? NameRank(string written, string candidate)
    {
        var distance = Distance(written, candidate, 2);
        if (distance <= 2)
        {
            return distance;
        }

        return written.Length >= 2
            && (candidate.StartsWith(written, StringComparison.OrdinalIgnoreCase) || written.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            ? 3
            : null;
    }

    // 42P01

    private static (string, List<ErrorFix>, bool) Relation(Context c, string message)
    {
        const string NoTable = "No table or view of that name. The catalogue may be stale: refresh the explorer.";
        if (QuotedRelation().Match(message) is not { Success: true } match || c.Catalogue?.Schemas is not { } schemas)
        {
            return (NoTable, c.GoToOrNone(), false);
        }

        var written = UnescapeQuoted(match.Groups["name"].Value);
        var dot = written.LastIndexOf('.');
        var writtenSchema = dot > 0 ? written[..dot] : null;
        var writtenTable = dot > 0 ? written[(dot + 1)..] : written;

        (TableSummary Table, int Distance)? best = null;
        foreach (var schema in schemas)
        {
            if (c.Catalogue.TablesOf(schema.Name) is not { } tables)
            {
                continue;
            }

            foreach (var table in tables)
            {
                var distance = writtenSchema is null
                    ? Distance(writtenTable, table.Name, 2)
                    : Distance(written, $"{table.Schema}.{table.Name}", 2);
                if (distance > 2)
                {
                    continue;
                }

                // Exactly what was written and where it would resolve: the catalogue cannot help.
                var same = distance == 0 && (writtenSchema is not null || table.Schema == SqlCompletion.DefaultSchema);
                if (same)
                {
                    continue;
                }

                if (best is null
                    || distance < best.Value.Distance
                    || (distance == best.Value.Distance && Preferred(table, best.Value.Table)))
                {
                    best = (table, distance);
                }
            }
        }

        if (best is not { } found)
        {
            return (NoTable, c.GoToOrNone(), false);
        }

        var display = $"{found.Table.Schema}.{found.Table.Name}";
        var replacement = writtenSchema is null && found.Table.Schema == SqlCompletion.DefaultSchema
            ? SqlIdentifier.Quote(found.Table.Name)
            : found.Table.QualifiedName;
        var fixes = new List<ErrorFix>();
        var parts = writtenSchema is null ? new[] { writtenTable } : [writtenSchema, writtenTable];
        if (c.FindTokens(parts) is { Count: > 0 } span)
        {
            fixes.Add(new ErrorFix(FixKind.ReplaceText, $"Fix: replace with {display}", span[0].Start, span[^1].End - span[0].Start, replacement));
        }

        fixes.Add(new ErrorFix(FixKind.ShowTable, $"Show {display}", Target: display));
        fixes.AddRange(c.GoToOrNone());
        return ($"Did you mean {display}?", fixes, false);
    }

    /// <summary>Among equally close tables: the default schema first, then alphabetical.</summary>
    private static bool Preferred(TableSummary candidate, TableSummary current)
    {
        var candidatePublic = candidate.Schema == SqlCompletion.DefaultSchema;
        var currentPublic = current.Schema == SqlCompletion.DefaultSchema;
        if (candidatePublic != currentPublic)
        {
            return candidatePublic;
        }

        return string.CompareOrdinal($"{candidate.Schema}.{candidate.Name}", $"{current.Schema}.{current.Name}") < 0;
    }

    // 0A000

    private static (string, List<ErrorFix>, bool) Unsupported(Context c)
    {
        var significant = c.Tokens.Where(t => !t.IsTrivia).Take(4).ToList();
        var i = 0;
        if (Is(c, significant, i, "create"))
        {
            i++;
            if (Is(c, significant, i, "unique"))
            {
                i++;
            }

            if (Is(c, significant, i, "index") && !Is(c, significant, i + 1, "async"))
            {
                var index = significant[i];
                var insert = MatchCase(" ASYNC", index.Text(c.Text));
                return (
                    "On Aurora DSQL, CREATE INDEX on a table builds asynchronously. Use CREATE INDEX ASYNC and track the job in sys.jobs.",
                    [new ErrorFix(FixKind.ReplaceText, "Fix: CREATE INDEX ASYNC", index.End, 0, insert)],
                    false);
            }
        }

        return (
            "Aurora DSQL does not support this PostgreSQL feature.",
            [new ErrorFix(FixKind.Docs, "Docs: unsupported features", Target: UnsupportedUrl)],
            false);
    }

    private static bool Is(Context c, List<SqlToken> tokens, int i, string word) =>
        i < tokens.Count && tokens[i].Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier
        && tokens[i].Text(c.Text).Equals(word, StringComparison.OrdinalIgnoreCase);

    // Edit distance

    /// <summary>
    /// Case-insensitive optimal string alignment distance (Damerau-Levenshtein with adjacent transpositions). Returns
    /// <c>max + 1</c> as soon as the distance must exceed <paramref name="max"/>.
    /// </summary>
    internal static int Distance(string a, string b, int max)
    {
        if (Math.Abs(a.Length - b.Length) > max)
        {
            return max + 1;
        }

        var rowLen = b.Length + 1;
        Span<int> rows = rowLen <= 128 ? stackalloc int[rowLen * 3] : new int[rowLen * 3];
        var off2 = 0;
        var off1 = rowLen;
        var off0 = rowLen * 2;
        for (var j = 0; j <= b.Length; j++)
        {
            rows[off1 + j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            rows[off0] = i;
            var rowMin = i;
            var ai = char.ToLowerInvariant(a[i - 1]);
            for (var j = 1; j <= b.Length; j++)
            {
                var bj = char.ToLowerInvariant(b[j - 1]);
                var cost = ai == bj ? 0 : 1;
                var value = Math.Min(Math.Min(rows[off1 + j] + 1, rows[off0 + j - 1] + 1), rows[off1 + j - 1] + cost);
                if (i > 1 && j > 1 && ai == char.ToLowerInvariant(b[j - 2]) && char.ToLowerInvariant(a[i - 2]) == bj)
                {
                    value = Math.Min(value, rows[off2 + j - 2] + 1);
                }

                rows[off0 + j] = value;
                rowMin = Math.Min(rowMin, value);
            }

            if (rowMin > max)
            {
                return max + 1;
            }

            (off2, off1, off0) = (off1, off0, off2);
        }

        return Math.Min(rows[off1 + b.Length], max + 1);
    }

    // Messages

    [GeneratedRegex("""syntax error at or near "(?<word>.*)"$""", RegexOptions.CultureInvariant)]
    private static partial Regex SyntaxNear();

    [GeneratedRegex("""column "(?<name>(?:[^"]|"")+)"(?: of relation "[^"]*")? does not exist""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedColumn();

    [GeneratedRegex("""column (?<q>[\p{L}_][\p{L}\p{N}_$]*)\.(?<name>[\p{L}_][\p{L}\p{N}_$]*) does not exist""", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedColumn();

    [GeneratedRegex("""relation "(?<name>(?:[^"]|"")+)" does not exist""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedRelation();

    /// <summary>The statement, its tokens and the error's position, worked out once.</summary>
    private sealed class Context
    {
        public Context(QueryError error, string text, ISchemaSnapshot? catalogue, ConnectionKind connectionKind)
        {
            Error = error;
            Text = text;
            Catalogue = catalogue;
            ConnectionKind = connectionKind;
            Tokens = SqlTokenizer.Tokenize(text);
            if (error.Position is { } position)
            {
                Offset = Math.Clamp(position - 1, 0, text.Length);
                var (line, column) = LineAndColumn(text, Offset.Value);
                Line = line;
                Column = column;
                CaretLength = TokenAt(Offset.Value) is { } token ? token.End - Offset.Value : 1;
                GoTo = new ErrorFix(FixKind.GoToLine, string.Create(CultureInfo.InvariantCulture, $"Go to Ln {line}"));
            }
        }

        public QueryError Error { get; }

        public string Text { get; }

        public ISchemaSnapshot? Catalogue { get; }

        public ConnectionKind ConnectionKind { get; }

        public IReadOnlyList<SqlToken> Tokens { get; }

        /// <summary>0-based offset of the error in <see cref="Text"/>, clamped.</summary>
        public int? Offset { get; }

        public int? Line { get; }

        public int? Column { get; }

        public int CaretLength { get; } = 1;

        public ErrorFix? GoTo { get; }

        public List<ErrorFix> GoToOrNone() => GoTo is { } fix ? [fix] : [];

        private static (int Line, int Column) LineAndColumn(string text, int offset)
        {
            var line = 1;
            var column = 1;
            for (var i = 0; i < offset; i++)
            {
                var ch = text[i];
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    continue;
                }

                if (ch is '\n' or '\r')
                {
                    line++;
                    column = 1;
                }
                else
                {
                    column++;
                }
            }

            return (line, column);
        }

        private SqlToken? TokenAt(int offset)
        {
            foreach (var token in Tokens)
            {
                if (token.Start <= offset && offset < token.End)
                {
                    return token.Kind == SqlTokenKind.Whitespace ? null : token;
                }
            }

            return null;
        }

        /// <summary>
        /// The name tokens spelling <paramref name="parts"/> (joined by dots), case-insensitively: the occurrence at or
        /// after the error's offset when there is one, otherwise the first. Empty when not found.
        /// </summary>
        public List<SqlToken> FindTokens(string[] parts)
        {
            var significant = Tokens.Where(t => !t.IsTrivia).ToList();
            List<SqlToken>? first = null;
            for (var i = 0; i + (2 * (parts.Length - 1)) < significant.Count; i++)
            {
                var names = new List<SqlToken>(parts.Length);
                var ok = true;
                for (var p = 0; p < parts.Length && ok; p++)
                {
                    var name = significant[i + (2 * p)];
                    ok = IsName(name) && Unquote(name.Text(Text)).Equals(parts[p], StringComparison.OrdinalIgnoreCase)
                        && (p == parts.Length - 1 || significant[i + (2 * p) + 1].Kind == SqlTokenKind.Dot);
                    names.Add(name);
                }

                if (!ok)
                {
                    continue;
                }

                if (Offset is not { } offset || names[^1].End > offset)
                {
                    return names;
                }

                first ??= names;
            }

            return first ?? [];
        }

        /// <summary>
        /// The tables the statement reads with their loaded details; only the one matching <paramref name="qualifier"/>
        /// (by alias, else by table name) when given.
        /// </summary>
        public List<(string Schema, string Table, TableDetail Detail)> TablesInScope(string? qualifier)
        {
            var found = new List<(string, string, TableDetail)>();
            if (Catalogue is null)
            {
                return found;
            }

            var references = SqlCompletion.TableReferences(Text, Tokens, 0, Tokens.Count);
            if (qualifier is not null)
            {
                var byAlias = references.Where(r => string.Equals(r.Alias, qualifier, StringComparison.OrdinalIgnoreCase)).ToList();
                references = byAlias.Count > 0
                    ? byAlias
                    : [.. references.Where(r => r.Alias is null && string.Equals(r.Table, qualifier, StringComparison.OrdinalIgnoreCase))];
            }

            foreach (var reference in references)
            {
                foreach (var schema in SchemasFor(reference))
                {
                    if (Catalogue.DetailOf(schema, reference.Table) is { } detail
                        && !found.Exists(f => f.Item1 == schema && f.Item2 == reference.Table))
                    {
                        found.Add((schema, reference.Table, detail));
                        break;
                    }
                }
            }

            return found;
        }

        /// <summary>The schema a reference names, else the default schema, else every loaded schema holding the table.</summary>
        private IEnumerable<string> SchemasFor(TableReference reference)
        {
            if (reference.Schema is not null)
            {
                yield return reference.Schema;
                yield break;
            }

            yield return SqlCompletion.DefaultSchema;
            if (Catalogue?.Schemas is { } schemas)
            {
                foreach (var schema in schemas.Where(s =>
                    s.Name != SqlCompletion.DefaultSchema
                    && Catalogue.TablesOf(s.Name)?.Any(t => t.Name == reference.Table) == true))
                {
                    yield return schema.Name;
                }
            }
        }

        private static bool IsName(SqlToken t) =>
            t.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword;

        private static string Unquote(string name) =>
            name.Length >= 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : name;
    }

    private static string UnescapeQuoted(string name) =>
        name.Contains("\"\"", StringComparison.Ordinal) ? name.Replace("\"\"", "\"", StringComparison.Ordinal) : name;
}
