namespace Stoat.Core.Settings;

/// <summary>A settings store that keeps values in memory only; for design-time hosts and tests.</summary>
public sealed class InMemorySettingsStore(UserSettings? initial = null) : ISettingsStore
{
    private UserSettings _settings = initial ?? UserSettings.Default;

    public Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref _settings));
    }

    public Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _settings, settings);
        return Task.CompletedTask;
    }
}
