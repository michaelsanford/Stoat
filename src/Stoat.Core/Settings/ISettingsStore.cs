namespace Stoat.Core.Settings;

/// <summary>Loads and saves <see cref="UserSettings"/>.</summary>
public interface ISettingsStore
{
    /// <summary>Reads settings; returns <see cref="UserSettings.Default"/> when the file is missing or unreadable.</summary>
    Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes settings atomically.</summary>
    Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default);
}
