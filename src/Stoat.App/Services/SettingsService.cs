using System.Diagnostics;
using Stoat.Core.Settings;

namespace Stoat.App.Services;

/// <summary>
/// The one in-memory copy of <see cref="UserSettings"/>. Every preference (theme, hidden profiles) is changed through
/// <see cref="Update"/>, so one setting never overwrites another with a stale copy. Saves run in order on the thread
/// pool; the UI thread never waits on disk.
/// </summary>
public sealed class SettingsService
{
    private readonly ISettingsStore _store;
    private readonly Lock _saveLock = new();
    private Task _saves = Task.CompletedTask;

    public SettingsService(ISettingsStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>The settings in effect.</summary>
    public UserSettings Current { get; private set; } = UserSettings.Default;

    /// <summary>Raised on the caller's thread after <see cref="Initialize"/> or <see cref="Update"/>.</summary>
    public event EventHandler<UserSettings>? Changed;

    /// <summary>Reads the saved settings without adopting them; pass the result to <see cref="Initialize"/>.</summary>
    public Task<UserSettings> ReadAsync(CancellationToken cancellationToken = default) => _store.LoadAsync(cancellationToken);

    /// <summary>Adopts settings read from disk without saving them again.</summary>
    public void Initialize(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Current = settings;
        Changed?.Invoke(this, settings);
    }

    /// <summary>Applies <paramref name="change"/> to the current settings and saves the result in the background.</summary>
    public void Update(Func<UserSettings, UserSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var next = change(Current);
        if (Equals(next, Current))
        {
            return;
        }

        Current = next;
        Persist(next);
        Changed?.Invoke(this, next);
    }

    /// <summary>Completes when every save requested so far has finished.</summary>
    public Task WhenSavedAsync()
    {
        lock (_saveLock)
        {
            return _saves;
        }
    }

    private void Persist(UserSettings settings)
    {
        lock (_saveLock)
        {
            _saves = _saves.ContinueWith(
                _ => SaveAsync(settings),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private async Task SaveAsync(UserSettings settings)
    {
        try
        {
            await _store.SaveAsync(settings).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The change still applies for this session; only persistence failed.
            Trace.TraceWarning("Could not save settings: {0}", ex.GetType().Name);
        }
    }
}
