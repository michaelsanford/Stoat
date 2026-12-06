using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.Core.Settings;

namespace Stoat.App.Tests.ViewModels;

/// <summary>The Settings dialog: opened from the shell, every change applied and saved through the shared settings.</summary>
public sealed class SettingsViewModelTests : IDisposable
{
    private readonly QueueDispatcher _ui = new();
    private readonly ThemeService _themes = new(new InMemorySettingsStore(), _ => { });
    private readonly TestHarness _h;

    public SettingsViewModelTests()
    {
        _h = new TestHarness(_ui, themes: _themes);
    }

    private MainWindowViewModel Main => _h.Main;

    private SettingsService Settings => _h.Get<SettingsService>();

    public void Dispose() => _h.Dispose();

    private SettingsViewModel Open()
    {
        Main.OpenSettingsCommand.Execute(null);
        return Assert.IsType<SettingsViewModel>(Main.SettingsDialog);
    }

    [Fact]
    public void Opens_as_a_dialog_and_closes()
    {
        var settings = Open();

        Assert.True(Main.IsSettingsOpen);
        Assert.True(Main.IsDialogOpen);

        // A second request, or the connection dialog, does not stack on top.
        Main.OpenSettingsCommand.Execute(null);
        Assert.Same(settings, Main.SettingsDialog);
        Main.NewConnection();
        Assert.Null(Main.Dialog);

        settings.CloseCommand.Execute(null);
        Assert.False(Main.IsSettingsOpen);
        Assert.False(Main.IsDialogOpen);
    }

    [Fact]
    public void The_palette_lists_settings_with_its_shortcut()
    {
        Main.Palette.Open(">settings");

        var row = Assert.Single(Main.Palette.Rows.OfType<PaletteCommandRow>(), r => r.Title == "Settings");
        Assert.Equal(SettingsViewModel.OpenKeys, row.Command.Keys);
        Assert.EndsWith("+,", SettingsViewModel.OpenKeys, StringComparison.Ordinal);

        Main.Palette.Activate(row);
        Assert.True(Main.IsSettingsOpen);
        Assert.False(Main.Palette.IsOpen);
    }

    [Fact]
    public async Task Changes_apply_at_once_and_are_saved_through_the_shared_settings()
    {
        var settings = Open();
        var changed = new List<string?>();
        settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        settings.SelectedPageSize = 500;
        settings.AutoRetry = true;
        settings.RetryAttempts = 5;
        settings.SelectedFontSize = 16;

        var current = Settings.Current;
        Assert.Equal(500, current.ResultsPageSize);
        Assert.True(current.AutoRetryConflicts);
        Assert.Equal(5, current.EffectiveRetryAttempts);
        Assert.Equal(16, current.CodeFontSize);
        Assert.NotEmpty(changed);

        await Settings.WhenSavedAsync();
        var saved = await _h.Get<ISettingsStore>().LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(current, saved);
    }

    [Fact]
    public void Values_outside_the_offered_choices_are_ignored()
    {
        var settings = Open();

        settings.SelectedPageSize = 7;
        settings.RetryAttempts = 50;
        settings.SelectedFontSize = 99;

        Assert.Equal(UserSettings.Default, Settings.Current);
        Assert.Equal(UserSettings.DefaultPageSize, settings.SelectedPageSize);
        Assert.Equal(UserSettings.DefaultRetryAttempts, settings.RetryAttempts);
    }

    [Fact]
    public void Choosing_the_token_size_or_the_bundled_font_stores_the_default()
    {
        var settings = Open();
        var token = (int)_h.Get<CodeFontService>().TokenSize;

        settings.SelectedFontSize = token + 2;
        settings.SelectedFont = new FontOption("Consolas", "Consolas");
        Assert.Equal(token + 2, Settings.Current.CodeFontSize);
        Assert.Equal("Consolas", Settings.Current.CodeFontFamily);

        settings.SelectedFontSize = token;
        settings.SelectedFont = SettingsViewModel.Bundled;
        Assert.Null(Settings.Current.CodeFontSize);
        Assert.Null(Settings.Current.CodeFontFamily);
        Assert.Equal(token, settings.SelectedFontSize);
        Assert.Same(SettingsViewModel.Bundled, settings.SelectedFont);
    }

    [Fact]
    public async Task Lists_the_bundled_font_first_then_installed_monospaced_fonts()
    {
        Settings.Update(s => s with { CodeFontFamily = "Iosevka" });
        var settings = Open();

        await _ui.UntilAsync(() => settings.FontsLoaded.IsCompleted);

        Assert.Equal(
            [SettingsViewModel.Bundled.Label, "Cascadia Code", "Consolas", "Iosevka"],
            settings.Fonts.Select(f => f.Label));
        Assert.Equal("Iosevka", settings.SelectedFont.Family);
    }

    [Fact]
    public void The_theme_follows_the_theme_service_both_ways()
    {
        var settings = Open();
        var raised = 0;
        settings.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(SettingsViewModel.SelectedTheme) ? 1 : 0;

        settings.SelectedTheme = StoatThemes.Monokai;
        Assert.Equal(StoatThemes.Monokai, _themes.Current);

        _themes.ApplyNext();
        Assert.Equal(_themes.Current, settings.SelectedTheme);
        Assert.True(raised >= 2);
        Assert.Equal(SettingsViewModel.Themes, StoatThemes.All);
    }
}
