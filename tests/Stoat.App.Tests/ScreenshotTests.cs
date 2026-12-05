using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Stoat.App.Themes;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>
/// Renders the main window with Skia at 1280 by 760 in every theme. Always checks that a frame renders;
/// writes PNGs only when STOAT_SHOTS_DIR names a folder, for side-by-side review against design/screenshots.
/// </summary>
public sealed class ScreenshotTests
{
    public const string ShotsDirVariable = "STOAT_SHOTS_DIR";

    public static TheoryData<string> ThemeIds() => new(StoatThemes.All.Select(t => t.Id));

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ThemeIds))]
    public void Main_window_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, _) = ShowMainWindow(theme);
        try
        {
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(1280, frame.PixelSize.Width / frame.Dpi.X * 96, 0.5);
            Assert.Equal(760, frame.PixelSize.Height / frame.Dpi.Y * 96, 0.5);

            var dir = Environment.GetEnvironmentVariable(ShotsDirVariable);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                frame.Save(Path.Combine(dir, $"AppShell-{theme.Id}.png"), new PngBitmapEncoderOptions());
            }
        }
        finally
        {
            window.Close();
        }
    }
}
