using System.Globalization;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.ViewModels;
using Stoat.Core.Execution;

namespace Stoat.App.Controls;

/// <summary>
/// The results grid: draws the current page of a <see cref="ResultSetViewModel"/> itself, culling rows outside the
/// viewport, with a sticky header (name and muted type, sort arrow) and a sticky row-number column. Cells are typed:
/// a muted NULL pill, booleans in the number colour, timestamps with a muted offset, a one-line JSON preview that opens
/// an inspector row under its row, and right-aligned tabular numbers. Click selects a cell, arrows move within the page,
/// Space or Enter inspects JSON, Ctrl+C copies the cell. Place it in a <see cref="ScrollViewer"/>.
/// Keyboard focus draws the 2px border-focus ring around the visible viewport (the stock focus adorner would wrap the
/// whole scrolled extent), and <see cref="ResultsGridAutomationPeer"/> speaks the result and the selected cell.
/// </summary>
public sealed class ResultsGrid : Control
{
    public static readonly StyledProperty<ResultSetViewModel?> ResultSetProperty =
        AvaloniaProperty.Register<ResultsGrid, ResultSetViewModel?>(nameof(ResultSet));

    private const double CellPadding = 8;
    private const double MinColumnWidth = 48;
    private const double MaxColumnWidth = 280;
    private const double RowNumberMinWidth = 44;
    private const double InspectorPadding = 8;
    private const int SampleRows = 200;

    private static readonly CultureInfo Canada = CultureInfo.GetCultureInfo("en-CA");

    private readonly List<double> _widths = [];
    private double _rowNumberWidth = RowNumberMinWidth;
    private double _totalWidth;
    private ScrollViewer? _scroller;
    private ResultSetViewModel? _bound;
    private bool _subscribed;
    private Typeface _mono;
    private Typeface _monoItalic;
    private Typeface _sans;
    private Typeface _sansBold;
    private double _fontSize = 12;
    private double _rowHeight = 24;
    private double _radiusSm;
    private double _charWidth = 7;

    // Shaped text per drawn cell (row array by reference, column), so scrolling and selection redraws do not format
    // and shape every visible value again. Cleared when fonts, theme, widths or the result set change; bounded.
    private const int MaxCachedCells = 4096;
    private readonly Dictionary<(object?[] Row, int Column), CachedCell> _cells = [];
    private ResultSetViewModel? _cellsFor;
    private bool _resourcesChangePending;
    private IBrush? _surfaceCanvas;
    private IBrush? _surfacePanel;
    private IBrush? _surfaceSelection;
    private IBrush? _borderSubtle;
    private IBrush? _borderFocus;
    private IBrush? _textPrimary;
    private IBrush? _textMuted;
    private IBrush? _syntaxNumber;
    private IBrush? _syntaxString;
    private Pen? _borderSubtlePen;
    private Pen? _borderFocusPen;
    private Pen? _focusRingPen;
    private bool _metricsResolved;
    private ResultsGridAutomationPeer? _peer;

    static ResultsGrid()
    {
        FocusableProperty.OverrideDefaultValue<ResultsGrid>(true);
        ClipToBoundsProperty.OverrideDefaultValue<ResultsGrid>(true);

        // The spoken name follows the selected cell; a polite live setting makes Windows speak each change.
        Avalonia.Automation.AutomationProperties.LiveSettingProperty.OverrideDefaultValue<ResultsGrid>(Avalonia.Automation.AutomationLiveSetting.Polite);
    }

    public ResultsGrid()
    {
        ResolveMetrics();
    }

    public ResultSetViewModel? ResultSet { get => GetValue(ResultSetProperty); set => SetValue(ResultSetProperty, value); }

    /// <summary>The token row height, taller when the code font setting makes the text too big for it.</summary>
    private double RowHeight => _rowHeight;

    private double HeaderHeight => RowHeight;

    /// <summary>Width of a column after layout, for tests.</summary>
    internal IReadOnlyList<double> ColumnWidths => _widths;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ResultSetProperty)
        {
            SetSubscribed(false);
            _bound = ResultSet;
            SetSubscribed(true);
            _widths.Clear();
            InvalidateMeasure();
            InvalidateVisual();
            _peer?.Refresh();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_scroller is not null)
        {
            _scroller.ScrollChanged -= OnScrollChanged;
        }

        _scroller = this.FindAncestorOfType<ScrollViewer>();
        if (_scroller is not null)
        {
            _scroller.ScrollChanged += OnScrollChanged;
        }

        SetSubscribed(true);
        ActualThemeVariantChanged += OnThemeChanged;
        ResourcesChanged += OnResourcesChanged;
        ResolveMetrics();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_scroller is not null)
        {
            _scroller.ScrollChanged -= OnScrollChanged;
            _scroller = null;
        }

        SetSubscribed(false);
        ActualThemeVariantChanged -= OnThemeChanged;
        ResourcesChanged -= OnResourcesChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void SetSubscribed(bool subscribe)
    {
        if (_bound is null || subscribe == _subscribed)
        {
            return;
        }

        if (subscribe)
        {
            _bound.Changed += OnResultChanged;
        }
        else
        {
            _bound.Changed -= OnResultChanged;
        }

        _subscribed = subscribe;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (ResultSet is not { } set)
        {
            return default;
        }

        if (!_metricsResolved)
        {
            ResolveMetrics();
        }

        if (_widths.Count != set.Columns.Count)
        {
            MeasureColumns(set);
        }

        var height = HeaderHeight + (set.PageRowCount * RowHeight) + InspectorHeight(set);
        return new Size(_totalWidth, height);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ResultSet is not { } set)
        {
            return;
        }

        if (!_metricsResolved)
        {
            ResolveMetrics();
        }

        var row = RowHeight;
        var offset = _scroller?.Offset ?? default;
        var viewport = _scroller is { } s && s.Viewport.Width > 0 ? s.Viewport : Bounds.Size;
        var visible = new Rect(offset.X, offset.Y, viewport.Width, viewport.Height);
        var panel = _surfacePanel;
        var line = _borderSubtle;

        if (_surfaceCanvas is not null)
        {
            context.FillRectangle(_surfaceCanvas, visible);
        }

        // Body rows on this page, culled to the viewport.
        var y = HeaderHeight;
        var start = set.PageStart;
        var count = set.PageRowCount;
        var insp = set.InspectedRow;
        for (var i = 0; i < count; i++)
        {
            var index = start + i;
            var extra = index == insp ? InspectorHeight(set) : 0;
            if (y + row + extra < visible.Top + HeaderHeight)
            {
                y += row + extra;
                continue;
            }

            if (y > visible.Bottom)
            {
                break;
            }

            DrawRow(context, set, index, y, visible, line);
            y += row;
            if (extra > 0)
            {
                DrawInspector(context, set, y, extra, visible, panel, line);
                y += extra;
            }
        }

        // Sticky row numbers, then the sticky header over everything.
        var left = visible.Left;
        context.FillRectangle(panel!, new Rect(left, visible.Top, _rowNumberWidth, visible.Height));
        y = HeaderHeight;
        for (var i = 0; i < count; i++)
        {
            if (y > visible.Bottom)
            {
                break;
            }

            var index = start + i;
            var extra = index == insp ? InspectorHeight(set) : 0;
            if (y + row + extra >= visible.Top)
            {
                var number = Text((index + 1).ToString("N0", Canada), _mono, _textMuted);
                context.DrawText(number, new Point(left + _rowNumberWidth - CellPadding - number.Width, y + ((row - number.Height) / 2)));
                context.FillRectangle(line!, new Rect(left, y + row - 1, _rowNumberWidth, 1));
            }

            y += row + extra;
        }

        context.FillRectangle(line!, new Rect(left + _rowNumberWidth - 1, visible.Top, 1, visible.Height));
        DrawHeader(context, set, visible, panel, line, Math.Max(_totalWidth, visible.Right));
        if (ShowsFocusRing && _focusRingPen is not null)
        {
            context.DrawRectangle(null, _focusRingPen, visible.Deflate(1), _radiusSm, _radiusSm);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (ResultSet is not { } set || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        var p = e.GetPosition(this);
        var offset = _scroller?.Offset ?? default;
        var column = ColumnAt(p.X, offset.X);
        if (p.Y < offset.Y + HeaderHeight)
        {
            if (column >= 0)
            {
                set.CycleSort(column);
            }

            e.Handled = true;
            return;
        }

        var row = RowAt(set, p.Y);
        if (row >= 0 && column >= 0)
        {
            var alreadySelected = set.SelectedRow == row && set.SelectedColumn == column;
            set.Select(row, column);
            if (set.Columns[column].Kind == ResultValueKind.Json && (alreadySelected || e.ClickCount == 1))
            {
                set.ToggleInspector();
            }

            BringSelectionIntoView(set);
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (ResultSet is not { } set || e.Handled)
        {
            return;
        }

        var command = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        switch (e.Key)
        {
            case Key.Up:
                set.Move(-1, 0);
                break;
            case Key.Down:
                set.Move(1, 0);
                break;
            case Key.Left:
                set.Move(0, -1);
                break;
            case Key.Right:
                set.Move(0, 1);
                break;
            case Key.Home when command:
                set.Move(-set.PageRowCount, -set.Columns.Count);
                break;
            case Key.End when command:
                set.Move(set.PageRowCount, set.Columns.Count);
                break;
            case Key.Home:
                set.Move(0, -set.Columns.Count);
                break;
            case Key.End:
                set.Move(0, set.Columns.Count);
                break;
            case Key.PageDown:
                set.NextPageCommand.Execute(null);
                break;
            case Key.PageUp:
                set.PreviousPageCommand.Execute(null);
                break;
            case Key.Space or Key.Enter:
                set.ToggleInspector();
                break;
            case Key.C when command:
                _ = set.CopyCellAsync();
                break;

            // The keyboard's header click: sorts by the selected cell's column (ascending, descending, server order).
            case Key.S when e.KeyModifiers == KeyModifiers.None && set.Columns.Count > 0:
                set.CycleSort(set.HasSelection ? set.SelectedColumn : 0);
                break;
            default:
                return;
        }

        BringSelectionIntoView(set);
        e.Handled = true;
    }

    private void OnResultChanged(object? sender, EventArgs e)
    {
        InvalidateMeasure();
        InvalidateVisual();
        _peer?.Refresh();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new ResultsGridAutomationPeer(this);

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    /// <summary>True while focus arrived by keyboard: the ring shows then, not after a click.</summary>
    internal bool ShowsFocusRing => IsFocused && Classes.Contains(":focus-visible");

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => InvalidateVisual();

    // A font or theme change replaces several resources at once: resolve metrics once, after the last of them.
    private void OnResourcesChanged(object? sender, ResourcesChangedEventArgs e)
    {
        if (_resourcesChangePending)
        {
            return;
        }

        _resourcesChangePending = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _resourcesChangePending = false;
                OnThemeChanged(sender, EventArgs.Empty);
            },
            DispatcherPriority.Background);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        ResolveMetrics();
        _widths.Clear();
        _cells.Clear();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void ResolveMetrics()
    {
        var mono = Resource("CodeGridFontFamily") as FontFamily ?? FontFamily.Default;
        var sans = Resource("FontSans") as FontFamily ?? FontFamily.Default;
        _fontSize = Resource("CodeGridFontSize") is double size ? size : 12;
        _mono = new Typeface(mono);
        _monoItalic = new Typeface(mono, FontStyle.Italic);
        _sans = new Typeface(sans);
        _sansBold = new Typeface(sans, FontStyle.Normal, FontWeight.SemiBold);
        _rowHeight = Math.Max(Resource("RowGrid") is double h ? h : 24, Math.Ceiling(_fontSize * 1.5) + 6);
        _radiusSm = Resource("RadiusSm") is CornerRadius r ? r.TopLeft : 0;
        _charWidth = Math.Max(1, Text("0", _mono, null).Width);
        _surfaceCanvas = Brush("SurfaceCanvasBrush");
        _surfacePanel = Brush("SurfacePanelBrush");
        _surfaceSelection = Brush("SurfaceSelectionBrush");
        _borderSubtle = Brush("BorderSubtleBrush");
        _borderFocus = Brush("BorderFocusBrush");
        _textPrimary = Brush("TextPrimaryBrush");
        _textMuted = Brush("TextMutedBrush");
        _syntaxNumber = Brush("SyntaxNumberBrush");
        _syntaxString = Brush("SyntaxStringBrush");
        _borderSubtlePen = _borderSubtle is not null ? new Pen(_borderSubtle, 1) : null;
        _borderFocusPen = _borderFocus is not null ? new Pen(_borderFocus, 1) : null;
        _focusRingPen = _borderFocus is not null ? new Pen(_borderFocus, 2) : null;
        _metricsResolved = true;
    }

    private void MeasureColumns(ResultSetViewModel set)
    {
        _widths.Clear();
        _cells.Clear();
        var digits = Math.Max(2, set.RowCount.ToString("N0", Canada).Length);
        _rowNumberWidth = Math.Max(RowNumberMinWidth, Text(new string('9', digits), _mono, null).Width + (2 * CellPadding));
        var sample = Math.Min(set.RowCount, SampleRows);
        var columnsWidth = 0d;
        for (var c = 0; c < set.Columns.Count; c++)
        {
            var column = set.Columns[c];
            var header = Text(column.Name, _sansBold, null).Width + 6 + Text(column.DataType + " ▲", _mono, null, _fontSize - 1).Width;
            var widest = header;
            for (var r = 0; r < sample; r++)
            {
                var cell = ResultValueFormatter.Format(set.Result.Rows[r][c], column.Kind);
                var w = cell.Style == CellStyle.Null ? 40 : Text(cell.Main + cell.Suffix, _mono, null).Width;
                widest = Math.Max(widest, w);
            }

            var width = Math.Clamp(widest + (2 * CellPadding), MinColumnWidth, MaxColumnWidth);
            _widths.Add(width);
            columnsWidth += width;
        }

        _totalWidth = _rowNumberWidth + columnsWidth;
    }

    private double InspectorHeight(ResultSetViewModel set)
    {
        if (set.InspectedRow < set.PageStart || set.InspectedRow >= set.PageStart + set.PageRowCount || set.InspectorLines.Count == 0)
        {
            return 0;
        }

        return (set.InspectorLines.Count * (_fontSize + 4)) + (2 * InspectorPadding);
    }

    private void DrawRow(DrawingContext context, ResultSetViewModel set, int index, double y, Rect visible, IBrush? line)
    {
        var row = RowHeight;
        var values = set.RowAt(index);
        var x = _rowNumberWidth;
        for (var c = 0; c < _widths.Count; c++)
        {
            var w = _widths[c];
            if (x + w >= visible.Left && x <= visible.Right)
            {
                var cellRect = new Rect(x, y, w, row);
                if (index == set.SelectedRow && c == set.SelectedColumn)
                {
                    if (_surfaceSelection is not null)
                    {
                        context.FillRectangle(_surfaceSelection, cellRect);
                    }

                    if (_borderFocusPen is not null)
                    {
                        context.DrawRectangle(_borderFocusPen, cellRect.Deflate(0.5));
                    }
                }

                DrawCell(context, Cell(set, values, c, w), cellRect);
                context.FillRectangle(line!, new Rect(x + w - 1, y, 1, row));
            }

            x += w;
        }

        context.FillRectangle(line!, new Rect(visible.Left, y + row - 1, Math.Max(x, visible.Right) - visible.Left, 1));
    }

    private CachedCell Cell(ResultSetViewModel set, object?[] values, int column, double width)
    {
        if (!ReferenceEquals(_cellsFor, set))
        {
            _cells.Clear();
            _cellsFor = set;
        }

        if (_cells.TryGetValue((values, column), out var cached))
        {
            return cached;
        }

        if (_cells.Count >= MaxCachedCells)
        {
            _cells.Clear();
        }

        var cell = ResultValueFormatter.Format(values[column], set.Columns[column].Kind);
        var inner = Math.Max(0, width - (2 * CellPadding));
        cached = cell.Style switch
        {
            CellStyle.Null => new CachedCell(cell.Style, Text("NULL", _monoItalic, _textMuted, _fontSize - 1), null),
            CellStyle.Number => new CachedCell(cell.Style, Text(cell.Main, _mono, _textPrimary), null),
            _ => new CachedCell(
                cell.Style,
                Text(Ellipsize(cell.Main, inner), _mono, cell.Style switch
                {
                    CellStyle.Boolean => _syntaxNumber,
                    CellStyle.Json => _syntaxString,
                    CellStyle.Binary => _textMuted,
                    _ => _textPrimary,
                }),
                cell.Suffix.Length > 0 ? Text(cell.Suffix, _mono, _textMuted) : null),
        };
        _cells[(values, column)] = cached;
        return cached;
    }

    private sealed record CachedCell(CellStyle Style, FormattedText Main, FormattedText? Suffix);

    private void DrawCell(DrawingContext context, CachedCell cell, Rect rect)
    {
        using var clip = context.PushClip(rect.Deflate(new Thickness(CellPadding, 0)));
        var inner = rect.Deflate(new Thickness(CellPadding, 0));
        switch (cell.Style)
        {
            case CellStyle.Null:
                {
                    var text = cell.Main;
                    var pill = new Rect(inner.X, inner.Y + ((inner.Height - 16) / 2), text.Width + 8, 16);
                    if (_borderSubtlePen is not null)
                    {
                        context.DrawRectangle(null, _borderSubtlePen, pill.Deflate(0.5), 2, 2);
                    }

                    context.DrawText(text, new Point(pill.X + 4, pill.Y + ((pill.Height - text.Height) / 2)));
                    break;
                }

            case CellStyle.Number:
                {
                    var text = cell.Main;
                    context.DrawText(text, new Point(inner.Right - text.Width, Middle(inner, text)));
                    break;
                }

            default:
                {
                    var main = cell.Main;
                    context.DrawText(main, new Point(inner.X, Middle(inner, main)));
                    if (cell.Suffix is { } suffix)
                    {
                        context.DrawText(suffix, new Point(inner.X + main.Width, Middle(inner, suffix)));
                    }

                    break;
                }
        }
    }

    private void DrawInspector(DrawingContext context, ResultSetViewModel set, double y, double height, Rect visible, IBrush? panel, IBrush? line)
    {
        var rect = new Rect(visible.Left, y, Math.Max(visible.Width, Bounds.Width), height);
        context.FillRectangle(panel!, rect);
        context.FillRectangle(line!, new Rect(rect.X, y + height - 1, rect.Width, 1));
        var lines = set.InspectorLines;
        var lineHeight = _fontSize + 4;
        var startY = y + InspectorPadding;
        var first = Math.Max(0, (int)Math.Floor((visible.Top - startY) / lineHeight));
        var x = visible.Left + _rowNumberWidth + 12;
        for (var i = first; i < lines.Count; i++)
        {
            var top = startY + (i * lineHeight);
            if (top > visible.Bottom)
            {
                break;
            }

            var text = Text(lines[i], _mono, _textPrimary);
            context.DrawText(text, new Point(x, top));
        }
    }

    private void DrawHeader(DrawingContext context, ResultSetViewModel set, Rect visible, IBrush? panel, IBrush? line, double right)
    {
        var top = visible.Top;
        var height = HeaderHeight;
        context.FillRectangle(panel!, new Rect(visible.Left, top, visible.Width, height));
        var x = _rowNumberWidth;
        for (var c = 0; c < _widths.Count; c++)
        {
            var w = _widths[c];
            if (x + w >= visible.Left && x <= visible.Right)
            {
                var column = set.Columns[c];
                var rect = new Rect(x, top, w, height);
                using (context.PushClip(rect.Deflate(new Thickness(CellPadding, 0))))
                {
                    var name = Text(column.Name, _sansBold, _textPrimary);
                    context.DrawText(name, new Point(x + CellPadding, top + ((height - name.Height) / 2)));
                    var arrow = set.SortColumn == c ? (set.SortDescending ? " ▼" : " ▲") : string.Empty;
                    var type = Text(column.DataType + arrow, _mono, _textMuted, _fontSize - 1);
                    context.DrawText(type, new Point(x + CellPadding + name.Width + 6, top + ((height - type.Height) / 2)));
                }

                context.FillRectangle(line!, new Rect(x + w - 1, top, 1, height));
            }

            x += w;
        }

        // The corner over the row numbers.
        context.FillRectangle(panel!, new Rect(visible.Left, top, _rowNumberWidth, height));
        var hash = Text("#", _mono, _textMuted);
        context.DrawText(hash, new Point(visible.Left + _rowNumberWidth - CellPadding - hash.Width, top + ((height - hash.Height) / 2)));
        context.FillRectangle(line!, new Rect(visible.Left + _rowNumberWidth - 1, top, 1, height));
        context.FillRectangle(line!, new Rect(visible.Left, top + height - 1, right - visible.Left, 1));
    }

    private int ColumnAt(double x, double scrollX)
    {
        if (x < scrollX + _rowNumberWidth)
        {
            return -1;
        }

        var left = _rowNumberWidth;
        for (var c = 0; c < _widths.Count; c++)
        {
            if (x < left + _widths[c])
            {
                return c;
            }

            left += _widths[c];
        }

        return -1;
    }

    private int RowAt(ResultSetViewModel set, double y)
    {
        var top = HeaderHeight;
        for (var i = 0; i < set.PageRowCount; i++)
        {
            var index = set.PageStart + i;
            if (y < top + RowHeight)
            {
                return index;
            }

            top += RowHeight + (index == set.InspectedRow ? InspectorHeight(set) : 0);
            if (y < top)
            {
                // In the inspector: belongs to its row.
                return index;
            }
        }

        return -1;
    }

    private void BringSelectionIntoView(ResultSetViewModel set)
    {
        if (!set.HasSelection || _scroller is null || set.SelectedColumn >= _widths.Count)
        {
            return;
        }

        var y = HeaderHeight;
        for (var index = set.PageStart; index < set.SelectedRow; index++)
        {
            y += RowHeight + (index == set.InspectedRow ? InspectorHeight(set) : 0);
        }

        var x = _rowNumberWidth;
        for (var c = 0; c < set.SelectedColumn; c++)
        {
            x += _widths[c];
        }

        var w = _widths[set.SelectedColumn];
        var offset = _scroller.Offset;
        var viewport = _scroller.Viewport;
        var newX = offset.X;
        var newY = offset.Y;
        if (x - _rowNumberWidth < newX)
        {
            newX = x - _rowNumberWidth;
        }
        else if (x + w > newX + viewport.Width)
        {
            newX = x + w - viewport.Width;
        }

        if (y - HeaderHeight < newY)
        {
            newY = y - HeaderHeight;
        }
        else if (y + RowHeight > newY + viewport.Height)
        {
            newY = y + RowHeight - viewport.Height;
        }

        _scroller.Offset = new Vector(Math.Max(0, newX), Math.Max(0, newY));
    }

    private string Ellipsize(string text, double width)
    {
        var fit = Math.Max(1, (int)(width / Math.Max(1, _charWidth)) - 1);

        // A value far longer than the column (up to 64 KiB) is never measured or scanned whole.
        if (text.Length > (4 * fit) + 8)
        {
            return text[..fit] + "…";
        }

        if (text.Length < 8 || (text.Length * _charWidth <= width * 0.85 && IsAscii(text)) || Text(text, _mono, null).Width <= width)
        {
            return text;
        }

        return fit >= text.Length ? text : text[..fit] + "…";
    }

    private static bool IsAscii(string text)
    {
        foreach (var ch in text)
        {
            if (ch > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    private static double Middle(Rect rect, FormattedText text) => rect.Y + ((rect.Height - text.Height) / 2);

    private FormattedText Text(string text, Typeface typeface, IBrush? brush, double? size = null) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size ?? _fontSize, brush);

    private IBrush? Brush(string key) => Resource(key) as IBrush;

    private object? Resource(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) ? value
        : Application.Current?.TryGetResource(key, ActualThemeVariant, out value) == true ? value
        : null;
}
