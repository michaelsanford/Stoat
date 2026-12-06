using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.Core.Settings;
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
            vm.BeginThemePick();
            vm.SelectedTheme = next;
            vm.CommitThemePick();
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
    public async Task Theme_picker_lists_every_theme_previews_and_keeps_only_a_choice()
    {
        var store = new InMemorySettingsStore();
        var themes = NewThemeService(store);
        var (window, vm) = ShowMainWindow(StoatThemes.Default, themes);
        try
        {
            var button = Find<Button>(window, "ThemeButton");
            var flyout = Assert.IsType<Flyout>(button.Flyout);
            var list = Find<ListBox>(window, "ThemeList");
            var target = StoatThemes.All[^1];

            // Moving through the list previews; closing without a choice goes back and saves nothing.
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StoatThemes.All, list.Items.Cast<StoatTheme>());
            Assert.Equal(StoatThemes.Default, list.SelectedItem);
            list.SelectedItem = target;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(target, themes.Current);
            Assert.Equal(target.Variant, window.ActualThemeVariant);
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StoatThemes.Default, themes.Current);
            Assert.Equal(StoatThemes.Default.Variant, window.ActualThemeVariant);
            await themes.WhenSavedAsync();
            Assert.Null((await store.LoadAsync()).ThemeId);

            // Enter keeps the highlighted theme, saves it and closes the picker.
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            list.SelectedItem = target;
            Dispatcher.UIThread.RunJobs();
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Dispatcher.UIThread.RunJobs();
            Assert.False(flyout.IsOpen);
            Assert.Equal(target, themes.Current);
            Assert.Equal(target.Name, Find<TextBlock>(window, "ThemeName").Text);
            await themes.WhenSavedAsync();
            Assert.Equal(target.Id, (await store.LoadAsync()).ThemeId);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Palette_offers_one_command_per_theme()
    {
        var themes = NewThemeService();
        var (window, vm) = ShowMainWindow(StoatThemes.Default, themes);
        try
        {
            vm.Palette.Open(">theme:");
            var titles = vm.Palette.Rows.OfType<PaletteCommandRow>().Select(r => r.Title).ToList();
            // The palette ranks its matches, so compare as sets.
            Assert.Equal(StoatThemes.All.Select(t => $"Theme: {t.Name}").Order(), titles.Order());
            Assert.Contains("Theme: Campbell PowerShell", titles);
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
