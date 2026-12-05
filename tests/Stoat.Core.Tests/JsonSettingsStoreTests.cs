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
    public async Task Unknown_properties_and_comments_are_tolerated()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, "{\n  // chosen in the status bar\n  \"themeId\": \"monokai\",\n  \"later\": true,\n}", Ct);

        Assert.Equal("monokai", (await _store.LoadAsync(Ct)).ThemeId);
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
