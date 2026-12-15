using System.Buffers;

namespace Stoat.Core.Sql;

/// <summary>What a token is, for colouring, completion and formatting.</summary>
public enum SqlTokenKind
{
    Whitespace,
    Keyword,
    Identifier,

    /// <summary><c>"Order Items"</c>.</summary>
    QuotedIdentifier,

    /// <summary><c>'text'</c>, <c>E'\n'</c>, <c>$$body$$</c>, <c>$tag$body$tag$</c>.</summary>
    StringLiteral,
    Number,
    LineComment,
    BlockComment,

    /// <summary><c>$1</c>.</summary>
    Parameter,
    Operator,
    Comma,
    Semicolon,
    Dot,
    OpenParen,
    CloseParen,

    /// <summary>A character the tokenizer does not recognise.</summary>
    Other,
}

/// <summary>A token: its kind and where it is in the text.</summary>
public readonly record struct SqlToken(SqlTokenKind Kind, int Start, int Length)
{
    public int End => Start + Length;

    /// <summary>Whitespace and comments: skipped when reading the shape of a statement.</summary>
    public bool IsTrivia => Kind is SqlTokenKind.Whitespace or SqlTokenKind.LineComment or SqlTokenKind.BlockComment;

    public string Text(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Substring(Start, Length);
    }
}

/// <summary>
/// Where a line starts inside a multi-line construct, so an editor can tokenize one line at a time: inside a block
/// comment (with its nesting depth), a quoted string, a quoted identifier or a dollar-quoted body.
/// </summary>
public readonly record struct SqlLexState(SqlLexMode Mode, int Depth = 0, string? DollarTag = null, bool Escapes = false)
{
    public static SqlLexState Normal => default;
}

public enum SqlLexMode
{
    Normal,
    BlockComment,
    StringLiteral,
    QuotedIdentifier,
    DollarString,
}

/// <summary>
/// A PostgreSQL lexer: keywords, identifiers, quoted identifiers, strings (standard, <c>E''</c> escape and dollar
/// quoted), numbers, nested block comments, parameters, operators and punctuation. It never fails: unterminated
/// constructs run to the end of the text, and unknown characters become <see cref="SqlTokenKind.Other"/>.
/// </summary>
public static class SqlTokenizer
{
    private static readonly SearchValues<char> OperatorSpecials = SearchValues.Create("~!@#%^&|`?");

    /// <summary>Tokenizes a whole text.</summary>
    public static IReadOnlyList<SqlToken> Tokenize(string text) => Tokenize(text, out _);

    /// <summary>Tokenizes a whole text and outputs the lexer state at the end of the text.</summary>
    public static IReadOnlyList<SqlToken> Tokenize(string text, out SqlLexState endState)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<SqlToken>();
        endState = Scan(text.AsSpan(), 0, SqlLexState.Normal, tokens);
        return tokens;
    }

    /// <summary>
    /// Tokenizes one line (without its line break) starting in <paramref name="start"/>, and returns the state the next
    /// line starts in. Offsets are relative to the line.
    /// </summary>
    public static SqlLexState TokenizeLine(ReadOnlySpan<char> line, SqlLexState start, List<SqlToken> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var end = Scan(line, 0, start, tokens);

        // A line comment never continues; anything else that is still open carries over the line break.
        return end;
    }

    private static SqlLexState Scan(ReadOnlySpan<char> s, int i, SqlLexState state, List<SqlToken> tokens)
    {
        // Resume a construct that was open at the start.
        switch (state.Mode)
        {
            case SqlLexMode.BlockComment:
                i = BlockComment(s, i, state.Depth, tokens, out state);
                break;
            case SqlLexMode.StringLiteral:
                i = QuotedString(s, i, i, state.Escapes, tokens, out state);
                break;
            case SqlLexMode.QuotedIdentifier:
                i = QuotedIdentifier(s, i, i, tokens, out state);
                break;
            case SqlLexMode.DollarString when !string.IsNullOrEmpty(state.DollarTag):
                i = DollarBody(s, i, i, state.DollarTag, tokens, out state);
                break;
            case SqlLexMode.DollarString:
                state = SqlLexState.Normal;
                break;
            default:
                break;
        }

        while (i < s.Length)
        {
            var c = s[i];
            var start = i;
            if (IsSpace(c))
            {
                while (i < s.Length && IsSpace(s[i]))
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Whitespace, start, i - start));
                continue;
            }

            if (c == '-' && Peek(s, i + 1) == '-')
            {
                // PostgreSQL ends a line comment at \n or \r, so a lone \r ends it too.
                i = LineEnd(s, i);
                tokens.Add(new SqlToken(SqlTokenKind.LineComment, start, i - start));
                continue;
            }

            if (c == '/' && Peek(s, i + 1) == '*')
            {
                i = BlockComment(s, i + 2, 1, tokens, out state, start);
                continue;
            }

            if (c == '\'')
            {
                i = QuotedString(s, start, i + 1, escapes: false, tokens, out state);
                continue;
            }

            if ((c is 'E' or 'e') && Peek(s, i + 1) == '\'')
            {
                i = QuotedString(s, start, i + 2, escapes: true, tokens, out state);
                continue;
            }

            // Bit strings B'0101', hex strings X'1F' and national strings N'text': one literal, not a word and a string.
            if ((c is 'B' or 'b' or 'X' or 'x' or 'N' or 'n') && Peek(s, i + 1) == '\'')
            {
                i = QuotedString(s, start, i + 2, escapes: false, tokens, out state);
                continue;
            }

            // Unicode escapes U&'d\0061t' and U&"d\0061t".
            if ((c is 'U' or 'u') && Peek(s, i + 1) == '&' && Peek(s, i + 2) is '\'' or '"')
            {
                i = Peek(s, i + 2) == '\''
                    ? QuotedString(s, start, i + 3, escapes: false, tokens, out state)
                    : QuotedIdentifier(s, start, i + 3, tokens, out state);
                continue;
            }

            if (c == '"')
            {
                i = QuotedIdentifier(s, start, i + 1, tokens, out state);
                continue;
            }

            if (c == '$')
            {
                if (char.IsAsciiDigit(Peek(s, i + 1)))
                {
                    i++;
                    while (i < s.Length && char.IsAsciiDigit(s[i]))
                    {
                        i++;
                    }

                    tokens.Add(new SqlToken(SqlTokenKind.Parameter, start, i - start));
                    continue;
                }

                if (DollarTag(s, i) is { } tag)
                {
                    i = DollarBody(s, start, i + tag.Length, tag, tokens, out state);
                    continue;
                }
            }

            if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek(s, i + 1))))
            {
                i = Number(s, i);
                tokens.Add(new SqlToken(SqlTokenKind.Number, start, i - start));
                continue;
            }

            if (IsIdentifierStart(c))
            {
                i++;
                while (i < s.Length && IsIdentifierPart(s[i]))
                {
                    i++;
                }

                var kind = SqlKeywords.IsKeyword(s[start..i]) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
                tokens.Add(new SqlToken(kind, start, i - start));
                continue;
            }

            switch (c)
            {
                case ',':
                    tokens.Add(new SqlToken(SqlTokenKind.Comma, start, 1));
                    i++;
                    continue;
                case ';':
                    tokens.Add(new SqlToken(SqlTokenKind.Semicolon, start, 1));
                    i++;
                    continue;
                case '.':
                    tokens.Add(new SqlToken(SqlTokenKind.Dot, start, 1));
                    i++;
                    continue;
                case '(':
                    tokens.Add(new SqlToken(SqlTokenKind.OpenParen, start, 1));
                    i++;
                    continue;
                case ')':
                    tokens.Add(new SqlToken(SqlTokenKind.CloseParen, start, 1));
                    i++;
                    continue;
                default:
                    break;
            }

            if (c is '[' or ']')
            {
                // Subscript brackets are punctuation, never part of an operator: a[1]=-1 is a [ 1 ] = -1.
                tokens.Add(new SqlToken(SqlTokenKind.Operator, start, 1));
                i++;
                continue;
            }

            if (IsOperatorChar(c))
            {
                while (i < s.Length && IsOperatorChar(s[i]) && s[i] is not ('[' or ']') && !(s[i] == '-' && Peek(s, i + 1) == '-') && !(s[i] == '/' && Peek(s, i + 1) == '*'))
                {
                    i++;
                }

                if (i == start)
                {
                    i++;
                }

                // PostgreSQL: a multi-character operator cannot end in + or - unless it also contains one of
                // ~ ! @ # % ^ & | ` ?, so x=-1 is x = -1, not x =- 1.
                if (i - start > 1 && s[start..i].IndexOfAny(OperatorSpecials) < 0)
                {
                    while (i - start > 1 && s[i - 1] is '+' or '-')
                    {
                        i--;
                    }
                }

                tokens.Add(new SqlToken(SqlTokenKind.Operator, start, i - start));
                continue;
            }

            tokens.Add(new SqlToken(SqlTokenKind.Other, start, 1));
            i++;
        }

        return state;
    }

    private static char Peek(ReadOnlySpan<char> s, int i) => i < s.Length ? s[i] : '\0';

    private static int LineEnd(ReadOnlySpan<char> s, int i)
    {
        var at = s[i..].IndexOfAny('\n', '\r');
        return at < 0 ? s.Length : i + at;
    }

    private static int BlockComment(ReadOnlySpan<char> s, int i, int depth, List<SqlToken> tokens, out SqlLexState state, int? tokenStart = null)
    {
        var start = tokenStart ?? i;
        while (i < s.Length && depth > 0)
        {
            if (s[i] == '/' && Peek(s, i + 1) == '*')
            {
                depth++;
                i += 2;
            }
            else if (s[i] == '*' && Peek(s, i + 1) == '/')
            {
                depth--;
                i += 2;
            }
            else
            {
                i++;
            }
        }

        if (i > start)
        {
            tokens.Add(new SqlToken(SqlTokenKind.BlockComment, start, i - start));
        }

        state = depth > 0 ? new SqlLexState(SqlLexMode.BlockComment, depth) : SqlLexState.Normal;
        return i;
    }

    private static int QuotedString(ReadOnlySpan<char> s, int start, int i, bool escapes, List<SqlToken> tokens, out SqlLexState state)
    {
        while (i < s.Length)
        {
            if (escapes && s[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (s[i] == '\'')
            {
                if (Peek(s, i + 1) == '\'')
                {
                    i += 2;
                    continue;
                }

                i++;
                tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, start, i - start));
                state = SqlLexState.Normal;
                return i;
            }

            i++;
        }

        i = Math.Min(i, s.Length);
        if (i > start)
        {
            tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, start, i - start));
        }

        state = new SqlLexState(SqlLexMode.StringLiteral, Escapes: escapes);
        return i;
    }

    private static int QuotedIdentifier(ReadOnlySpan<char> s, int start, int i, List<SqlToken> tokens, out SqlLexState state)
    {
        while (i < s.Length)
        {
            if (s[i] == '"')
            {
                if (Peek(s, i + 1) == '"')
                {
                    i += 2;
                    continue;
                }

                i++;
                tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, start, i - start));
                state = SqlLexState.Normal;
                return i;
            }

            i++;
        }

        if (i > start)
        {
            tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, start, i - start));
        }

        state = new SqlLexState(SqlLexMode.QuotedIdentifier);
        return i;
    }

    /// <summary><c>$$</c> or <c>$tag$</c> at <paramref name="i"/>, or null.</summary>
    private static string? DollarTag(ReadOnlySpan<char> s, int i)
    {
        var j = i + 1;
        if (j < s.Length && IsIdentifierStart(s[j]))
        {
            j++;
            while (j < s.Length && IsIdentifierPart(s[j]) && s[j] != '$')
            {
                j++;
            }
        }

        return j < s.Length && s[j] == '$' ? s[i..(j + 1)].ToString() : null;
    }

    private static int DollarBody(ReadOnlySpan<char> s, int start, int i, string tag, List<SqlToken> tokens, out SqlLexState state)
    {
        var close = s[i..].IndexOf(tag.AsSpan(), StringComparison.Ordinal);
        if (close >= 0)
        {
            var end = i + close + tag.Length;
            tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, start, end - start));
            state = SqlLexState.Normal;
            return end;
        }

        if (s.Length > start)
        {
            tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, start, s.Length - start));
        }

        state = new SqlLexState(SqlLexMode.DollarString, DollarTag: tag);
        return s.Length;
    }

    private static int Number(ReadOnlySpan<char> s, int i)
    {
        if (s[i] == '0')
        {
            var radix = Peek(s, i + 1) | 0x20;
            if (radix == 'x')
            {
                i += 2;
                while (i < s.Length && (char.IsAsciiHexDigit(s[i]) || s[i] == '_'))
                {
                    i++;
                }

                return i;
            }

            if (radix == 'o')
            {
                i += 2;
                while (i < s.Length && (s[i] is (>= '0' and <= '7') or '_'))
                {
                    i++;
                }

                return i;
            }

            if (radix == 'b')
            {
                i += 2;
                while (i < s.Length && (s[i] is '0' or '1' or '_'))
                {
                    i++;
                }

                return i;
            }
        }

        while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '_'))
        {
            i++;
        }

        if (i < s.Length && s[i] == '.' && Peek(s, i + 1) != '.')
        {
            i++;
            while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '_'))
            {
                i++;
            }
        }

        if (i < s.Length && (s[i] | 0x20) == 'e')
        {
            var j = i + 1;
            if (j < s.Length && s[j] is '+' or '-')
            {
                j++;
            }

            if (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                i = j;
                while (i < s.Length && char.IsAsciiDigit(s[i]))
                {
                    i++;
                }
            }
        }

        return i;
    }

    // PostgreSQL's scanner works on bytes: ident_start [A-Za-z\200-\377_], ident_cont adds [0-9$], and dollar-quote tags
    // use the same classes without $. Every non-ASCII character belongs to an identifier, whatever Unicode says about it,
    // so the client splits and classifies text exactly as the server does.

    /// <summary>A character that can start an identifier or a dollar-quote tag.</summary>
    public static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_' || c >= '\u0080';

    /// <summary>A character that can continue an identifier (dollar-quote tags exclude <c>$</c>).</summary>
    public static bool IsIdentifierPart(char c) => IsIdentifierStart(c) || char.IsAsciiDigit(c) || c == '$';

    /// <summary>PostgreSQL's whitespace: space, tab, line feed, carriage return, form feed and vertical tab.</summary>
    public static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

    private static bool IsOperatorChar(char c) => c is '+' or '-' or '*' or '/' or '<' or '>' or '=' or '~' or '!' or '@' or '#' or '%' or '^' or '&' or '|' or '`' or '?' or ':' or '[' or ']';
}
