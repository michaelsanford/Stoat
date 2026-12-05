using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Stoat.App.Themes;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

public sealed class MainWindowTests
{
    public static TheoryData<string> ThemeIds() => new(StoatThemes.All.Select(t => t.Id));

    [AvaloniaTheory]
    [MemberData(nameof(ThemeIds))]
    public void Window_builds_in_every_theme(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, _) = ShowMainWindow(theme);
        try
        {
            Assert.Equal(theme.Variant, window.ActualThemeVariant);
            foreach (var name in new[] { "Explorer", "EditorTabs", "EditorToolbar", "EditorCanvas", "ResultsTabs", "ResultsPane", "StatusBar", "ExplorerDivider", "ResultsDivider" })
            {
                Assert.True(Find<Control>(window, name).IsEffectivelyVisible, $"{name} is not visible");
            }

            Assert.True(Find<Control>(Find<Control>(window, "ResultsPane"), "ResultsEmpty").IsEffectivelyVisible, "ResultsEmpty is not visible");
            Assert.Equal(TokenColour(theme, "SurfaceCanvasBrush"), BrushColour(Find<Panel>(window, "EditorCanvas").Background));
            Assert.Equal(TokenColour(theme, "SurfacePanelBrush"), BrushColour(Find<Border>(window, "Explorer").Background));
            Assert.Equal(TokenColour(theme, "SurfacePanelBrush"), BrushColour(Find<Border>(window, "StatusBar").Background));
            Assert.Equal(theme.Name, Find<TextBlock>(window, "ThemeName").Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Explorer_column_is_bounded_between_200_and_480()
    {
        var (window, _) = ShowMainWindow(StoatThemes.Default);
        try
        {
            var column = Find<Grid>(window, "PaneGrid").ColumnDefinitions[0];
            Assert.Equal(200, column.MinWidth);
            Assert.Equal(480, column.MaxWidth);
            Assert.InRange(Find<Control>(window, "Explorer").Bounds.Width, 200, 480);

            column.Width = new GridLength(900);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(480, Find<Control>(window, "Explorer").Bounds.Width);

            column.Width = new GridLength(50);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(200, Find<Control>(window, "Explorer").Bounds.Width);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Fixed_rhythms_come_from_tokens()
    {
        var (window, _) = ShowMainWindow(StoatThemes.Default);
        try
        {
            Assert.Equal((double)CurrentApp.FindResource("TabH")!, Find<Control>(window, "EditorTabs").Bounds.Height);
            Assert.Equal((double)CurrentApp.FindResource("BarH")!, Find<Control>(window, "StatusBar").Bounds.Height);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Switching_theme_changes_resolved_canvas_brush()
    {
        var themes = NewThemeService();
        var (window, vm) = ShowMainWindow(StoatThemes.Default, themes);
        try
        {
            var canvas = Find<Panel>(window, "EditorCanvas");
            var before = BrushColour(canvas.Background);
            Assert.Equal(TokenColour(StoatThemes.Default, "SurfaceCanvasBrush"), before);

            var next = StoatThemes.Next(StoatThemes.Default);
            vm.CycleThemeCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(next, themes.Current);
            Assert.Equal(next.Variant, window.ActualThemeVariant);
            Assert.Equal(TokenColour(next, "SurfaceCanvasBrush"), BrushColour(canvas.Background));
            Assert.NotEqual(before, BrushColour(canvas.Background));
            Assert.Equal(next.Name, Find<TextBlock>(window, "ThemeName").Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Theme_button_cycles_through_every_theme()
    {
        var themes = NewThemeService();
        var (window, vm) = ShowMainWindow(StoatThemes.Default, themes);
        try
        {
            var seen = new List<string>();
            for (var i = 0; i < StoatThemes.All.Count; i++)
            {
                seen.Add(vm.ThemeName);
                Find<Button>(window, "ThemeButton").Command!.Execute(null);
            }

            Assert.Equal(StoatThemes.All.Select(t => t.Name), seen);
            Assert.Equal(StoatThemes.Default, themes.Current);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Command_key_k_opens_the_palette()
    {
        var (window, vm) = ShowMainWindow(StoatThemes.Default);
        try
        {
            var modifiers = Application.Current!.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.K, ToRaw(modifiers));
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Palette.IsOpen);
        }
        finally
        {
            window.Close();
        }
    }

    private static RawInputModifiers ToRaw(KeyModifiers modifiers) =>
        (modifiers.HasFlag(KeyModifiers.Control) ? RawInputModifiers.Control : 0)
        | (modifiers.HasFlag(KeyModifiers.Meta) ? RawInputModifiers.Meta : 0);
}
