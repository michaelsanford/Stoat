using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.App.Views;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>Headless checks of the Settings dialog: how it opens and closes, its names, and the live code font.</summary>
public sealed class SettingsViewTests
{
    private static RawInputModifiers Command =>
        (Application.Current!.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control) == KeyModifiers.Meta
            ? RawInputModifiers.Meta
            : RawInputModifiers.Control;

    [AvaloniaFact]
    public void Opens_with_the_shortcut_names_every_input_and_closes_with_escape()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                window.KeyPressQwerty(PhysicalKey.Comma, Command);
                PumpUntil(() => vm.IsSettingsOpen);

                var view = window.GetVisualDescendants().OfType<SettingsView>().Single();
                Assert.True(view.IsEffectivelyVisible);
                Assert.False(Find<Grid>(window, "Shell").IsHitTestVisible);
                var frame = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SettingsFrame");
                Assert.Equal(TokenColour(StoatThemes.Default, "SurfaceElevatedBrush"), BrushColour(frame.Background));

                // Focus starts on the first field, inside the dialog.
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is ComboBox { Name: "ThemeBox" });

                var inputs = view.GetVisualDescendants().OfType<Control>().Where(c => c is ComboBox or CheckBox or Button).ToList();
                Assert.True(inputs.Count >= 7);
                Assert.All(inputs, c => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(c)), $"{c.GetType().Name} {c.Name} has no name"));

                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                PumpUntil(() => !vm.IsSettingsOpen);
                Assert.True(Find<Grid>(window, "Shell").IsHitTestVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Opens_from_the_command_palette()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                vm.OpenCommandPaletteCommand.Execute(null);
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox { Name: "PaletteInput" });
                window.KeyTextInput(">settings");
                PumpUntil(() => vm.Palette.Highlighted is Stoat.App.ViewModels.PaletteCommandRow { Title: "Settings" });

                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                PumpUntil(() => vm.IsSettingsOpen);
                Assert.False(vm.Palette.IsOpen);
                Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());

                window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DoneButton").Command!.Execute(null);
                PumpUntil(() => !vm.IsSettingsOpen);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void The_code_font_setting_overrides_the_editor_and_grid_resources_live()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default, h => h.FontResources = () => CurrentApp.Resources);
        using (harness)
        {
            var settings = harness.Get<SettingsService>();
            try
            {
                var tokenEditor = (double)CurrentApp.FindResource("CodeEditorFontSize")!;
                var tokenGrid = (double)CurrentApp.FindResource("CodeGridFontSize")!;
                harness.Main.NewTab();
                Dispatcher.UIThread.RunJobs();
                var editor = window.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
                Assert.Equal(tokenEditor, editor.FontSize);

                settings.Update(s => s with { CodeFontFamily = "Consolas", CodeFontSize = 18 });
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(18d, CurrentApp.FindResource("CodeEditorFontSize"));
                Assert.Equal(18d + (tokenGrid - tokenEditor), CurrentApp.FindResource("CodeGridFontSize"));
                Assert.Equal("Consolas", Assert.IsType<Avalonia.Media.FontFamily>(CurrentApp.FindResource("CodeGridFontFamily")).Name);
                Assert.Equal(18d, editor.FontSize);
                Assert.Equal("Consolas", editor.FontFamily.Name);

                settings.Update(s => s with { CodeFontFamily = null, CodeFontSize = null });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(tokenEditor, CurrentApp.FindResource("CodeEditorFontSize"));
                Assert.Equal(tokenEditor, editor.FontSize);
                Assert.All(CodeFontService.Keys, k => Assert.False(CurrentApp.Resources.ContainsKey(k)));
            }
            finally
            {
                settings.Update(s => s with { CodeFontFamily = null, CodeFontSize = null });
                window.Close();
            }
        }
    }
}
