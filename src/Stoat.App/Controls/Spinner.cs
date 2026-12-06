using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Stoat.App.Controls;

/// <summary>
/// A 12px three-quarter ring in the inherited foreground. Rotation comes from the style in
/// Themes/Controls.axaml; with <see cref="IsAnimated"/> off it draws the same ring at rest.
/// </summary>
public sealed class Spinner : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<Spinner>();

    /// <summary>Rotates while true. Turned off when the platform asks for reduced motion.</summary>
    public static readonly StyledProperty<bool> IsAnimatedProperty =
        AvaloniaProperty.Register<Spinner, bool>(nameof(IsAnimated), true);

    private const double Size = 12;
    private const double StrokeWidth = 1.5;

    private StreamGeometry? _geometry;
    private Size _geometrySize;
    private Pen? _pen;
    private IBrush? _penBrush;

    static Spinner()
    {
        AffectsRender<Spinner>(ForegroundProperty);
        WidthProperty.OverrideDefaultValue<Spinner>(Size);
        HeightProperty.OverrideDefaultValue<Spinner>(Size);
        FocusableProperty.OverrideDefaultValue<Spinner>(false);
        IsHitTestVisibleProperty.OverrideDefaultValue<Spinner>(false);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public bool IsAnimated
    {
        get => GetValue(IsAnimatedProperty);
        set => SetValue(IsAnimatedProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Foreground is not { } brush)
        {
            return;
        }

        if (_geometry is null || _geometrySize != Bounds.Size)
        {
            var r = (Math.Min(Bounds.Width, Bounds.Height) - StrokeWidth) / 2;
            var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                // From 12 o'clock clockwise to 9 o'clock: three quarters of a ring.
                g.BeginFigure(new Point(c.X, c.Y - r), false);
                g.ArcTo(new Point(c.X - r, c.Y), new Size(r, r), 0, true, SweepDirection.Clockwise);
                g.EndFigure(false);
            }

            _geometry = geometry;
            _geometrySize = Bounds.Size;
        }

        if (!ReferenceEquals(_penBrush, brush) || _pen is null)
        {
            _penBrush = brush;
            _pen = new Pen(brush, StrokeWidth, lineCap: PenLineCap.Round);
        }

        context.DrawGeometry(null, _pen, _geometry);
    }
}
