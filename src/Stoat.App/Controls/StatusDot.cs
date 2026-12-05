using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Stoat.App.Controls;

/// <summary>Connection state shown by a status dot. Always paired with a word or an automation name.</summary>
public enum StatusDotKind
{
    /// <summary>Not connected: a muted ring.</summary>
    Idle,
    Connected,
    Warning,
    Error,
    Info,
}

/// <summary>An 8px status dot. Visuals live in Themes/Controls.axaml and switch on pseudo-classes.</summary>
public sealed class StatusDot : TemplatedControl
{
    public static readonly StyledProperty<StatusDotKind> KindProperty =
        AvaloniaProperty.Register<StatusDot, StatusDotKind>(nameof(Kind));

    static StatusDot()
    {
        FocusableProperty.OverrideDefaultValue<StatusDot>(false);
        IsHitTestVisibleProperty.OverrideDefaultValue<StatusDot>(false);
    }

    public StatusDot()
    {
        Update(StatusDotKind.Idle);
    }

    public StatusDotKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        if (change.Property == KindProperty)
        {
            Update(Kind);
        }
    }

    private void Update(StatusDotKind kind)
    {
        PseudoClasses.Set(":idle", kind == StatusDotKind.Idle);
        PseudoClasses.Set(":connected", kind == StatusDotKind.Connected);
        PseudoClasses.Set(":warning", kind == StatusDotKind.Warning);
        PseudoClasses.Set(":error", kind == StatusDotKind.Error);
        PseudoClasses.Set(":info", kind == StatusDotKind.Info);
    }
}
