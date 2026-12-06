using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Stoat.Core.Sql;

namespace Stoat.App.Editor;

/// <summary>The theme brushes the highlighter paints with; rebuilt when the theme changes.</summary>
public sealed record SyntaxBrushes(
    IBrush? Keyword,
    IBrush? StringLiteral,
    IBrush? Number,
    IBrush? Comment,
    IBrush? Function,
    IBrush? Type,
    IBrush? Identifier,
    IBrush? Operator);

/// <summary>
/// Colours SQL with the design tokens: keywords, strings, numbers, comments, functions (only when followed by a
/// parenthesis), built-in types, known schemas and tables, and operators. Columns and other identifiers keep the
/// editor's <c>text-primary</c>. Lines are tokenized one at a time, resuming the state (open comment, string or
/// dollar body) the previous line ended in; states are cached and dropped from the first changed line.
/// </summary>
public sealed class SqlColorizer : DocumentColorizingTransformer
{
    private readonly List<SqlLexState> _lineStarts = [SqlLexState.Normal];
    private readonly List<SqlToken> _tokens = [];
    private readonly List<SqlToken> _scratch = [];
    private TextDocument? _document;
    private int _recheckLine;
    private SqlLexState? _oldNextStart;

    public SyntaxBrushes Syntax { get; set; } = new(null, null, null, null, null, null, null, null);

    /// <summary>Schema and table names of the tab's connection, coloured as identifiers.</summary>
    public IReadOnlySet<string> KnownRelations { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Follows <paramref name="document"/>, dropping cached line states from each edit onward.</summary>
    public void Attach(TextDocument? document)
    {
        if (_document is not null)
        {
            _document.Changing -= OnChanging;
        }

        _document = document;
        _lineStarts.RemoveRange(1, _lineStarts.Count - 1);
        _recheckLine = 0;
        _oldNextStart = null;
        if (document is not null)
        {
            document.Changing += OnChanging;
        }
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var document = CurrentContext.Document;
        var view = CurrentContext.TextView;
        var start = StateAt(document, line.LineNumber);
        var text = document.GetText(line.Offset, line.Length);
        _tokens.Clear();
        var end = SqlTokenizer.TokenizeLine(text.AsSpan(), start, _tokens);
        if (_lineStarts.Count == line.LineNumber)
        {
            _lineStarts.Add(end);
        }
        else if (line.LineNumber < _lineStarts.Count)
        {
            _lineStarts[line.LineNumber] = end;
        }

        for (var i = 0; i < _tokens.Count; i++)
        {
            var token = _tokens[i];
            var brush = BrushFor(text, token, i);
            if (brush is not null && token.Length > 0)
            {
                ChangeLinePart(line.Offset + token.Start, line.Offset + token.End, e => e.TextRunProperties.SetForegroundBrush(brush));
            }
        }

        if (_recheckLine == line.LineNumber)
        {
            var previousNext = _oldNextStart;
            _recheckLine = 0;
            _oldNextStart = null;
            if (previousNext is { } prev && end != prev && line.NextLine is { } next)
            {
                var redrawFrom = next.Offset;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_document, document) && redrawFrom <= document.TextLength)
                    {
                        view.Redraw(redrawFrom, document.TextLength - redrawFrom);
                    }
                }, DispatcherPriority.Normal);
            }
        }
    }

    private IBrush? BrushFor(string text, SqlToken token, int index) => token.Kind switch
    {
        SqlTokenKind.Keyword => Syntax.Keyword,
        SqlTokenKind.StringLiteral => Syntax.StringLiteral,
        SqlTokenKind.Number or SqlTokenKind.Parameter => Syntax.Number,
        SqlTokenKind.LineComment or SqlTokenKind.BlockComment => Syntax.Comment,
        SqlTokenKind.Operator => Syntax.Operator,
        SqlTokenKind.Identifier when NextIsOpenParen(index) => Syntax.Function,
        SqlTokenKind.Identifier when SqlKeywords.IsType(text.AsSpan(token.Start, token.Length)) => Syntax.Type,
        SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier when KnownRelations.Contains(Unquote(token.Text(text))) => Syntax.Identifier,
        _ => null,
    };

    private bool NextIsOpenParen(int index)
    {
        for (var j = index + 1; j < _tokens.Count; j++)
        {
            if (_tokens[j].Kind != SqlTokenKind.Whitespace)
            {
                return _tokens[j].Kind == SqlTokenKind.OpenParen;
            }
        }

        return false;
    }

    private static string Unquote(string name) =>
        name.Length >= 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : name;

    /// <summary>The lexer state line <paramref name="lineNumber"/> starts in, computing earlier lines as needed.</summary>
    private SqlLexState StateAt(TextDocument document, int lineNumber)
    {
        while (_lineStarts.Count < lineNumber)
        {
            var previous = document.GetLineByNumber(_lineStarts.Count);
            _scratch.Clear();
            _lineStarts.Add(SqlTokenizer.TokenizeLine(document.GetText(previous.Offset, previous.Length).AsSpan(), _lineStarts[^1], _scratch));
        }

        return _lineStarts[lineNumber - 1];
    }

    private void OnChanging(object? sender, DocumentChangeEventArgs e)
    {
        if (_document is null)
        {
            return;
        }

        // States of lines up to and including the changed one stay valid only for lines before it.
        var line = _document.GetLineByOffset(Math.Min(e.Offset, _document.TextLength)).LineNumber;
        if (_lineStarts.Count > line)
        {
            if (_recheckLine == 0 || line <= _recheckLine)
            {
                _recheckLine = line;
                _oldNextStart = _lineStarts[line];
            }

            _lineStarts.RemoveRange(line, _lineStarts.Count - line);
        }
    }
}
