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

    private sealed class RecordingSettingsStore(TaskCompletionSource? firstSaveGate = null) : ISettingsStore
    {
        private TaskCompletionSource? _firstSaveGate = firstSaveGate;

        public List<UserSettings> Saved { get; } = [];

        public Exception? SaveError { get; set; }

        public Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(UserSettings.Default);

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
