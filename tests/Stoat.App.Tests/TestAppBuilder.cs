using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Stoat.App.Tests.TestAppBuilder))]

namespace Stoat.App.Tests;

/// <summary>Headless host with real Skia rendering, so frames can be captured as images.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
