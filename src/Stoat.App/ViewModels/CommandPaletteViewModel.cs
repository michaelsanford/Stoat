using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.Core.Schema;

namespace Stoat.App.ViewModels;

/// <summary>Palette groups, in the fixed order they are listed.</summary>
public enum CommandGroup
{
    Query,
    Connection,
    View,
    Results,
    History,
}

/// <summary>A command the palette can run.</summary>
/// <param name="Group">Where it is listed.</param>
/// <param name="Title">What it is called, e.g. "Format SQL".</param>
/// <param name="Keys">Its shortcut as key caps, e.g. "Shift+Alt+F"; empty when none.</param>
/// <param name="Icon">Resource key of its icon, e.g. "IconFormat".</param>
/// <param name="Run">What it does.</param>
/// <param name="CanRun">Whether it applies now; commands that do not are left out.</param>
public sealed record PaletteCommand(CommandGroup Group, string Title, string Keys, string Icon, Action Run, Func<bool>? CanRun = null);

/// <summary>A table or column found with <c>@</c>.</summary>
public sealed record PaletteObject(TableSummary Table, ColumnInfo? Column);

/// <summary>One row of the palette: a group heading, a command or an object.</summary>
public abstract partial class PaletteRow : ObservableObject
{
    public virtual bool IsSelectable => true;

    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }
}

public sealed class PaletteHeaderRow(string text) : PaletteRow
{
    public string Text { get; } = text;

    public override bool IsSelectable => false;
}

/// <summary>A run of a title, bold when it matched the query.</summary>
public sealed record TitleSegment(string Text, bool IsMatch);

/// <summary>A command row, with the matched characters of its title marked.</summary>
public sealed class PaletteCommandRow(PaletteCommand command, IReadOnlyList<int> matched) : PaletteRow
{
    private IReadOnlyList<TitleSegment>? _segments;

    public PaletteCommand Command { get; } = command;

    public string Title => Command.Title;

    public string Keys => Command.Keys;

    public bool HasKeys => Command.Keys.Length > 0;

    /// <summary>Indexes of <see cref="Title"/> the fuzzy match used, for bolding.</summary>
    public IReadOnlyList<int> Matched { get; } = matched;

    public string AutomationName => HasKeys ? $"{Title}, {Keys}" : Title;

    /// <summary>The title split into matched and unmatched runs, for bolding.</summary>
    public IReadOnlyList<TitleSegment> Segments => _segments ??= BuildSegments();

    private List<TitleSegment> BuildSegments()
    {
        if (Title.Length == 0)
        {
            return [];
        }

        if (Matched.Count == 0)
        {
            return [new TitleSegment(Title, false)];
        }

        var segments = new List<TitleSegment>();
        var pos = 0;
        var mIdx = 0;
        while (pos < Title.Length)
        {
            while (mIdx < Matched.Count && Matched[mIdx] < pos)
            {
                mIdx++;
            }

            if (mIdx < Matched.Count && Matched[mIdx] == pos)
            {
                var end = pos + 1;
                mIdx++;
                while (mIdx < Matched.Count && Matched[mIdx] == end)
                {
                    end++;
                    mIdx++;
                }

                segments.Add(new TitleSegment(Title[pos..end], true));
                pos = end;
            }
            else
            {
                var nextMatch = mIdx < Matched.Count ? Matched[mIdx] : Title.Length;
                segments.Add(new TitleSegment(Title[pos..nextMatch], false));
                pos = nextMatch;
            }
        }

        return segments;
    }
}

/// <summary>A table or column row in <c>@</c> mode, with its type or row estimate on the right.</summary>
public sealed class PaletteObjectRow(PaletteObject target) : PaletteRow
{
    public PaletteObject Target { get; } = target;

    public bool IsColumn => Target.Column is not null;

    public string Title => Target.Column is { } c ? $"{Target.Table.Name}.{c.Name}" : Target.Table.Name;

    public string Detail => Target.Column is { } c
        ? TypeNames.Abbreviate(c.DataType)
        : Target.Table.RowEstimate is { } n ? "~" + n.ToString("N0", CultureInfo.GetCultureInfo("en-CA")) : Target.Table.Schema;

    public string Schema => Target.Table.Schema;

    public string AutomationName => (IsColumn ? "Column " : "Table ") + $"{Target.Table.Schema}.{Title}, {Detail}";
}

/// <summary>
/// The command palette (Ctrl+K / Cmd+K): fuzzy search over every command, grouped Query, Connection, View, Results,
/// History. <c>&gt;</c> filters commands only; <c>@</c> searches tables and columns of the active connection. Arrows
/// move, Enter runs, Esc clears the query and then closes.
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    private const int MaxObjects = 60;
    private IReadOnlyList<PaletteCommand> _commands = [];
    private Func<IEnumerable<PaletteObject>> _objects = () => [];
    private Action<PaletteObject>? _openObject;

    public ObservableCollection<PaletteRow> Rows { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial PaletteRow? Highlighted { get; private set; }

    /// <summary>
    /// The highlighted row and its place, e.g. "Table sales.orders, ~62,410, 3 of 12", for a polite live region. Set
    /// when the arrows move the highlight; cleared when the list is rebuilt or the palette closes.
    /// </summary>
    [ObservableProperty]
    public partial string HighlightAnnouncement { get; private set; } = string.Empty;

    /// <summary>In <c>@</c> mode, searching objects.</summary>
    public bool IsObjectMode => Query.StartsWith('@');

    public static string Placeholder => "Type a command, or @ to jump to a table or column";

    /// <summary>Nothing matched.</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    [ObservableProperty]
    public partial string EmptyText { get; private set; } = string.Empty;

    /// <summary>Sets the commands, the source of <c>@</c> objects and what choosing an object does.</summary>
    public void Configure(IReadOnlyList<PaletteCommand> commands, Func<IEnumerable<PaletteObject>> objects, Action<PaletteObject> openObject)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(openObject);
        _commands = commands;
        _objects = objects;
        _openObject = openObject;
    }

    /// <summary>Raised when the palette opens, so the host can load the catalogue for <c>@</c>.</summary>
    public event EventHandler? Opened;

    public void Open(string query = "")
    {
        Query = query;
        IsOpen = true;
        Rebuild();
        Opened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Esc: clears the query first, then closes.</summary>
    public void Escape()
    {
        if (Query.Length > 0)
        {
            Query = string.Empty;
        }
        else
        {
            Close();
        }
    }

    [RelayCommand]
    public void Close()
    {
        IsOpen = false;
        Query = string.Empty;
        Rows.Clear();
        Highlighted = null;
        HighlightAnnouncement = string.Empty;
    }

    public void Move(int delta)
    {
        var selectable = Rows.Where(r => r.IsSelectable).ToList();
        if (selectable.Count == 0)
        {
            return;
        }

        var index = Math.Clamp((Highlighted is { } h ? selectable.IndexOf(h) : -1) + delta, 0, selectable.Count - 1);
        var row = selectable[index];
        Highlight(row);
        var name = row switch
        {
            PaletteCommandRow c => c.AutomationName,
            PaletteObjectRow o => o.AutomationName,
            _ => string.Empty,
        };
        HighlightAnnouncement = Display.Position(name, index, selectable.Count);
    }

    /// <summary>Enter, or a click: runs the command or opens the object, and closes.</summary>
    public void Activate(PaletteRow? row = null)
    {
        row ??= Highlighted;
        switch (row)
        {
            case PaletteCommandRow c:
                Close();
                c.Command.Run();
                break;
            case PaletteObjectRow o:
                Close();
                _openObject?.Invoke(o.Target);
                break;
            default:
                break;
        }
    }

    /// <summary>The catalogue changed while open in <c>@</c> mode.</summary>
    public void Refresh()
    {
        if (IsOpen)
        {
            Rebuild();
        }
    }

    /// <summary>
    /// Subsequence match: every query character in order, case-insensitive. Scores reward a prefix, word starts and
    /// consecutive runs; null when it does not match.
    /// </summary>
    public static (int Score, IReadOnlyList<int> Matched)? Fuzzy(string text, string query)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length == 0)
        {
            return (0, []);
        }

        var score = FuzzyScore(text.AsSpan(), query.AsSpan(), buildMatched: true, out var matched);
        return score is { } value ? (value, matched!) : null;
    }

    private static int? FuzzyScore(ReadOnlySpan<char> text, ReadOnlySpan<char> query, bool buildMatched, out List<int>? matched)
    {
        matched = buildMatched ? new List<int>(query.Length) : null;
        if (query.IsEmpty)
        {
            return 0;
        }

        var score = 0;
        var t = 0;
        var lastMatch = -2;
        foreach (var qc in query)
        {
            if (char.IsWhiteSpace(qc))
            {
                continue;
            }

            var target = char.ToLowerInvariant(qc);
            var found = -1;
            for (; t < text.Length; t++)
            {
                if (char.ToLowerInvariant(text[t]) == target)
                {
                    found = t;
                    break;
                }
            }

            if (found < 0)
            {
                matched = null;
                return null;
            }

            var wordStart = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
            var consecutive = found == lastMatch + 1;
            score += 1 + (wordStart ? 8 : 0) + (consecutive ? 4 : 0) + (found == 0 ? 6 : 0);
            matched?.Add(found);
            lastMatch = found;
            t = found + 1;
        }

        return score - (text.Length / 8);
    }

    partial void OnQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsObjectMode));
        if (IsOpen)
        {
            Rebuild();
        }
    }

    private void Highlight(PaletteRow? row)
    {
        if (Highlighted is { } old)
        {
            old.IsHighlighted = false;
        }

        Highlighted = row;
        if (row is not null)
        {
            row.IsHighlighted = true;
        }
    }

    private void Rebuild()
    {
        HighlightAnnouncement = string.Empty;
        Rows.Clear();
        if (IsObjectMode)
        {
            BuildObjects(Query[1..].Trim());
        }
        else
        {
            BuildCommands(Query.StartsWith('>') ? Query[1..].Trim() : Query.Trim());
        }

        IsEmpty = !Rows.Any(r => r.IsSelectable);
        EmptyText = IsObjectMode ? $"No tables or columns match \"{Query[1..].Trim()}\"" : $"No commands match \"{Query.TrimStart('>').Trim()}\"";
        Highlight(Rows.FirstOrDefault(r => r.IsSelectable));
    }

    private void BuildCommands(string query)
    {
        var matches = _commands
            .Where(c => c.CanRun?.Invoke() ?? true)
            .Select(c => (Command: c, Match: Fuzzy(c.Title, query)))
            .Where(m => m.Match is not null)
            .ToList();

        // Searching ranks by score across groups; browsing keeps the fixed group order.
        if (query.Length > 0)
        {
            foreach (var m in matches.OrderByDescending(m => m.Match!.Value.Score).ThenBy(m => m.Command.Group))
            {
                Rows.Add(new PaletteCommandRow(m.Command, m.Match!.Value.Matched));
            }

            return;
        }

        foreach (var group in matches.GroupBy(m => m.Command.Group).OrderBy(g => g.Key))
        {
            Rows.Add(new PaletteHeaderRow(group.Key.ToString()));
            foreach (var m in group)
            {
                Rows.Add(new PaletteCommandRow(m.Command, []));
            }
        }
    }

    private void BuildObjects(string query)
    {
        var matches = _objects()
            .Select(o => (Object: o, Score: ScoreObject(o, query.AsSpan())))
            .Where(static m => m.Score.HasValue)
            .Select(static m => (m.Object, Score: m.Score!.Value))
            .ToList();

        matches.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0)
            {
                return cmp;
            }

            return (a.Object.Column is null ? 0 : 1).CompareTo(b.Object.Column is null ? 0 : 1);
        });

        var count = Math.Min(MaxObjects, matches.Count);
        for (var i = 0; i < count; i++)
        {
            Rows.Add(new PaletteObjectRow(matches[i].Object));
        }
    }

    private static int? ScoreObject(PaletteObject o, ReadOnlySpan<char> query)
    {
        if (o.Column is not { } c)
        {
            return FuzzyScore(o.Table.Name.AsSpan(), query, buildMatched: false, out _);
        }

        var total = o.Table.Name.Length + 1 + c.Name.Length;
        if (total <= 128)
        {
            Span<char> buffer = stackalloc char[total];
            o.Table.Name.AsSpan().CopyTo(buffer);
            buffer[o.Table.Name.Length] = '.';
            c.Name.AsSpan().CopyTo(buffer[(o.Table.Name.Length + 1)..]);
            return FuzzyScore(buffer, query, buildMatched: false, out _);
        }

        return FuzzyScore($"{o.Table.Name}.{c.Name}".AsSpan(), query, buildMatched: false, out _);
    }
}
