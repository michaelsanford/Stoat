namespace Stoat.Core.Settings;

/// <summary>Platform folders where Stoat keeps per-user state. Connection metadata and settings only, never secrets.</summary>
public static class AppPaths
{
    /// <summary>Folder name used on Windows and macOS.</summary>
    public const string AppName = "Stoat";

    /// <summary>Folder name used on Linux, following XDG convention.</summary>
    public const string XdgAppName = "stoat";

    /// <summary>The per-user configuration folder for the current platform. Not created by this call.</summary>
    public static string ConfigDirectory => Resolve(
        CurrentPlatform,
        Environment.GetEnvironmentVariable,
        Environment.GetFolderPath);

    /// <summary>
    /// The per-user log folder: machine-local, never roamed. Logs hold no secrets, SQL text or result data.
    /// Not created by this call.
    /// </summary>
    public static string LogDirectory => ResolveLogs(
        CurrentPlatform,
        Environment.GetEnvironmentVariable,
        Environment.GetFolderPath);

    /// <summary>Resolves the log folder for a platform; the lookups are injectable for tests.</summary>
    internal static string ResolveLogs(
        HostPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(getFolderPath);
        var home = getFolderPath(Environment.SpecialFolder.UserProfile);
        switch (platform)
        {
            case HostPlatform.Windows:
                var localAppData = getEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    localAppData = getFolderPath(Environment.SpecialFolder.LocalApplicationData);
                }

                return Path.Combine(localAppData, AppName, "Logs");
            case HostPlatform.MacOS:
                return Path.Combine(home, "Library", "Logs", AppName);
            default:
                var xdg = getEnvironmentVariable("XDG_STATE_HOME");
                var root = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg) ? xdg : Path.Combine(home, ".local", "state");
                return Path.Combine(root, XdgAppName, "logs");
        }
    }

    /// <summary>
    /// The per-user crash report folder, inside the log folder: machine-local, never roamed. Reports hold no SQL,
    /// result data, credentials or connection details. Not created by this call.
    /// </summary>
    public static string CrashDirectory => ResolveCrashes(
        CurrentPlatform,
        Environment.GetEnvironmentVariable,
        Environment.GetFolderPath);

    /// <summary>Resolves the crash report folder for a platform; the lookups are injectable for tests.</summary>
    internal static string ResolveCrashes(
        HostPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath) =>
        Path.Combine(ResolveLogs(platform, getEnvironmentVariable, getFolderPath), "crashes");

    /// <summary>
    /// The per-user query history folder: machine-local data, never roamed. History holds statement text (with
    /// credential-looking content masked) and outcomes, never result data. Not created by this call.
    /// </summary>
    public static string HistoryDirectory => ResolveHistory(
        CurrentPlatform,
        Environment.GetEnvironmentVariable,
        Environment.GetFolderPath);

    /// <summary>Resolves the history folder for a platform; the lookups are injectable for tests.</summary>
    internal static string ResolveHistory(
        HostPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(getFolderPath);
        var home = getFolderPath(Environment.SpecialFolder.UserProfile);
        switch (platform)
        {
            case HostPlatform.Windows:
                var localAppData = getEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    localAppData = getFolderPath(Environment.SpecialFolder.LocalApplicationData);
                }

                return Path.Combine(localAppData, AppName, "History");
            case HostPlatform.MacOS:
                return Path.Combine(home, "Library", "Application Support", AppName, "History");
            default:
                var xdg = getEnvironmentVariable("XDG_DATA_HOME");
                var root = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg) ? xdg : Path.Combine(home, ".local", "share");
                return Path.Combine(root, XdgAppName, "history");
        }
    }

    internal static HostPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? HostPlatform.Windows
        : OperatingSystem.IsMacOS() ? HostPlatform.MacOS
        : HostPlatform.Linux;

    /// <summary>Resolves the configuration folder for a platform; the lookups are injectable for tests.</summary>
    internal static string Resolve(
        HostPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(getFolderPath);
        var home = getFolderPath(Environment.SpecialFolder.UserProfile);
        switch (platform)
        {
            case HostPlatform.Windows:
                var appData = getEnvironmentVariable("APPDATA");
                if (string.IsNullOrWhiteSpace(appData))
                {
                    appData = getFolderPath(Environment.SpecialFolder.ApplicationData);
                }

                return Path.Combine(appData, AppName);
            case HostPlatform.MacOS:
                return Path.Combine(home, "Library", "Application Support", AppName);
            default:
                // The XDG base directory spec says relative values must be ignored.
                var xdg = getEnvironmentVariable("XDG_CONFIG_HOME");
                var root = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg) ? xdg : Path.Combine(home, ".config");
                return Path.Combine(root, XdgAppName);
        }
    }
}

/// <summary>Desktop platforms with distinct folder conventions.</summary>
internal enum HostPlatform
{
    Windows,
    MacOS,
    Linux,
}
