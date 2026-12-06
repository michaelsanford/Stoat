using System.Globalization;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace Stoat.App.Editor;

/// <summary>
/// Line numbers in the editor's gutter: muted, the caret's line in <c>text-emphasis</c>, the line the last failure
/// points at in <c>status-error</c>, with a <c>border-subtle</c> edge on the right. Padding matches the prototype:
/// 12px left, 10px right, at least 44px wide.
/// </summary>
public sealed class SqlGutter : AbstractMargin
{
    private const double PadLeft = 12;
    private const double PadRight = 10;
    private const double MinWidthPx = 44;

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<SqlGutter, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<IBrush?> CurrentForegroundProperty =
        AvaloniaProperty.Register<SqlGutter, IBrush?>(nameof(CurrentForeground));

    public static readonly StyledProperty<IBrush?> ErrorForegroundProperty =
        AvaloniaProperty.Register<SqlGutter, IBrush?>(nameof(ErrorForeground));

    public static readonly StyledProperty<IBrush?> EdgeBrushProperty =
        AvaloniaProperty.Register<SqlGutter, IBrush?>(nameof(EdgeBrush));

    public static readonly StyledProperty<int?> ErrorLineProperty =
        AvaloniaProperty.Register<SqlGutter, int?>(nameof(ErrorLine));

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<SqlGutter, FontFamily>(nameof(FontFamily), FontFamily.Default);

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<SqlGutter, double>(nameof(FontSize), 13);

    private readonly Caret _caret;
    private int _caretLine = 1;
    private Typeface _typeface;
    private bool _caretSubscribed;

    static SqlGutter()
    {
        AffectsRender<SqlGutter>(ForegroundProperty, CurrentForegroundProperty, ErrorForegroundProperty, EdgeBrushProperty, ErrorLineProperty);
        AffectsMeasure<SqlGutter>(FontFamilyProperty, FontSizeProperty);
    }

    public SqlGutter(Caret caret)
    {
        ArgumentNullException.ThrowIfNull(caret);
        _caret = caret;
        _typeface = new Typeface(FontFamily);
        SubscribeCaret(true);
    }

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public IBrush? CurrentForeground { get => GetValue(CurrentForegroundProperty); set => SetValue(CurrentForegroundProperty, value); }

    public IBrush? ErrorForeground { get => GetValue(ErrorForegroundProperty); set => SetValue(ErrorForegroundProperty, value); }

    public IBrush? EdgeBrush { get => GetValue(EdgeBrushProperty); set => SetValue(EdgeBrushProperty, value); }

    /// <summary>1-based line marked as failed; null for none.</summary>
    public int? ErrorLine { get => GetValue(ErrorLineProperty); set => SetValue(ErrorLineProperty, value); }

    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }

    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var digits = Math.Max(2, (Document?.LineCount ?? 1).ToString(CultureInfo.InvariantCulture).Length);
        var sample = Format(new string('9', digits), Foreground);
        return new Size(Math.Max(MinWidthPx, PadLeft + sample.Width + PadRight), 0);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var size = Bounds.Size;
        if (EdgeBrush is { } edge)
        {
            context.FillRectangle(edge, new Rect(size.Width - 1, 0, 1, size.Height));
        }

        if (TextView is not { VisualLinesValid: true } view)
        {
            return;
        }

        // Line numbers sit level with their text, which the text view insets from the top; clip to its band.
        var inset = view.Bounds.Top - Bounds.Top;
        using var clip = context.PushClip(new Rect(0, inset, size.Width, Math.Max(0, view.Bounds.Height)));
        foreach (var line in view.VisualLines)
        {
            var number = line.FirstDocumentLine.LineNumber;
            var brush = number == ErrorLine ? ErrorForeground : number == _caretLine ? CurrentForeground : Foreground;
            var text = Format(number.ToString(CultureInfo.InvariantCulture), brush);
            var top = inset + line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop) - view.VerticalOffset;
            context.DrawText(text, new Point(size.Width - PadRight - text.Width, top));
        }
    }

    protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        }

        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
        }

        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontFamilyProperty)
        {
            _typeface = new Typeface(FontFamily);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SubscribeCaret(true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SubscribeCaret(false);
        base.OnDetachedFromVisualTree(e);
    }

    private void SubscribeCaret(bool subscribe)
    {
        if (subscribe == _caretSubscribed)
        {
            return;
        }

        if (subscribe)
        {
            _caret.PositionChanged += OnCaretPositionChanged;
        }
        else
        {
            _caret.PositionChanged -= OnCaretPositionChanged;
        }

        _caretSubscribed = subscribe;
    }

    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        if (_caret.Line != _caretLine)
        {
            _caretLine = _caret.Line;
            InvalidateVisual();
        }
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e)
    {
        // The width follows the number of digits in the last line number.
        InvalidateMeasure();
        InvalidateVisual();
    }

    private FormattedText Format(string text, IBrush? brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, FontSize, brush);
}
