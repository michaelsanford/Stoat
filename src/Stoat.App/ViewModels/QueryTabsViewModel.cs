using System.Collections.ObjectModel;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Connections;
using Stoat.Core.Schema;
using Stoat.Core.Sql;

namespace Stoat.App.ViewModels;

/// <summary>
/// One editor tab, bound to one connection: its document (with its own undo history), dirty, running and last-error
/// state, and the caret position for the status bar.
/// </summary>
public sealed partial class QueryTabViewModel : ObservableObject
{
    public QueryTabViewModel(string title, string sql, ConnectionProfile? connection, bool startsDirty = false)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(sql);
        Title = title;
        Connection = connection;
        Document = new TextDocument(sql);
        Document.UndoStack.ClearAll();
        if (!startsDirty)
        {
            Document.UndoStack.MarkAsOriginalFile();
        }

        Document.TextChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Sql));
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(ShowDirtyDot));
        };
        Document.UndoStack.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UndoStack.IsOriginalFile))
            {
                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(ShowDirtyDot));
                OnPropertyChanged(nameof(AutomationName));
            }
        };
    }

    /// <summary>Raised to insert text at the caret of this tab's editor (from the command palette).</summary>
    public event EventHandler<string>? InsertTextRequested;

    /// <summary>Raised to move keyboard focus into this tab's editor.</summary>
    public event EventHandler? FocusRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip), nameof(CloseName), nameof(AutomationName))]
    public partial string Title { get; set; }

    /// <summary>The connection the tab runs against; null for a tab opened with no connection.</summary>
    public ConnectionProfile? Connection { get; internal set; }

    /// <summary>The editor's document. Kept per tab so each tab has its own undo history.</summary>
    public TextDocument Document { get; }

    /// <summary>The SQL text.</summary>
    public string Sql
    {
        get => Document.Text;
        set => Document.Text = value;
    }

    /// <summary>Changed since it was opened or last saved.</summary>
    public bool IsDirty => !Document.UndoStack.IsOriginalFile;

    /// <summary>Where it was last saved.</summary>
    [ObservableProperty]
    public partial string? FilePath { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    public partial bool IsSelected { get; internal set; }

    /// <summary>A statement is running (set by execution).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDirtyDot), nameof(AutomationName))]
    public partial bool IsRunning { get; set; }

    /// <summary>The last run failed (set by execution).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDirtyDot), nameof(AutomationName))]
    public partial bool HasError { get; set; }

    /// <summary>The 1-based line the last failure points at, marked in the gutter; null when none.</summary>
    [ObservableProperty]
    public partial int? ErrorLine { get; set; }

    /// <summary>The note that session settings may not persist between runs was shown in this tab (once per tab).</summary>
    internal bool SessionSettingNoted { get; set; }

    /// <summary>Inline close confirmation is showing (Save, Discard, Cancel).</summary>
    [ObservableProperty]
    public partial bool IsConfirmingClose { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorText))]
    public partial int CaretLine { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorText))]
    public partial int CaretColumn { get; set; } = 1;

    /// <summary>The caret's offset in the document (set by the editor), for running the statement at the caret.</summary>
    public int CaretOffset { get; set; }

    /// <summary>The selection (set by the editor); a non-empty selection is what Run runs.</summary>
    public int SelectionStart { get; set; }

    public int SelectionLength { get; set; }

    /// <summary>The latest run: running, or its results until the next run.</summary>
    [ObservableProperty]
    public partial QueryRunViewModel? Run { get; set; }

    /// <summary>Raised to select a range in this tab's editor and focus it (go to an error).</summary>
    public event EventHandler<(int Start, int Length)>? SelectRequested;

    /// <summary>Selects <paramref name="length"/> characters at <paramref name="start"/> in the editor and focuses it.</summary>
    public void Select(int start, int length)
    {
        start = Math.Clamp(start, 0, Document.TextLength);
        length = Math.Clamp(length, 0, Document.TextLength - start);
        CaretOffset = start;
        SelectionStart = start;
        SelectionLength = length;
        SelectRequested?.Invoke(this, (start, length));
    }

    /// <summary>"Ln 3, Col 14".</summary>
    public string CursorText => $"Ln {CaretLine}, Col {CaretColumn}";

    /// <summary>The dirty dot shows unless the spinner is up. The error icon sits in the title, so both can show.</summary>
    public bool ShowDirtyDot => IsDirty && !IsRunning;

    /// <summary>"orders · orders-dev".</summary>
    public string ToolTip => Connection is { } c ? $"{Title} · {c.Name}" : Title;

    public string CloseName => $"Close {Title}";

    /// <summary>
    /// The tab as a screen reader hears it, state included: "orders on orders-prod, PROD, selected, unsaved changes".
    /// </summary>
    public string AutomationName =>
        Title
        + (Connection is { } c ? " on " + c.Name : string.Empty)
        + (Environment switch
        {
            EnvironmentKind.Prod => ", PROD",
            EnvironmentKind.Staging => ", staging",
            EnvironmentKind.Dev => ", dev",
            _ => string.Empty,
        })
        + (IsSelected ? ", selected" : string.Empty)
        + (IsDirty ? ", unsaved changes" : string.Empty) + (IsRunning ? ", running" : string.Empty)
        + (HasError ? ", last run failed" : string.Empty);

    public EnvironmentKind? Environment => Connection?.Environment;

    public bool IsProd => Connection?.Environment == EnvironmentKind.Prod;

    public bool IsStaging => Connection?.Environment == EnvironmentKind.Staging;

    public bool IsDev => Connection?.Environment == EnvironmentKind.Dev;

    public string ClosePrompt => $"Close {Title} with unsaved changes?";

    /// <summary>Replaces the tab's connection snapshot (for instance after editing the connection) and refreshes metadata.</summary>
    public void UpdateConnection(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Connection = connection;
        OnPropertyChanged(nameof(Connection));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(AutomationName));
        OnPropertyChanged(nameof(Environment));
        OnPropertyChanged(nameof(IsProd));
        OnPropertyChanged(nameof(IsStaging));
        OnPropertyChanged(nameof(IsDev));
    }

    /// <summary>Records a save: the text is the new baseline.</summary>
    public void MarkSaved(string? path)
    {
        Document.UndoStack.MarkAsOriginalFile();
        FilePath = path ?? FilePath;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(ShowDirtyDot));
        OnPropertyChanged(nameof(AutomationName));
    }

    public void InsertText(string text) => InsertTextRequested?.Invoke(this, text);

    /// <summary>Raised so the editor can format its selection; without an editor the whole text is formatted.</summary>
    public event EventHandler? FormatRequested;

    /// <summary>Formats the selection in the editor, or the whole text.</summary>
    public void Format()
    {
        if (FormatRequested is { } handler)
        {
            handler(this, EventArgs.Empty);
        }
        else
        {
            FormatRange(0, Document.TextLength);
        }
    }

    /// <summary>Formats <paramref name="length"/> characters from <paramref name="start"/> as one undoable edit; the whole text when the range is empty.</summary>
    public void FormatRange(int start, int length)
    {
        if (length <= 0)
        {
            start = 0;
            length = Document.TextLength;
        }

        var original = Document.GetText(start, length);
        var formatted = SqlFormatter.Format(original);
        if (start + length < Document.TextLength || start > 0)
        {
            // A selection inside the text keeps its surroundings' line breaks.
            formatted = formatted.TrimEnd('\n');
        }

        if (!string.Equals(original, formatted, StringComparison.Ordinal))
        {
            Document.Replace(start, length, formatted);
        }
    }

    public void RequestFocus() => FocusRequested?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// The editor's tabs. Opening a table from the explorer adds a tab with a bounded <c>SELECT</c>; Ctrl+T adds a blank
/// tab on the active connection. Closing a dirty tab asks inline: Save, Discard or Cancel.
/// </summary>
public sealed partial class QueryTabsViewModel : ObservableObject
{
    /// <summary>Rows fetched when a table is opened from the explorer.</summary>
    public const int OpenTableLimit = 100;

    private readonly ISqlFileSaver _saver;
    private int _untitled;

    public QueryTabsViewModel(ISqlFileSaver saver, CompletionViewModel completion)
    {
        ArgumentNullException.ThrowIfNull(saver);
        ArgumentNullException.ThrowIfNull(completion);
        _saver = saver;
        Completion = completion;
    }

    public ObservableCollection<QueryTabViewModel> Tabs { get; } = [];

    /// <summary>The completion popover, shared by every tab.</summary>
    public CompletionViewModel Completion { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTabs))]
    public partial QueryTabViewModel? Selected { get; set; }

    public bool HasTabs => Selected is not null;

    /// <summary>The tab waiting for Save, Discard or Cancel.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmingClose), nameof(CloseBarPrompt))]
    public partial QueryTabViewModel? Closing { get; private set; }

    public bool IsConfirmingClose => Closing is not null;

    /// <summary>The window is closing: each tab with unsaved changes is asked about in turn (see <see cref="BeginQuit"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloseBarPrompt))]
    public partial bool IsQuitting { get; private set; }

    /// <summary>The close bar's question, saying how many tabs are left when the window is closing.</summary>
    public string CloseBarPrompt => Closing is not { } tab ? string.Empty
        : IsQuitting && Tabs.Count(NeedsConfirmation) is var left and > 1
            ? $"{tab.ClosePrompt} {left} tabs have unsaved changes before Stoat closes."
            : tab.ClosePrompt;

    /// <summary>Every tab with unsaved changes was saved or discarded after <see cref="BeginQuit"/>: the window may close.</summary>
    public event EventHandler? QuitConfirmed;

    /// <summary>Raised when the close bar appears for a tab with unsaved changes: the window moves focus to Save.</summary>
    public event EventHandler? CloseConfirmationShown;

    /// <summary>Why the last save failed.</summary>
    [ObservableProperty]
    public partial string? SaveError { get; private set; }

    /// <summary><c>SELECT * FROM sales.orders LIMIT 100;</c>, quoting identifiers only where needed.</summary>
    public static string SelectSql(TableSummary table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return $"SELECT *\nFROM {SqlIdentifier.Quote(table.Schema)}.{SqlIdentifier.Quote(table.Name)}\nLIMIT {OpenTableLimit};\n";
    }

    /// <summary>Opens a new tab on <paramref name="table"/> and selects it.</summary>
    public QueryTabViewModel OpenTable(ConnectionProfile connection, TableSummary table)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(table);
        return Add(new QueryTabViewModel(table.Name, SelectSql(table), connection));
    }

    /// <summary>A blank tab on <paramref name="connection"/>: "Query 1", "Query 2", ….</summary>
    public QueryTabViewModel NewTab(ConnectionProfile? connection)
    {
        _untitled++;
        return Add(new QueryTabViewModel($"Query {_untitled}", string.Empty, connection));
    }

    [RelayCommand]
    public void Select(QueryTabViewModel? tab)
    {
        if (tab is not null && Tabs.Contains(tab))
        {
            Selected = tab;
        }
    }

    /// <summary>Ctrl+Tab and Ctrl+Shift+Tab, wrapping around.</summary>
    public void SelectNext(int delta)
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        var index = Selected is { } s ? Tabs.IndexOf(s) : -1;
        Selected = Tabs[(((index + delta) % Tabs.Count) + Tabs.Count) % Tabs.Count];
    }

    /// <summary>Closes a tab, or asks first when it has unsaved changes.</summary>
    [RelayCommand]
    public void Close(QueryTabViewModel? tab)
    {
        tab ??= Selected;
        if (tab is null || !Tabs.Contains(tab))
        {
            return;
        }

        if (NeedsConfirmation(tab))
        {
            if (Closing is { } other && !ReferenceEquals(other, tab))
            {
                other.IsConfirmingClose = false;
            }

            Selected = tab;
            tab.IsConfirmingClose = true;
            Closing = tab;
            CloseConfirmationShown?.Invoke(this, EventArgs.Empty);
            return;
        }

        Remove(tab);
    }

    /// <summary>Save, then close.</summary>
    [RelayCommand]
    public async Task SaveAndCloseAsync()
    {
        if (Closing is not { } tab)
        {
            return;
        }

        if (await SaveTabAsync(tab))
        {
            EndConfirm();
            Remove(tab);
            ContinueQuit();
        }
    }

    /// <summary>Close without saving.</summary>
    [RelayCommand]
    public void DiscardAndClose()
    {
        if (Closing is { } tab)
        {
            EndConfirm();
            Remove(tab);
            ContinueQuit();
        }
    }

    /// <summary>Keep the tab open (and, when the window is closing, keep the window open).</summary>
    [RelayCommand]
    public void CancelClose()
    {
        IsQuitting = false;
        EndConfirm();
    }

    /// <summary>
    /// The window is about to close. True when nothing is unsaved and it may close now; otherwise asks about the first
    /// tab with unsaved changes, then each next one, and raises <see cref="QuitConfirmed"/> once all are resolved.
    /// </summary>
    public bool BeginQuit()
    {
        if (!Tabs.Any(NeedsConfirmation))
        {
            return true;
        }

        IsQuitting = true;
        ContinueQuit();
        return false;
    }

    private static bool NeedsConfirmation(QueryTabViewModel tab) => tab.IsDirty && tab.Sql.Trim().Length > 0;

    private void ContinueQuit()
    {
        if (!IsQuitting)
        {
            return;
        }

        if (Tabs.FirstOrDefault(NeedsConfirmation) is { } next)
        {
            Close(next);
            OnPropertyChanged(nameof(CloseBarPrompt));
            return;
        }

        IsQuitting = false;
        QuitConfirmed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Ctrl+S: saves the selected tab, to its file or a new one.</summary>
    [RelayCommand]
    public Task<bool> SaveAsync() => Selected is { } tab ? SaveTabAsync(tab) : Task.FromResult(false);

    partial void OnSelectedChanged(QueryTabViewModel? oldValue, QueryTabViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        Completion.Close();
    }

    private QueryTabViewModel Add(QueryTabViewModel tab)
    {
        Tabs.Add(tab);
        Selected = tab;
        return tab;
    }

    private void Remove(QueryTabViewModel tab)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        Tabs.RemoveAt(index);
        if (ReferenceEquals(Selected, tab))
        {
            Selected = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
        }
    }

    private void EndConfirm()
    {
        if (Closing is { } tab)
        {
            tab.IsConfirmingClose = false;
        }

        Closing = null;
    }

    private async Task<bool> SaveTabAsync(QueryTabViewModel tab)
    {
        SaveError = null;
        try
        {
            var path = await _saver.SaveAsync(tab.Title, tab.FilePath, tab.Sql);
            if (path is null)
            {
                return false; // Cancelled in the file picker.
            }

            tab.MarkSaved(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError = "Could not save. " + Display.Failure(ex);
            return false;
        }
    }
}
