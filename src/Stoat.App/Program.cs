using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Stoat.App.Composition;
using Stoat.App.Services;
using Stoat.Core.Diagnostics;
using Stoat.Core.Settings;
using Stoat.Data.Diagnostics;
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

        // Crash reports stay on this computer; the next start offers them. Nothing is sent automatically.
        var crashes = CrashReportStore.ForCurrentUser();
        var hooks = CrashHooks.Install(new CrashRecorder(crashes, codeOf: CrashCodes.Of));

        using var store = JsonSettingsStore.ForCurrentUser();
        // Starts on the thread pool and usually completes while the framework initialises.
        var settings = store.LoadAsync();
        using var services = BuildServices(store, crashes);
        Configure(AppBuilder.Configure(() => new App(services, settings)))
            .AfterSetup(_ => hooks.WatchUiThread())
            .StartWithClassicDesktopLifetime(args);
    }

    // Used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() => Configure(AppBuilder.Configure<App>());

    /// <summary>The composition root: every implementation the UI uses is bound here.</summary>
    private static ServiceProvider BuildServices(ISettingsStore store, ICrashReportStore crashes) =>
        new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(crashes)
            .AddStoatUi()
            .AddStoatBackendsForDesktop()
            .BuildServiceProvider();

    private static AppBuilder Configure(AppBuilder builder) =>
        builder
            .UsePlatformDetect()
            .LogToTrace();
}
