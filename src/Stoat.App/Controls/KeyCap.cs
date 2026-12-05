using Avalonia;
using Avalonia.Controls.Primitives;

namespace Stoat.App.Controls;

/// <summary>A keyboard shortcut drawn as a key cap, e.g. "Ctrl+K". Visuals live in Themes/Controls.axaml.</summary>
public sealed class KeyCap : TemplatedControl
{
    /// <summary>The shortcut text.</summary>
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<KeyCap, string?>(nameof(Text));

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }
}
