using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Stoat.App.Composition;
using Stoat.Core.Settings;
using Velopack;

namespace Stoat.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Handles the installer's hooks (install, update, uninstall) and exits when it was started for one.
        // Must run first, before any window or service starts.
        VelopackApp.Build().Run();

        using var store = JsonSettingsStore.ForCurrentUser();
        // Starts on the thread pool and usually completes while the framework initialises.
        var settings = store.LoadAsync();
        using var services = BuildServices(store);
        Configure(AppBuilder.Configure(() => new App(services, settings)))
            .StartWithClassicDesktopLifetime(args);
    }

    // Used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() => Configure(AppBuilder.Configure<App>());

    /// <summary>The composition root: every implementation the UI uses is bound here.</summary>
    private static ServiceProvider BuildServices(ISettingsStore store) =>
        new ServiceCollection()
            .AddSingleton(store)
            .AddStoatUi()
            .AddStoatBackendsForDesktop()
            .BuildServiceProvider();

    private static AppBuilder Configure(AppBuilder builder) =>
        builder
            .UsePlatformDetect()
            .LogToTrace();
}
