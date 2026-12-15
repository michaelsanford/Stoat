using System.Diagnostics;
using Stoat.Core.Settings;

namespace Stoat.App.Services;

/// <summary>
/// The one in-memory copy of <see cref="UserSettings"/>. Every preference (theme, hidden profiles) is changed through
/// <see cref="Update"/>, so one setting never overwrites another with a stale copy. Saves run in order on the thread
/// pool; the UI thread never waits on disk.
/// </summary>
/// <remarks>
/// If the saved settings could not be read (<see cref="MarkLoadFailed"/>), changes still apply for the session, but a
/// save first reads the file again and applies this session's changes on top of what it holds; while it stays
/// unreadable nothing is written, so a locked file is never replaced by defaults.
/// </remarks>
public sealed class SettingsService
{
    private readonly ISettingsStore _store;
    private readonly Lock _saveLock = new();
    private readonly List<Func<UserSettings, UserSettings>> _changesSinceFailedLoad = [];
    private bool _loadFailed;

    // After a failed load, the settings read back later: every save is this session's changes applied to it.
    private UserSettings? _savedBase;
    private bool _hasUpdates;
    private bool _saving;
    private UserSettings? _pendingSave;
    private Task _saveLoop = Task.CompletedTask;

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

    /// <summary>Adopts settings read from disk without saving them again, unless the user already updated settings in this session.</summary>
    public void Initialize(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_saveLock)
        {
            if (_hasUpdates)
            {
                return;
            }

            Current = settings;
        }

        Changed?.Invoke(this, settings);
    }

    /// <summary>
    /// Records that the saved settings could not be read: <see cref="Current"/> keeps its defaults for the session, and
    /// saves re-read the file before writing (see the remarks).
    /// </summary>
    public void MarkLoadFailed()
    {
        lock (_saveLock)
        {
            if (!_hasUpdates)
            {
                _loadFailed = true;
            }
        }
    }

    /// <summary>Applies <paramref name="change"/> to the current settings and saves the result in the background.</summary>
    public void Update(Func<UserSettings, UserSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        UserSettings next;
        lock (_saveLock)
        {
            next = change(Current);
            if (Equals(next, Current))
            {
                return;
            }

            _hasUpdates = true;
            Current = next;
            _pendingSave = next;
            if (_loadFailed)
            {
                _changesSinceFailedLoad.Add(change);
            }

            if (!_saving)
            {
                _saving = true;
                _saveLoop = Task.Run(DrainSavesAsync);
            }
        }

        Changed?.Invoke(this, next);
    }

    /// <summary>Completes when every save requested so far has finished.</summary>
    public Task WhenSavedAsync()
    {
        lock (_saveLock)
        {
            return _saveLoop;
        }
    }

    private async Task DrainSavesAsync()
    {
        while (true)
        {
            UserSettings? next;
            lock (_saveLock)
            {
                next = _pendingSave;
                _pendingSave = null;
                if (next is null)
                {
                    _saving = false;
                    return;
                }
            }

            if (await MergeWithSavedAsync(next).ConfigureAwait(false) is { } merged)
            {
                await SaveAsync(merged).ConfigureAwait(false);
            }
        }
    }

    // After a failed load: what to write, or null to write nothing. Reads the file again (once it reads, that copy is
    // kept) and applies every change of this session on top of it, so settings the user did not touch keep their saved
    // values. Current stays as the session sees it; the merged values apply from the next start.
    private async Task<UserSettings?> MergeWithSavedAsync(UserSettings next)
    {
        UserSettings? saved;
        lock (_saveLock)
        {
            if (!_loadFailed)
            {
                return next;
            }

            saved = _savedBase;
        }

        if (saved is null)
        {
            try
            {
                saved = await _store.LoadAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Settings are still unreadable; this change applies for this session only: {0}", ex.GetType().Name);
                return null;
            }
        }

        lock (_saveLock)
        {
            _savedBase = saved;
            return _changesSinceFailedLoad.Aggregate(saved, (settings, change) => change(settings));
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
