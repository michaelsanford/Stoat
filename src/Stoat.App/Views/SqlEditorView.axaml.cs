using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using Stoat.App.Editor;
using Stoat.App.ViewModels;
using Stoat.Core.Sql;

namespace Stoat.App.Views;

/// <summary>
/// The SQL editor for the selected tab: token-coloured text, a gutter with the caret and error lines, and the
/// completion popover at the caret. Each tab owns its document, so switching tabs swaps documents and keeps undo
/// history per tab. Keys: Ctrl+Space completes; while the popover is open, arrows move, Enter or Tab inserts and Esc
/// closes; otherwise Tab indents two spaces.
/// </summary>
public partial class SqlEditorView : UserControl
{
    private static readonly IReadOnlySet<string> EmptyRelations = new HashSet<string>(StringComparer.Ordinal);
    private readonly TextDocument _blank = new();
    private readonly SqlColorizer _colorizer = new();
    private readonly SqlGutter _gutter;
    private readonly ConditionalWeakTable<QueryTabViewModel, StrongBox<Vector>> _scroll = [];
    private QueryTabsViewModel? _tabs;
    private QueryTabViewModel? _tab;
    private bool _updatePosted;
    private bool _viewEventsWired;

    public SqlEditorView()
    {
        InitializeComponent();
        var area = Editor.TextArea;
        // The text area takes focus, not the editor around it, so it carries the spoken name. Tab indents here:
        // F6 is the way out to the next pane.
        AutomationProperties.SetName(area, "SQL editor");
        AutomationProperties.SetHelpText(area, "Tab indents. F6 moves to the next pane, Shift+F6 to the previous one");
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.IndentationSize = 2;
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.HighlightCurrentLine = false;
        Editor.Document = _blank;
        area.TextView.LineTransformers.Add(_colorizer);
        area.TextView.Margin = new Thickness(12, 8, 12, 0);

        _gutter = new SqlGutter(area.Caret);
        area.LeftMargins.Insert(0, _gutter);

        area.AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        CompletionList.AddHandler(PointerPressedEvent, OnCompletionPressed, RoutingStrategies.Tunnel);
        WireViewEvents(true);
    }

    /// <summary>The editor control, for tests.</summary>
    public AvaloniaEdit.TextEditor TextEditor => Editor;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        WireViewEvents(true);
        _colorizer.Attach(_tab?.Document ?? _blank);
        ApplyTheme();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        WireViewEvents(false);
        _colorizer.Attach(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void WireViewEvents(bool wire)
    {
        if (wire == _viewEventsWired)
        {
            return;
        }

        var area = Editor.TextArea;
        if (wire)
        {
            area.TextEntered += OnTextEntered;
            area.Caret.PositionChanged += OnCaretChanged;
            area.SelectionChanged += OnSelectionChanged;
            area.TextView.ScrollOffsetChanged += OnScrollOffsetChanged;
            area.LostFocus += OnAreaLostFocus;
            CompletionPopup.SizeChanged += OnCompletionPopupSizeChanged;
            ActualThemeVariantChanged += OnThemeVariantChanged;
            Editor.PropertyChanged += OnEditorPropertyChanged;
        }
        else
        {
            area.TextEntered -= OnTextEntered;
            area.Caret.PositionChanged -= OnCaretChanged;
            area.SelectionChanged -= OnSelectionChanged;
            area.TextView.ScrollOffsetChanged -= OnScrollOffsetChanged;
            area.LostFocus -= OnAreaLostFocus;
            CompletionPopup.SizeChanged -= OnCompletionPopupSizeChanged;
            ActualThemeVariantChanged -= OnThemeVariantChanged;
            Editor.PropertyChanged -= OnEditorPropertyChanged;
        }

        _viewEventsWired = wire;
    }

    private void OnScrollOffsetChanged(object? sender, EventArgs e) => PlacePopup();

    private void OnAreaLostFocus(object? sender, RoutedEventArgs e) => _tabs?.Completion.Close();

    private void OnCompletionPopupSizeChanged(object? sender, SizeChangedEventArgs e) => PlacePopup();

    private void OnThemeVariantChanged(object? sender, EventArgs e) => ApplyTheme();

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // The code font setting changes the editor's font live; the line numbers follow it.
        if (e.Property.Name is nameof(AvaloniaEdit.TextEditor.FontFamily) or nameof(AvaloniaEdit.TextEditor.FontSize))
        {
            _gutter.FontFamily = Editor.FontFamily;
            _gutter.FontSize = Editor.FontSize;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_tabs is not null)
        {
            _tabs.PropertyChanged -= OnTabsChanged;
            _tabs.Completion.PropertyChanged -= OnCompletionChanged;
            _tabs.Completion.CatalogueChanged -= OnCatalogueChanged;
        }

        _tabs = DataContext as QueryTabsViewModel;
        if (_tabs is not null)
        {
            _tabs.PropertyChanged += OnTabsChanged;
            _tabs.Completion.PropertyChanged += OnCompletionChanged;
            _tabs.Completion.CatalogueChanged += OnCatalogueChanged;
        }

        Bind(_tabs?.Selected);
    }

    private void OnTabsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueryTabsViewModel.Selected))
        {
            Bind(_tabs?.Selected);
        }
    }

    /// <summary>Shows <paramref name="tab"/>'s document, restoring its caret.</summary>
    private void Bind(QueryTabViewModel? tab)
    {
        if (ReferenceEquals(tab, _tab))
        {
            return;
        }

        if (_tab is not null)
        {
            _scroll.AddOrUpdate(_tab, new StrongBox<Vector>(new Vector(Editor.HorizontalOffset, Editor.VerticalOffset)));
            _tab.PropertyChanged -= OnTabChanged;
            _tab.InsertTextRequested -= OnInsertText;
            _tab.FocusRequested -= OnFocusRequested;
            _tab.FormatRequested -= OnFormatRequested;
            _tab.SelectRequested -= OnSelectRequested;
        }

        _tab = tab;
        var document = tab?.Document ?? _blank;
        _colorizer.Attach(document);
        _colorizer.KnownRelations = _tabs?.Completion.RelationNames(tab?.Connection) ?? EmptyRelations;
        Editor.Document = document;
        Editor.IsReadOnly = tab is null;
        _gutter.ErrorLine = tab?.ErrorLine;
        if (tab is null)
        {
            return;
        }

        tab.PropertyChanged += OnTabChanged;
        tab.InsertTextRequested += OnInsertText;
        tab.FocusRequested += OnFocusRequested;
        tab.FormatRequested += OnFormatRequested;
        tab.SelectRequested += OnSelectRequested;

        var line = Math.Clamp(tab.CaretLine, 1, document.LineCount);
        var column = Math.Clamp(tab.CaretColumn, 1, document.GetLineByNumber(line).Length + 1);
        Editor.TextArea.Caret.Position = new AvaloniaEdit.TextViewPosition(line, column);

        // A tab opens at the top; one shown before comes back where it was left, once its document is laid out.
        var saved = _scroll.TryGetValue(tab, out var box) ? box.Value : default;
        Editor.ScrollToHorizontalOffset(saved.X);
        Editor.ScrollToVerticalOffset(saved.Y);
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_tab, tab))
            {
                Editor.ScrollToHorizontalOffset(saved.X);
                Editor.ScrollToVerticalOffset(saved.Y);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueryTabViewModel.ErrorLine))
        {
            _gutter.ErrorLine = _tab?.ErrorLine;
        }
    }

    private void OnCatalogueChanged(object? sender, EventArgs e)
    {
        _colorizer.KnownRelations = _tabs?.Completion.RelationNames(_tab?.Connection) ?? new HashSet<string>();
        Editor.TextArea.TextView.Redraw();
    }

    private void OnInsertText(object? sender, string text)
    {
        Editor.TextArea.Selection.ReplaceSelectionWithText(text);
    }

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        if (_tab is not null)
        {
            _tab.SelectionStart = Editor.SelectionStart;
            _tab.SelectionLength = Editor.SelectionLength;
        }
    }

    private void OnSelectRequested(object? sender, (int Start, int Length) range)
    {
        var start = Math.Clamp(range.Start, 0, Editor.Document.TextLength);
        var length = Math.Clamp(range.Length, 0, Editor.Document.TextLength - start);
        Editor.Select(start, length);
        Editor.CaretOffset = start + length;
        Editor.TextArea.Caret.BringCaretToView();
        Dispatcher.UIThread.Post(() => Editor.TextArea.Focus(), DispatcherPriority.Input);
    }

    private void OnFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => Editor.TextArea.Focus(), DispatcherPriority.Input);

    private void OnFormatRequested(object? sender, EventArgs e) =>
        _tab?.FormatRange(Editor.SelectionStart, Editor.SelectionLength);

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_tabs is not { } tabs || _tab is null)
        {
            return;
        }

        var completion = tabs.Completion;
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
        {
            completion.Request(_tab.Connection, Editor.Document.Text, Editor.CaretOffset, explicitRequest: true);
            e.Handled = true;
            return;
        }

        if (!completion.IsOpen || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                completion.Move(1);
                break;
            case Key.Up:
                completion.Move(-1);
                break;
            case Key.PageDown:
                completion.Move(9);
                break;
            case Key.PageUp:
                completion.Move(-9);
                break;
            case Key.Enter or Key.Tab:
                if (completion.Accept() is { } edit)
                {
                    Apply(edit);
                }
                else
                {
                    // Nothing selected (introspecting or no match): let the key do its usual work.
                    completion.Close();
                    return;
                }

                break;
            case Key.Escape:
                completion.Close();
                break;
            default:
                return;
        }

        e.Handled = true;
        ScrollSelectedIntoView();
    }

    private void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (_tabs is not { } tabs || _tab is null || tabs.Completion.IsOpen || e.Text is not { Length: > 0 } text)
        {
            return;
        }

        var c = text[^1];
        if (SqlTokenizer.IsIdentifierStart(c) || c == '.')
        {
            tabs.Completion.Request(_tab.Connection, Editor.Document.Text, Editor.CaretOffset, explicitRequest: false);
        }
    }

    private void OnCaretChanged(object? sender, EventArgs e)
    {
        if (_tab is not null)
        {
            var caret = Editor.TextArea.Caret;
            _tab.CaretLine = caret.Line;
            _tab.CaretColumn = caret.Column;
            _tab.CaretOffset = caret.Offset;
        }

        // Typing and moving both land here: refresh an open popover once the edit has settled.
        if (_tabs?.Completion.IsOpen == true && !_updatePosted)
        {
            _updatePosted = true;
            Dispatcher.UIThread.Post(() =>
            {
                _updatePosted = false;
                _tabs?.Completion.Update(Editor.Document.Text, Editor.CaretOffset);
            }, DispatcherPriority.Input);
        }

        PlacePopup();
    }

    private void OnCompletionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CompletionViewModel.IsOpen) or nameof(CompletionViewModel.Selected))
        {
            PlacePopup();
        }
    }

    private void OnCompletionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is StyledElement { DataContext: CompletionRow row } && _tabs?.Completion.Accept(row) is { } edit)
        {
            Apply(edit);
            e.Handled = true;
        }
    }

    private void Apply(CompletionEdit edit)
    {
        var document = Editor.Document;
        var start = Math.Clamp(edit.Start, 0, document.TextLength);
        var length = Math.Clamp(edit.Length, 0, document.TextLength - start);
        document.Replace(start, length, edit.Text);
        Editor.CaretOffset = start + edit.Text.Length;
    }

    private void ScrollSelectedIntoView()
    {
        if (_tabs?.Completion.Selected is { } row && CompletionList.ContainerFromItem(row) is { } container)
        {
            container.BringIntoView();
        }
    }

    /// <summary>Under the caret, or above it when there is no room below.</summary>
    private void PlacePopup()
    {
        if (_tabs?.Completion.IsOpen != true)
        {
            return;
        }

        var view = Editor.TextArea.TextView;
        var caret = Editor.TextArea.Caret.CalculateCaretRectangle();
        var local = caret.Translate(-view.ScrollOffset);
        if (view.TranslatePoint(local.TopLeft, Overlay) is not { } top)
        {
            return;
        }

        var height = CompletionPopup.Bounds.Height;
        var width = CompletionPopup.Bounds.Width > 0 ? CompletionPopup.Bounds.Width : CompletionPopup.Width;
        var below = top.Y + local.Height + 2;
        var y = below + height > Overlay.Bounds.Height && top.Y - height - 2 >= 0 ? top.Y - height - 2 : below;
        var x = Math.Max(0, Math.Min(top.X - 24, Overlay.Bounds.Width - width - 4));
        Canvas.SetLeft(CompletionPopup, x);
        Canvas.SetTop(CompletionPopup, y);
    }

    /// <summary>Takes the syntax colours and gutter brushes from the current theme.</summary>
    private void ApplyTheme()
    {
        IBrush? Find(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

        _colorizer.Syntax = new SyntaxBrushes(
            Find("SyntaxKeywordBrush"),
            Find("SyntaxStringBrush"),
            Find("SyntaxNumberBrush"),
            Find("SyntaxCommentBrush"),
            Find("SyntaxFunctionBrush"),
            Find("SyntaxTypeBrush"),
            Find("SyntaxIdentifierBrush"),
            Find("SyntaxOperatorBrush"));
        _gutter.Foreground = Find("TextMutedBrush");
        _gutter.CurrentForeground = Find("TextEmphasisBrush");
        _gutter.ErrorForeground = Find("StatusErrorBrush");
        _gutter.EdgeBrush = Find("BorderSubtleBrush");
        _gutter.FontFamily = Editor.FontFamily;
        _gutter.FontSize = Editor.FontSize;
        Editor.TextArea.SelectionBrush = Find("SurfaceSelectionBrush");
        Editor.TextArea.SelectionForeground = null;
        Editor.TextArea.SelectionBorder = null;
        Editor.TextArea.Caret.CaretBrush = Find("TextEmphasisBrush");
        Editor.TextArea.TextView.Redraw();
    }
}
