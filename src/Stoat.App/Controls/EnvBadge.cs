using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Stoat.Core.Connections;

namespace Stoat.App.Controls;

/// <summary>
/// The PROD / STG / DEV badge. Always pairs the environment colour with its word. Visuals live in
/// Themes/Controls.axaml and switch on the :prod, :staging and :dev pseudo-classes.
/// </summary>
public sealed class EnvBadge : TemplatedControl
{
    public static readonly StyledProperty<EnvironmentKind?> EnvironmentProperty =
        AvaloniaProperty.Register<EnvBadge, EnvironmentKind?>(nameof(Environment));

    public static readonly DirectProperty<EnvBadge, string> TextProperty =
        AvaloniaProperty.RegisterDirect<EnvBadge, string>(nameof(Text), b => b.Text);

    private string _text = string.Empty;

    static EnvBadge()
    {
        FocusableProperty.OverrideDefaultValue<EnvBadge>(false);
    }

    public EnvBadge()
    {
        Update(null);
    }

    public EnvironmentKind? Environment
    {
        get => GetValue(EnvironmentProperty);
        set => SetValue(EnvironmentProperty, value);
    }

    /// <summary>"PROD", "STG" or "DEV".</summary>
    public string Text
    {
        get => _text;
        private set => SetAndRaise(TextProperty, ref _text, value);
    }

    /// <summary>The badge word for an environment.</summary>
    public static string Label(EnvironmentKind environment) => environment switch
    {
        EnvironmentKind.Prod => "PROD",
        EnvironmentKind.Staging => "STG",
        _ => "DEV",
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        if (change.Property == EnvironmentProperty)
        {
            Update(Environment);
        }
    }

    private void Update(EnvironmentKind? environment)
    {
        Text = environment is { } e ? Label(e) : string.Empty;
        IsVisible = environment is not null;
        PseudoClasses.Set(":prod", environment == EnvironmentKind.Prod);
        PseudoClasses.Set(":staging", environment == EnvironmentKind.Staging);
        PseudoClasses.Set(":dev", environment == EnvironmentKind.Dev);
    }
}
