using Avalonia;
using Stoat.Core.Settings;

namespace Stoat.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var store = JsonSettingsStore.ForCurrentUser();
        // Starts on the thread pool and usually completes while the framework initialises.
        var settings = store.LoadAsync();
        Configure(AppBuilder.Configure(() => new App(store, settings)))
            .StartWithClassicDesktopLifetime(args);
    }

    // Used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() => Configure(AppBuilder.Configure<App>());

    private static AppBuilder Configure(AppBuilder builder) =>
        builder
            .UsePlatformDetect()
            .LogToTrace();
}
