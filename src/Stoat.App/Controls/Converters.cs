using Avalonia.Data.Converters;

namespace Stoat.App.Controls;

/// <summary>Small value converters for bindings.</summary>
public static class Converters
{
    /// <summary>Opacity 0 when true, 1 otherwise: hides content but keeps its size, e.g. a busy button's label.</summary>
    public static readonly IValueConverter HiddenWhenTrue = new FuncValueConverter<bool, double>(b => b ? 0 : 1);

    /// <summary>The switcher popover's width: the explorer less its 8px gutters.</summary>
    public static readonly IValueConverter PopupWidth = new FuncValueConverter<double, double>(w => Math.Max(0, w - 16));

    /// <summary>An icon geometry from its resource key, e.g. "IconFormat"; null when there is none.</summary>
    public static readonly IValueConverter IconFromKey = new FuncValueConverter<string?, Avalonia.Media.Geometry?>(key =>
        key is not null && Avalonia.Application.Current?.TryGetResource(key, null, out var value) == true ? value as Avalonia.Media.Geometry : null);

    /// <summary>Upper case, for ui-label section headers (XAML has no text-transform).</summary>
    public static readonly IValueConverter Upper =
        new FuncValueConverter<string?, string>(s => s?.ToUpper(System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty);
}
