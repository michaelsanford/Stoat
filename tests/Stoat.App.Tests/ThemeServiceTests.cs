using Avalonia.Headless.XUnit;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.Core.Settings;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

public sealed class ThemeServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stoat-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Theme_choice_round_trips_through_the_store()
    {
        using (var store = new JsonSettingsStore(_dir))
        {
            var themes = NewThemeService(store);
            themes.Apply(StoatThemes.Monokai);
            await themes.WhenSavedAsync();
        }

        using var reopened = new JsonSettingsStore(_dir);
        Assert.Equal(StoatThemes.Monokai.Id, (await reopened.LoadAsync()).ThemeId);

        var restored = NewThemeService(reopened);
        await restored.LoadAsync();
        Assert.Equal(StoatThemes.Monokai, restored.Current);
        Assert.Equal(StoatThemes.Monokai.Variant, CurrentApp.RequestedThemeVariant);
    }

    [AvaloniaFact]
    public async Task Last_change_wins_when_cycling_quickly()
    {
        using var store = new JsonSettingsStore(_dir);
        var themes = NewThemeService(store);
        for (var i = 0; i < 9; i++)
        {
            themes.ApplyNext();
        }

        await themes.WhenSavedAsync();
        Assert.Equal(themes.Current.Id, (await store.LoadAsync()).ThemeId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("solarized")]
    public void Unknown_theme_id_falls_back_to_default(string? id)
    {
        StoatTheme? applied = null;
        var themes = new ThemeService(new InMemorySettingsStore(), v => applied = v);

        themes.Initialize(new UserSettings(id));

        Assert.Equal(StoatThemes.Default, themes.Current);
        Assert.Equal(StoatThemes.Default, applied);
    }

    [Fact]
    public async Task Initialize_does_not_save()
    {
        var store = new InMemorySettingsStore();
        var themes = new ThemeService(store, _ => { });

        themes.Initialize(new UserSettings("monokai"));
        await themes.WhenSavedAsync();

        Assert.Null((await store.LoadAsync(TestContext.Current.CancellationToken)).ThemeId);
    }

    [Fact]
    public void Theme_lookup_ignores_case_and_wraps()
    {
        Assert.Equal(StoatThemes.CampbellLight, StoatThemes.Find("CAMPBELL-LIGHT"));
        Assert.Equal(StoatThemes.All[0], StoatThemes.Next(StoatThemes.All[^1]));
        Assert.Equal(StoatThemes.All.Count, StoatThemes.All.Select(t => t.Variant).Distinct().Count());
    }

    [Fact]
    public async Task Save_failure_keeps_the_theme_applied()
    {
        var themes = new ThemeService(new FailingStore(), _ => { });

        themes.Apply(StoatThemes.OneHalfDark);
        await themes.WhenSavedAsync();

        Assert.Equal(StoatThemes.OneHalfDark, themes.Current);
    }

    private sealed class FailingStore : ISettingsStore
    {
        public Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(UserSettings.Default);

        public Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromException(new IOException("disk full"));
    }
}
