using Stoat.Core.Settings;

namespace Stoat.Core.Tests;

public sealed class AppPathsTests
{
    private static readonly string Home = Path.Combine(Path.GetTempPath(), "home");

    private static string Folder(Environment.SpecialFolder folder) => folder switch
    {
        Environment.SpecialFolder.UserProfile => Home,
        Environment.SpecialFolder.ApplicationData => Path.Combine(Home, "AppData", "Roaming"),
        Environment.SpecialFolder.LocalApplicationData => Path.Combine(Home, "AppData", "Local"),
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    };

    private static Func<string, string?> Env(params (string Key, string Value)[] vars) =>
        key => vars.FirstOrDefault(v => v.Key == key).Value;

    [Fact]
    public void Windows_uses_appdata()
    {
        var appData = Path.Combine(Home, "Roaming");
        var path = AppPaths.Resolve(HostPlatform.Windows, Env(("APPDATA", appData)), Folder);
        Assert.Equal(Path.Combine(appData, "Stoat"), path);
    }

    [Fact]
    public void Windows_without_appdata_variable_uses_known_folder()
    {
        var path = AppPaths.Resolve(HostPlatform.Windows, Env(), Folder);
        Assert.Equal(Path.Combine(Home, "AppData", "Roaming", "Stoat"), path);
    }

    [Fact]
    public void MacOS_uses_application_support()
    {
        var path = AppPaths.Resolve(HostPlatform.MacOS, Env(), Folder);
        Assert.Equal(Path.Combine(Home, "Library", "Application Support", "Stoat"), path);
    }

    [Fact]
    public void Linux_uses_xdg_config_home_when_absolute()
    {
        var xdg = Path.Combine(Home, "xdg");
        var path = AppPaths.Resolve(HostPlatform.Linux, Env(("XDG_CONFIG_HOME", xdg)), Folder);
        Assert.Equal(Path.Combine(xdg, "stoat"), path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/config")]
    public void Linux_falls_back_to_dot_config(string? xdg)
    {
        var path = AppPaths.Resolve(HostPlatform.Linux, xdg is null ? Env() : Env(("XDG_CONFIG_HOME", xdg)), Folder);
        Assert.Equal(Path.Combine(Home, ".config", "stoat"), path);
    }

    [Fact]
    public void Windows_logs_use_local_appdata()
    {
        var local = Path.Combine(Home, "Local");
        Assert.Equal(Path.Combine(local, "Stoat", "Logs"), AppPaths.ResolveLogs(HostPlatform.Windows, Env(("LOCALAPPDATA", local)), Folder));
        Assert.Equal(Path.Combine(Home, "AppData", "Local", "Stoat", "Logs"), AppPaths.ResolveLogs(HostPlatform.Windows, Env(), Folder));
    }

    [Fact]
    public void MacOS_logs_use_library_logs() =>
        Assert.Equal(Path.Combine(Home, "Library", "Logs", "Stoat"), AppPaths.ResolveLogs(HostPlatform.MacOS, Env(), Folder));

    [Theory]
    [InlineData(null)]
    [InlineData("relative/state")]
    public void Linux_logs_fall_back_to_local_state(string? xdg) =>
        Assert.Equal(
            Path.Combine(Home, ".local", "state", "stoat", "logs"),
            AppPaths.ResolveLogs(HostPlatform.Linux, xdg is null ? Env() : Env(("XDG_STATE_HOME", xdg)), Folder));

    [Fact]
    public void Linux_logs_use_xdg_state_home_when_absolute()
    {
        var xdg = Path.Combine(Home, "state");
        Assert.Equal(Path.Combine(xdg, "stoat", "logs"), AppPaths.ResolveLogs(HostPlatform.Linux, Env(("XDG_STATE_HOME", xdg)), Folder));
    }

    [Fact]
    public void Windows_crashes_sit_inside_the_log_folder()
    {
        var local = Path.Combine(Home, "Local");
        Assert.Equal(Path.Combine(local, "Stoat", "Logs", "crashes"), AppPaths.ResolveCrashes(HostPlatform.Windows, Env(("LOCALAPPDATA", local)), Folder));
    }

    [Fact]
    public void MacOS_crashes_sit_inside_library_logs() =>
        Assert.Equal(Path.Combine(Home, "Library", "Logs", "Stoat", "crashes"), AppPaths.ResolveCrashes(HostPlatform.MacOS, Env(), Folder));

    [Theory]
    [InlineData(null)]
    [InlineData("relative/state")]
    public void Linux_crashes_fall_back_to_local_state(string? xdg) =>
        Assert.Equal(
            Path.Combine(Home, ".local", "state", "stoat", "logs", "crashes"),
            AppPaths.ResolveCrashes(HostPlatform.Linux, xdg is null ? Env() : Env(("XDG_STATE_HOME", xdg)), Folder));

    [Fact]
    public void Current_platform_crash_folder_is_inside_the_log_folder() =>
        Assert.Equal(Path.Combine(AppPaths.LogDirectory, "crashes"), AppPaths.CrashDirectory);

    [Fact]
    public void Windows_history_uses_local_appdata()
    {
        var local = Path.Combine(Home, "Local");
        Assert.Equal(Path.Combine(local, "Stoat", "History"), AppPaths.ResolveHistory(HostPlatform.Windows, Env(("LOCALAPPDATA", local)), Folder));
        Assert.Equal(Path.Combine(Home, "AppData", "Local", "Stoat", "History"), AppPaths.ResolveHistory(HostPlatform.Windows, Env(), Folder));
    }

    [Fact]
    public void MacOS_history_uses_application_support() =>
        Assert.Equal(
            Path.Combine(Home, "Library", "Application Support", "Stoat", "History"),
            AppPaths.ResolveHistory(HostPlatform.MacOS, Env(), Folder));

    [Fact]
    public void Linux_history_uses_xdg_data_home_when_absolute()
    {
        var xdg = Path.Combine(Home, "data");
        Assert.Equal(Path.Combine(xdg, "stoat", "history"), AppPaths.ResolveHistory(HostPlatform.Linux, Env(("XDG_DATA_HOME", xdg)), Folder));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/data")]
    public void Linux_history_falls_back_to_local_share(string? xdg) =>
        Assert.Equal(
            Path.Combine(Home, ".local", "share", "stoat", "history"),
            AppPaths.ResolveHistory(HostPlatform.Linux, xdg is null ? Env() : Env(("XDG_DATA_HOME", xdg)), Folder));

    [Fact]
    public void Current_platform_history_folder_ends_with_history() =>
        Assert.Equal(OperatingSystem.IsLinux() ? "history" : "History", Path.GetFileName(AppPaths.HistoryDirectory));

    [Fact]
    public void Current_platform_folder_ends_with_app_name()
    {
        var name = Path.GetFileName(AppPaths.ConfigDirectory);
        Assert.Equal(OperatingSystem.IsLinux() ? "stoat" : "Stoat", name);
    }
}
