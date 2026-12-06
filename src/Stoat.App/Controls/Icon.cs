using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Stoat.App.Controls;

/// <summary>
/// A line icon drawn on a 16 by 16 grid with a 1.5px round stroke in the inherited foreground, the native
/// equivalent of an SVG in currentColor. Geometry comes from the Icon* resources in Controls/Icons.axaml.
/// </summary>
public sealed class Icon : Control
{
    /// <summary>Path data in 16 by 16 icon space.</summary>
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<Icon, Geometry?>(nameof(Data));

    /// <summary>Fills the geometry instead of stroking it, for solid glyphs such as play and stop.</summary>
    public static readonly StyledProperty<bool> IsFilledProperty =
        AvaloniaProperty.Register<Icon, bool>(nameof(IsFilled));

    /// <summary>Inherited text colour, so icons follow their parent's foreground.</summary>
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<Icon>();

    private const double GridSize = 16;
    private const double StrokeWidth = 1.5;

    private Pen? _pen;
    private IBrush? _penBrush;

    static Icon()
    {
        AffectsRender<Icon>(DataProperty, IsFilledProperty, ForegroundProperty);
        WidthProperty.OverrideDefaultValue<Icon>(GridSize);
        HeightProperty.OverrideDefaultValue<Icon>(GridSize);
        FocusableProperty.OverrideDefaultValue<Icon>(false);
        IsHitTestVisibleProperty.OverrideDefaultValue<Icon>(false);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public bool IsFilled
    {
        get => GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Data is not { } data || Foreground is not { } brush || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var scale = Math.Min(Bounds.Width, Bounds.Height) / GridSize;
        var offset = new Vector((Bounds.Width - (GridSize * scale)) / 2, (Bounds.Height - (GridSize * scale)) / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset)))
        {
            if (IsFilled)
            {
                context.DrawGeometry(brush, null, data);
            }
            else
            {
                if (!ReferenceEquals(_penBrush, brush) || _pen is null)
                {
                    _penBrush = brush;
                    _pen = new Pen(brush, StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                }

                context.DrawGeometry(null, _pen, data);
            }
        }
    }
}
