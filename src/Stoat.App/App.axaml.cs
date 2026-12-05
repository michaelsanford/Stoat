using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Themes.Fluent;
using Stoat.App.Themes;

namespace Stoat.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        var fluent = Styles.OfType<FluentTheme>().Single();
        StoatThemes.Register(Resources, fluent);
        RequestedThemeVariant = StoatThemes.Default.Variant;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window { Title = "Stoat", Width = 1280, Height = 760 };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
