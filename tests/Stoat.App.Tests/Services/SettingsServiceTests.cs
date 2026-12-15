using Stoat.App.Services;
using Stoat.Core.Settings;

namespace Stoat.App.Tests.Services;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task Initialize_does_not_overwrite_updates_made_during_startup()
    {
        var store = new RecordingSettingsStore();
        var service = new SettingsService(store);
        var events = new List<UserSettings>();
        service.Changed += (_, s) => events.Add(s);

        service.Update(s => s with { ThemeId = "monokai" });
        service.Initialize(UserSettings.Default with { ThemeId = "campbell-light" });
        await service.WhenSavedAsync();

        Assert.Equal("monokai", service.Current.ThemeId);
        Assert.Single(events);
        Assert.Equal("monokai", Assert.Single(store.Saved).ThemeId);
    }

    [Fact]
    public async Task NoOp_update_does_not_fire_changed_or_save_and_save_errors_are_swallowed()
    {
        var store = new RecordingSettingsStore { SaveError = new IOException("disk full") };
        var service = new SettingsService(store);
        var events = 0;
        service.Changed += (_, _) => events++;

        service.Update(s => s);
        await service.WhenSavedAsync();
        Assert.Equal(0, events);
        Assert.Empty(store.Saved);

        service.Update(s => s with { ResultsPageSize = 500 });
        await service.WhenSavedAsync();

        Assert.Equal(500, service.Current.ResultsPageSize);
        Assert.Equal(1, events);
    }

    [Fact]
    public async Task Rapid_updates_coalesce_and_persist_final_state()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingSettingsStore(gate);
        var service = new SettingsService(store);

        service.Update(s => s with { ResultsPageSize = 50 });
        service.Update(s => s with { ResultsPageSize = 100 });
        service.Update(s => s with { ResultsPageSize = 200 });
        gate.SetResult();

        await service.WhenSavedAsync();

        Assert.Equal(200, service.Current.ResultsPageSize);
        Assert.Equal(200, store.Saved[^1].ResultsPageSize);
    }

    [Fact]
    public async Task After_a_failed_load_nothing_is_saved_until_the_file_reads_and_then_only_this_sessions_changes_apply()
    {
        var store = new RecordingSettingsStore
        {
            LoadError = new IOException("locked"),
            OnDisk = UserSettings.Default with { ThemeId = "monokai", HiddenProfiles = ["old"], ResultsPageSize = 500 },
        };
        var service = new SettingsService(store);
        service.MarkLoadFailed();

        service.Update(s => s with { HiddenProfiles = ["acme-sandbox"] });
        await service.WhenSavedAsync();
        Assert.Empty(store.Saved);
        Assert.Equal(["acme-sandbox"], service.Current.HiddenProfiles);

        store.LoadError = null;
        service.Update(s => s with { AutoRetryConflicts = true });
        await service.WhenSavedAsync();

        var saved = Assert.Single(store.Saved);
        Assert.Equal("monokai", saved.ThemeId);
        Assert.Equal(500, saved.ResultsPageSize);
        Assert.Equal(["acme-sandbox"], saved.HiddenProfiles);
        Assert.True(saved.AutoRetryConflicts);

        // Later saves keep building on what was read back, not on the session's defaults.
        service.Update(s => s with { ResultsPageSize = 25 });
        await service.WhenSavedAsync();
        Assert.Equal("monokai", store.Saved[^1].ThemeId);
        Assert.Equal(25, store.Saved[^1].ResultsPageSize);
    }

    private sealed class RecordingSettingsStore(TaskCompletionSource? firstSaveGate = null) : ISettingsStore
    {
        private TaskCompletionSource? _firstSaveGate = firstSaveGate;

        public List<UserSettings> Saved { get; } = [];

        public Exception? SaveError { get; set; }

        public Exception? LoadError { get; set; }

        public UserSettings OnDisk { get; set; } = UserSettings.Default;

        public Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            LoadError is { } error ? Task.FromException<UserSettings>(error) : Task.FromResult(OnDisk);

        public async Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _firstSaveGate, null) is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (SaveError is { } error)
            {
                throw error;
            }

            Saved.Add(settings);
        }
    }
}
