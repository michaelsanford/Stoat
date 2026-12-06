using System.Text;

namespace Stoat.Core.Sql;

/// <summary>
/// Formats SQL for reading, built on <see cref="SqlTokenizer"/> in a single pass over the significant tokens.
/// </summary>
/// <remarks>
/// <para>
/// Meaning never changes: string literals, quoted identifiers, comments, dollar-quoted bodies, numbers and parameters
/// are written byte for byte (a line comment loses only its trailing whitespace). Identifiers, type names and
/// function names keep their case; keywords become upper case, except a keyword that is a built-in function name
/// called with parentheses (<c>left(name, 3)</c>), which stays as written. Only whitespace outside literals and
/// comments changes, so incomplete or invalid SQL is formatted as far as it goes and never throws.
/// </para>
/// <para>Layout rules, with two-space indentation:</para>
/// <list type="bullet">
/// <item>Statements end at <c>;</c>, are formatted independently and are separated by a blank line. A comment on the
/// same line after the <c>;</c> stays with its statement.</item>
/// <item>Major clauses start a new line at the statement's indent: <c>SELECT</c>, <c>FROM</c>, <c>WHERE</c>,
/// <c>GROUP BY</c>, <c>HAVING</c>, <c>ORDER BY</c>, <c>LIMIT</c>, <c>OFFSET</c>, <c>FETCH</c>, <c>RETURNING</c>,
/// <c>VALUES</c>, <c>SET</c>, <c>UNION</c>, <c>INTERSECT</c>, <c>EXCEPT</c>, a leading <c>WITH</c>, <c>INSERT</c>,
/// <c>UPDATE</c>, <c>DELETE</c>, <c>ON CONFLICT</c> and every join (<c>JOIN</c>, <c>LEFT [OUTER] JOIN</c>,
/// <c>CROSS JOIN</c>, <c>NATURAL JOIN</c> and so on). Clause words inside ordinary parentheses (<c>OVER (ORDER BY
/// x)</c>, <c>extract(year FROM d)</c>) and in <c>GRANT</c>/<c>REVOKE</c> do not break.</item>
/// <item><c>AND</c> and <c>OR</c> in a <c>WHERE</c>, <c>HAVING</c> or join <c>ON</c> condition start a new line
/// indented one step, except the <c>AND</c> of <c>BETWEEN x AND y</c>.</item>
/// <item>A select list with more than one item puts each item on its own line, indented one step, with the comma at
/// the end of the line. <c>DISTINCT</c>, <c>ALL</c> and <c>DISTINCT ON (...)</c> stay on the <c>SELECT</c> line. Other
/// lists (<c>GROUP BY</c>, <c>ORDER BY</c>, <c>SET</c>, <c>VALUES</c>, function arguments) stay on one line.</item>
/// <item>A parenthesis followed by <c>SELECT</c> or <c>WITH</c> opens a subquery: its body is formatted with the same
/// rules one step further in, and the closing parenthesis goes on its own line at the indent of the line that
/// opened it.</item>
/// <item>Tokens are separated by one space, except: none before <c>,</c> <c>;</c> <c>)</c> <c>.</c>, none after
/// <c>(</c> <c>.</c>, none around <c>::</c> and subscript brackets, none after a unary minus or plus, and none between
/// a function name and its <c>(</c>. An <c>INSERT</c> column list and a <c>CREATE</c>/<c>ALTER</c> table name keep
/// the space (<c>INSERT INTO t (a, b)</c>). Two operators are always kept apart so they never fuse or start a
/// comment.</item>
/// <item>A comment that followed a token on the same line stays at the end of that line; a comment on its own line
/// stays on its own line, indented like the code after it. A line comment is always followed by a line break.</item>
/// <item>Output has no leading or trailing blank lines and ends with a single newline (an empty input gives an empty
/// output; a string, quoted identifier or comment left open at the end gets no newline, which would join it).
/// Formatting is idempotent: formatting the output again changes nothing.</item>
/// </list>
/// </remarks>
public static class SqlFormatter
{
    /// <summary>Formats <paramref name="sql"/> according to the rules above.</summary>
    public static string Format(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var tokens = SqlTokenizer.Tokenize(sql, out var endState);
        var statements = new List<string>();
        var from = 0;
        while (from < tokens.Count)
        {
            var to = StatementEnd(sql, tokens, from);
            var text = new StatementWriter(sql, tokens, from, to).Write();
            if (text.Length > 0)
            {
                statements.Add(text);
            }

            from = to;
        }

        if (statements.Count == 0)
        {
            return string.Empty;
        }

        var result = string.Join("\n\n", statements);

        // A literal or comment left open at the end would take the final line break into itself.
        var open = endState.Mode != SqlLexMode.Normal;
        return open ? result : result + "\n";
    }

    /// <summary>The token index after the statement that starts at <paramref name="from"/>: past its <c>;</c> and
    /// any comments on the same line after it.</summary>
    private static int StatementEnd(string sql, IReadOnlyList<SqlToken> tokens, int from)
    {
        var i = from;
        while (i < tokens.Count && tokens[i].Kind != SqlTokenKind.Semicolon)
        {
            i++;
        }

        if (i == tokens.Count)
        {
            return i;
        }

        var end = i + 1;
        for (var j = end; j < tokens.Count; j++)
        {
            var t = tokens[j];
            if (t.Kind == SqlTokenKind.Whitespace && !sql.AsSpan(t.Start, t.Length).Contains('\n'))
            {
                continue;
            }

            if (t.Kind is not (SqlTokenKind.BlockComment or SqlTokenKind.LineComment))
            {
                break;
            }

            end = j + 1;
            if (t.Kind == SqlTokenKind.LineComment)
            {
                break;
            }
        }

        return end;
    }

    private enum Clause
    {
        None,
        Select,
        From,
        On,
        Where,
        Having,
        Insert,
        Other,
    }

    /// <summary>One query level: the statement itself, or a parenthesised subquery.</summary>
    private sealed class Frame(int indent, int closeIndent)
    {
        /// <summary>Indent of this level's clauses.</summary>
        public int Indent { get; } = indent;

        /// <summary>Indent of the closing parenthesis of a subquery.</summary>
        public int CloseIndent { get; } = closeIndent;

        /// <summary>Ordinary (non-subquery) parentheses open inside this level.</summary>
        public int PlainDepth { get; set; }

        public Clause Clause { get; set; }

        /// <summary>The current select list has more than one item, one per line.</summary>
        public bool SelectPerLine { get; set; }

        /// <summary>Waiting for the first select item, to break the line before it.</summary>
        public bool AwaitingSelectItem { get; set; }

        /// <summary>A <c>BETWEEN</c> whose <c>AND</c> must not break.</summary>
        public bool BetweenPending { get; set; }

        /// <summary>Any code token seen at this level (a leading <c>WITH</c> is a clause, a later one is not).</summary>
        public bool Started { get; set; }
    }

    private sealed class StatementWriter
    {
        private static readonly HashSet<string> JoinPrefixes =
            new(["inner", "left", "right", "full", "cross", "natural", "outer"], StringComparer.Ordinal);

        private static readonly HashSet<string> SelectListEnds =
            new(["from", "into", "where", "group", "having", "order", "limit", "offset", "union", "intersect", "except", "window", "returning", "fetch", "for"], StringComparer.Ordinal);

        /// <summary>Keywords after which a minus or plus is still binary (<c>END - 1</c>).</summary>
        private static readonly HashSet<string> ValueKeywords =
            new(["end", "null", "true", "false", "current_date", "current_time", "current_timestamp", "current_user", "session_user", "user"], StringComparer.Ordinal);

        /// <summary>Keywords written against their parenthesis like a function: <c>CAST(x AS int)</c>.</summary>
        private static readonly HashSet<string> CallKeywords = new(["cast", "any", "some"], StringComparer.Ordinal);

        private static readonly HashSet<string> FunctionNames =
            new(SqlKeywords.Functions.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);

        private readonly string _sql;
        private readonly IReadOnlyList<SqlToken> _tokens;

        /// <summary>Token indices of everything but whitespace, in order.</summary>
        private readonly List<int> _sig = [];

        private readonly Stack<Frame> _frames = new();
        private readonly StringBuilder _out = new();
        private readonly bool _noClauses;
        private bool _isDdl;

        private int _lineIndent;
        private bool _lineEmpty = true;
        private int? _pendingBreak;
        private bool _afterLineComment;

        private SqlToken? _prev;
        private string _prevText = string.Empty;
        private bool _prevUnary;
        private bool _prevComment;

        public StatementWriter(string sql, IReadOnlyList<SqlToken> tokens, int from, int to)
        {
            _sql = sql;
            _tokens = tokens;
            for (var i = from; i < to; i++)
            {
                if (tokens[i].Kind != SqlTokenKind.Whitespace)
                {
                    _sig.Add(i);
                }
            }

            var first = KeywordAt(NextCode(-1));
            _noClauses = first is "grant" or "revoke";
            _isDdl = first is "create" or "alter";
            _frames.Push(new Frame(0, 0));
        }

        private Frame Current => _frames.Peek();

        public string Write()
        {
            for (var p = 0; p < _sig.Count; p++)
            {
                var token = _tokens[_sig[p]];
                if (token.Kind is SqlTokenKind.LineComment or SqlTokenKind.BlockComment)
                {
                    WriteComment(p, token);
                    continue;
                }

                WriteCode(p, token);
            }

            return _out.ToString();
        }

        private void WriteComment(int p, SqlToken token)
        {
            var text = token.Text(_sql);
            var isLine = token.Kind == SqlTokenKind.LineComment;
            if (isLine)
            {
                text = text.TrimEnd();
            }

            if (!_lineEmpty && !_afterLineComment && SameLineAsPrevious(p))
            {
                // A trailing comment: keep it at the end of the line, before any pending break.
                _out.Append(' ').Append(text);
            }
            else
            {
                var next = NextCode(p);
                int indent;
                if (next >= 0 && IsClauseStart(next))
                {
                    indent = Current.Indent;
                }
                else if (next >= 0 && _tokens[_sig[next]].Kind == SqlTokenKind.CloseParen && Current.PlainDepth == 0 && _frames.Count > 1)
                {
                    indent = Current.CloseIndent;
                }
                else
                {
                    indent = _lineEmpty ? _lineIndent : _pendingBreak ?? Current.Indent + 1;
                }

                BreakTo(indent);
                Emit(text, space: false);
            }

            if (isLine)
            {
                _pendingBreak ??= Current.Indent + 1;
                _afterLineComment = true;
            }

            _prevComment = true;
        }

        private void WriteCode(int p, SqlToken token)
        {
            var frame = Current;
            var text = token.Text(_sql);
            var keyword = token.Kind == SqlTokenKind.Keyword ? text.ToLowerInvariant() : null;
            var clauseStart = IsClauseStart(p);
            frame.Started = true;

            if (keyword is not null)
            {
                text = FunctionNames.Contains(keyword) && NextIs(p, SqlTokenKind.OpenParen) ? text : text.ToUpperInvariant();
            }

            if (clauseStart)
            {
                BreakTo(frame.Indent);
                StartClause(p, keyword!, frame);
            }
            else if (keyword is "and" or "or" && frame.PlainDepth == 0 && frame.Clause is Clause.Where or Clause.Having or Clause.On)
            {
                if (keyword == "and" && frame.BetweenPending)
                {
                    frame.BetweenPending = false;
                }
                else
                {
                    BreakTo(frame.Indent + 1);
                }
            }
            else if (frame.AwaitingSelectItem && frame.PlainDepth == 0
                && keyword is not ("distinct" or "all" or "on")
                && !(token.Kind == SqlTokenKind.OpenParen && KeywordAt(PrevCode(p)) == "on"))
            {
                frame.AwaitingSelectItem = false;
                BreakTo(frame.Indent + 1);
            }

            if (frame.PlainDepth == 0)
            {
                if (keyword == "between")
                {
                    frame.BetweenPending = true;
                }
                else if (keyword == "on" && !clauseStart && frame.Clause == Clause.From)
                {
                    frame.Clause = Clause.On;
                }
            }

            var unary = token.Kind == SqlTokenKind.Operator && text is "-" or "+" && IsUnaryPosition();
            switch (token.Kind)
            {
                case SqlTokenKind.OpenParen:
                    Emit(text, NeedsSpace(token, text));
                    if (KeywordAt(NextCode(p)) is "select" or "with")
                    {
                        var sub = new Frame(_lineIndent + 1, _lineIndent);
                        _frames.Push(sub);
                        BreakTo(sub.Indent);
                    }
                    else
                    {
                        frame.PlainDepth++;
                    }

                    break;

                case SqlTokenKind.CloseParen:
                    if (frame.PlainDepth > 0)
                    {
                        frame.PlainDepth--;
                        Emit(text, NeedsSpace(token, text));
                    }
                    else if (_frames.Count > 1)
                    {
                        _frames.Pop();
                        BreakTo(frame.CloseIndent);
                        Emit(text, space: false);
                    }
                    else
                    {
                        Emit(text, NeedsSpace(token, text));
                    }

                    break;

                case SqlTokenKind.Comma:
                    Emit(text, space: false);
                    if (frame.Clause == Clause.Select && frame.SelectPerLine && frame.PlainDepth == 0)
                    {
                        BreakTo(frame.Indent + 1);
                    }

                    break;

                case SqlTokenKind.Semicolon:
                    if (_afterLineComment)
                    {
                        BreakTo(0);
                    }
                    else
                    {
                        _pendingBreak = null;
                    }

                    Emit(text, space: false);
                    break;

                default:
                    Emit(text, NeedsSpace(token, text));
                    break;
            }

            _prev = token;
            _prevText = text;
            _prevUnary = unary;
            _prevComment = false;
        }

        private void StartClause(int p, string keyword, Frame frame)
        {
            frame.BetweenPending = false;
            frame.AwaitingSelectItem = false;
            switch (keyword)
            {
                case "select":
                    _isDdl = false;
                    frame.Clause = Clause.Select;
                    frame.SelectPerLine = SelectListHasSeveralItems(p);
                    frame.AwaitingSelectItem = frame.SelectPerLine;
                    break;
                case "with" or "values":
                    _isDdl = false;
                    frame.Clause = Clause.Other;
                    break;
                case "from" or "join" or "inner" or "left" or "right" or "full" or "cross" or "natural":
                    frame.Clause = Clause.From;
                    break;
                case "where":
                    frame.Clause = Clause.Where;
                    break;
                case "having":
                    frame.Clause = Clause.Having;
                    break;
                case "insert":
                    frame.Clause = Clause.Insert;
                    break;
                default:
                    frame.Clause = Clause.Other;
                    break;
            }
        }

        /// <summary>Whether the keyword at <paramref name="p"/> starts a major clause of the current level.</summary>
        private bool IsClauseStart(int p)
        {
            if (_noClauses || Current.PlainDepth > 0)
            {
                return false;
            }

            var keyword = KeywordAt(p);
            if (keyword is null)
            {
                return false;
            }

            var prevAt = PrevCode(p);
            var prev = KeywordAt(prevAt);
            return keyword switch
            {
                "select" or "where" or "having" or "limit" or "offset" or "fetch" or "returning" or "union"
                    or "intersect" or "except" or "insert" => true,
                "values" => prev != "default",
                "from" => prev is not ("delete" or "distinct"),
                "set" => !_isDdl && !(prev is "delete" or "update" && KeywordAt(PrevCode(prevAt)) == "on"),
                "with" => !Current.Started,
                "update" => prev is not ("do" or "for" or "on" or "key"),
                "delete" => prev != "on",
                "group" or "order" => KeywordAt(NextCode(p)) == "by",
                "on" => KeywordAt(NextCode(p)) == "conflict",
                "join" => prev is null || !JoinPrefixes.Contains(prev),
                "inner" or "left" or "right" or "full" or "cross" or "natural" =>
                    (prev is null || !JoinPrefixes.Contains(prev)) && LeadsToJoin(p),
                _ => false,
            };
        }

        private bool LeadsToJoin(int p)
        {
            var q = NextCode(p);
            while (KeywordAt(q) is "outer" or "inner" or "left" or "right" or "full")
            {
                q = NextCode(q);
            }

            return KeywordAt(q) == "join";
        }

        /// <summary>Whether the select list after <paramref name="p"/> has a comma outside parentheses.</summary>
        private bool SelectListHasSeveralItems(int p)
        {
            var depth = 0;
            for (var q = NextCode(p); q >= 0; q = NextCode(q))
            {
                var token = _tokens[_sig[q]];
                switch (token.Kind)
                {
                    case SqlTokenKind.OpenParen:
                        depth++;
                        break;
                    case SqlTokenKind.CloseParen when depth == 0:
                    case SqlTokenKind.Semicolon:
                        return false;
                    case SqlTokenKind.CloseParen:
                        depth--;
                        break;
                    case SqlTokenKind.Comma when depth == 0:
                        return true;
                    case SqlTokenKind.Keyword when depth == 0 && SelectListEnds.Contains(KeywordAt(q)!):
                        return false;
                    default:
                        break;
                }
            }

            return false;
        }

        private bool IsUnaryPosition()
        {
            if (_prev is not { } prev)
            {
                return true;
            }

            return prev.Kind switch
            {
                SqlTokenKind.OpenParen or SqlTokenKind.Comma => true,
                SqlTokenKind.Operator => _prevText != "]",
                SqlTokenKind.Keyword => !ValueKeywords.Contains(_prevText.ToLowerInvariant()),
                _ => false,
            };
        }

        private bool NeedsSpace(SqlToken token, string text)
        {
            if (_prevComment)
            {
                return true;
            }

            if (_prev is not { } prev)
            {
                return false;
            }

            var kind = token.Kind;
            if (kind is SqlTokenKind.Comma or SqlTokenKind.Semicolon or SqlTokenKind.CloseParen)
            {
                return false;
            }

            // Keep a number and a dot apart so they cannot fuse into one number (1 .x, x. 5).
            if ((kind == SqlTokenKind.Dot && prev.Kind == SqlTokenKind.Number) || (prev.Kind == SqlTokenKind.Dot && kind == SqlTokenKind.Number))
            {
                return true;
            }

            if (kind == SqlTokenKind.Dot || prev.Kind is SqlTokenKind.OpenParen or SqlTokenKind.Dot)
            {
                return false;
            }

            var isOperator = kind == SqlTokenKind.Operator;
            var prevOperator = prev.Kind == SqlTokenKind.Operator;
            if (isOperator && prevOperator && !IsBracket(text) && !IsBracket(_prevText))
            {
                // Two operators written together would fuse into one, or start a comment (- -1, / *).
                return true;
            }

            if ((isOperator && IsTight(text)) || (prevOperator && _prevText is "::" or "[" or ":") || _prevUnary)
            {
                return false;
            }

            if (kind == SqlTokenKind.OpenParen)
            {
                switch (prev.Kind)
                {
                    case SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier:
                        // A call has no space; an INSERT column list and a CREATE TABLE name do.
                        return Current.PlainDepth == 0 && (Current.Clause == Clause.Insert || _isDdl);
                    case SqlTokenKind.Keyword:
                        var word = _prevText.ToLowerInvariant();
                        return !CallKeywords.Contains(word) && !FunctionNames.Contains(word);
                    default:
                        break;
                }
            }

            return true;
        }

        private static bool IsBracket(string text) => text is "[" or "]";

        private static bool IsTight(string text) => text is "::" or "[" or "]" or ":";

        private void BreakTo(int indent)
        {
            if (_lineEmpty)
            {
                _lineIndent = indent;
            }
            else
            {
                _pendingBreak = indent;
            }
        }

        private void Emit(string text, bool space)
        {
            if (_pendingBreak is { } indent)
            {
                _out.Append('\n');
                _lineEmpty = true;
                _lineIndent = indent;
                _pendingBreak = null;
            }

            if (_lineEmpty)
            {
                _out.Append(' ', _lineIndent * 2);
                _lineEmpty = false;
            }
            else if (space)
            {
                _out.Append(' ');
            }

            _out.Append(text);
            _afterLineComment = false;
        }

        private bool SameLineAsPrevious(int p)
        {
            if (p == 0)
            {
                return false;
            }

            var end = _tokens[_sig[p - 1]].End;
            return !_sql.AsSpan(end, _tokens[_sig[p]].Start - end).Contains('\n');
        }

        private bool NextIs(int p, SqlTokenKind kind)
        {
            var q = NextCode(p);
            return q >= 0 && _tokens[_sig[q]].Kind == kind;
        }

        /// <summary>Position in <see cref="_sig"/> of the next token after <paramref name="p"/> that is not a comment, or -1.</summary>
        private int NextCode(int p)
        {
            for (var q = p + 1; q < _sig.Count; q++)
            {
                if (!_tokens[_sig[q]].IsTrivia)
                {
                    return q;
                }
            }

            return -1;
        }

        private int PrevCode(int p)
        {
            for (var q = p - 1; q >= 0; q--)
            {
                if (!_tokens[_sig[q]].IsTrivia)
                {
                    return q;
                }
            }

            return -1;
        }

        /// <summary>The lower-case keyword at <paramref name="p"/>, or null when it is not a keyword.</summary>
        private string? KeywordAt(int p) =>
            p >= 0 && _tokens[_sig[p]] is { Kind: SqlTokenKind.Keyword } t ? _sql.Substring(t.Start, t.Length).ToLowerInvariant() : null;
    }
}
