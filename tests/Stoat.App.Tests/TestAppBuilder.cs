using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Stoat.App.Tests.TestAppBuilder))]

namespace Stoat.App.Tests;

/// <summary>Headless host with real Skia rendering, so frames can be captured as images.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        // Every window reads the platform's reduce-motion preference; on macOS and Linux that starts a process.
        // Tests set the reduce-motion class themselves, so pin full motion and skip the probe.
        Environment.SetEnvironmentVariable("STOAT_REDUCE_MOTION", "0");
        return AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}
