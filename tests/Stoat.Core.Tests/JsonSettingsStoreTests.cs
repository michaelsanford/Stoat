using Stoat.Core.Settings;

namespace Stoat.Core.Tests;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly JsonSettingsStore _store;

    public JsonSettingsStoreTests()
    {
        _store = new JsonSettingsStore(_dir.Path);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Load_without_file_returns_defaults()
    {
        var settings = await _store.LoadAsync(Ct);

        Assert.Equal(UserSettings.Default, settings);
        Assert.False(Directory.Exists(_dir.Path));
    }

    [Fact]
    public async Task Save_then_load_round_trips()
    {
        await _store.SaveAsync(new UserSettings("monokai"), Ct);

        var loaded = await new JsonSettingsStore(_dir.Path).LoadAsync(Ct);

        Assert.Equal("monokai", loaded.ThemeId);
    }

    [Fact]
    public async Task Hidden_profiles_round_trip_and_are_omitted_when_null()
    {
        await _store.SaveAsync(new UserSettings("monokai", ["sandbox-ro", "main-power"]), Ct);
        var loaded = await new JsonSettingsStore(_dir.Path).LoadAsync(Ct);
        Assert.Equal(["sandbox-ro", "main-power"], loaded.HiddenProfiles);

        await _store.SaveAsync(new UserSettings("monokai"), Ct);
        var json = await File.ReadAllTextAsync(_store.FilePath, Ct);
        Assert.DoesNotContain("hiddenProfiles", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_writes_camel_case_json_and_leaves_no_temp_files()
    {
        await _store.SaveAsync(new UserSettings("campbell-light"), Ct);

        var json = await File.ReadAllTextAsync(_store.FilePath, Ct);
        Assert.Contains("\"themeId\": \"campbell-light\"", json, StringComparison.Ordinal);
        Assert.Equal([_store.FilePath], Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task Save_replaces_existing_file()
    {
        await _store.SaveAsync(new UserSettings("monokai"), Ct);
        await _store.SaveAsync(new UserSettings("one-half-dark"), Ct);

        Assert.Equal("one-half-dark", (await _store.LoadAsync(Ct)).ThemeId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{\"themeId\": 42}")]
    public async Task Corrupt_file_falls_back_to_defaults(string content)
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, content, Ct);

        Assert.Equal(UserSettings.Default, await _store.LoadAsync(Ct));
    }

    [Fact]
    public async Task A_corrupt_file_is_kept_aside_so_the_next_save_cannot_destroy_it()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, "{ not json", Ct);

        Assert.Equal(UserSettings.Default, await _store.LoadAsync(Ct));
        await _store.SaveAsync(UserSettings.Default with { ThemeId = "monokai" }, Ct);

        var copy = Assert.Single(Directory.GetFiles(_dir.Path, JsonSettingsStore.FileName + ".corrupt-*"));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(copy, Ct));
        Assert.Equal("monokai", (await _store.LoadAsync(Ct)).ThemeId);
    }

    [Fact]
    public async Task Unknown_properties_and_comments_are_tolerated()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, "{\n  // chosen in the status bar\n  \"themeId\": \"monokai\",\n  \"later\": true,\n}", Ct);

        Assert.Equal("monokai", (await _store.LoadAsync(Ct)).ThemeId);
    }

    [Fact]
    public async Task Fonts_page_size_and_retry_round_trip()
    {
        var saved = new UserSettings("monokai", null, "Cascadia Code", 15, 500, AutoRetryConflicts: true, AutoRetryAttempts: 4);
        await _store.SaveAsync(saved, Ct);

        var loaded = await new JsonSettingsStore(_dir.Path).LoadAsync(Ct);

        Assert.Equal(saved, loaded);
        var json = await File.ReadAllTextAsync(_store.FilePath, Ct);
        Assert.Contains("\"codeFontFamily\": \"Cascadia Code\"", json, StringComparison.Ordinal);
        Assert.Contains("\"autoRetryConflicts\": true", json, StringComparison.Ordinal);
        Assert.DoesNotContain("effective", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_file_from_before_these_settings_loads_with_their_defaults()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, "{\n  \"themeId\": \"monokai\",\n  \"hiddenProfiles\": [\"sandbox\"]\n}", Ct);

        var loaded = await _store.LoadAsync(Ct);

        Assert.Equal("monokai", loaded.ThemeId);
        Assert.Equal(["sandbox"], loaded.HiddenProfiles);
        Assert.Null(loaded.CodeFontFamily);
        Assert.Null(loaded.EffectiveCodeFontSize);
        Assert.Equal(UserSettings.DefaultPageSize, loaded.EffectivePageSize);
        Assert.False(loaded.AutoRetryConflicts);
        Assert.Equal(0, loaded.EffectiveRetryAttempts);
    }

    [Fact]
    public async Task Out_of_range_values_are_clamped_rather_than_rejected()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(
            _store.FilePath,
            "{ \"codeFontFamily\": \"  \", \"codeFontSize\": 99, \"resultsPageSize\": 7, \"autoRetryConflicts\": true, \"autoRetryAttempts\": 50 }",
            Ct);

        var loaded = await _store.LoadAsync(Ct);

        Assert.Null(loaded.EffectiveCodeFontFamily);
        Assert.Equal(UserSettings.MaxCodeFontSize, loaded.EffectiveCodeFontSize);
        Assert.Equal(UserSettings.DefaultPageSize, loaded.EffectivePageSize);
        Assert.Equal(UserSettings.MaxRetryAttempts, loaded.EffectiveRetryAttempts);
        Assert.Equal(UserSettings.DefaultRetryAttempts, (loaded with { AutoRetryAttempts = null }).EffectiveRetryAttempts);
    }

    [Fact]
    public async Task Concurrent_saves_leave_a_valid_file()
    {
        var ids = new[] { "campbell", "campbell-light", "monokai", "one-half-dark" };

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => _store.SaveAsync(new UserSettings(ids[i % ids.Length]), Ct)));

        Assert.Contains((await _store.LoadAsync(Ct)).ThemeId, ids);
        Assert.Single(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task Cancelled_save_does_not_touch_the_file()
    {
        await _store.SaveAsync(new UserSettings("monokai"), Ct);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync(new UserSettings("campbell"), cts.Token));

        Assert.Equal("monokai", (await _store.LoadAsync(Ct)).ThemeId);
    }

    [Fact]
    public void Constructor_rejects_empty_folder()
    {
        Assert.Throws<ArgumentException>(() => new JsonSettingsStore(" "));
    }
}
