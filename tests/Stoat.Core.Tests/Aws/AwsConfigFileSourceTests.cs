using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Aws;

namespace Stoat.Core.Tests.Aws;

public sealed class AwsConfigFileSourceTests : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan WatchTimeout = TimeSpan.FromSeconds(15);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();

    public AwsConfigFileSourceTests()
    {
        Directory.CreateDirectory(_dir.Path);
        Paths = new AwsConfigFilePaths(Path.Join(_dir.Path, "config"), Path.Join(_dir.Path, "credentials"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AwsConfigFilePaths Paths { get; }

    public void Dispose() => _dir.Dispose();

    /// <summary>A source driven only by <see cref="AwsConfigFileSource.NotifyFileSystemEvent"/> and the fake clock.</summary>
    private AwsConfigFileSource CreateUnwatched() => new(Paths, _time, Debounce, watch: false);

    private Task WriteConfigAsync(string text) => File.WriteAllTextAsync(Paths.ConfigFile, text, Ct);

    private static string ProfileConfig(params string[] names) =>
        string.Join('\n', names.Select(n => $"[profile {n}]\nregion = ca-central-1"));

    [Fact]
    public async Task Starts_empty_with_paths_and_missing_files_do_not_raise_changed()
    {
        using var source = CreateUnwatched();
        var raised = 0;
        source.Changed += (_, _) => raised++;

        Assert.Empty(source.Current.Profiles);
        Assert.Equal(Paths.ConfigFile, source.Current.ConfigFilePath);
        Assert.Equal(Paths.CredentialsFile, source.Current.CredentialsFilePath);

        var snapshot = await source.ReloadAsync(Ct);

        Assert.Empty(snapshot.Profiles);
        Assert.Empty(snapshot.Diagnostics);
        Assert.Equal(0, raised);
        Assert.Equal(1, source.ReloadCount);
    }

    [Fact]
    public async Task Initial_load_reads_both_files_and_raises_changed()
    {
        await WriteConfigAsync("[default]\nregion = us-east-1\n[profile dev]\ncredential_process = tool");
        await File.WriteAllTextAsync(Paths.CredentialsFile, "[ci]\naws_access_key_id = AKIAFAKE\naws_secret_access_key = fakeSecret123", Ct);
        using var source = CreateUnwatched();
        AwsConfigSnapshot? raised = null;
        source.Changed += (_, s) => raised = s;

        var snapshot = await source.ReloadAsync(Ct);

        Assert.Equal(["default", "ci", "dev"], snapshot.Profiles.Select(p => p.Name));
        Assert.Same(snapshot, raised);
        Assert.Same(snapshot, source.Current);
        Assert.Equal(AuthKind.Keys, snapshot.Find("ci")!.Auth);
        Assert.DoesNotContain("fakeSecret123", snapshot.Find("ci")!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reload_raises_changed_only_when_content_differs()
    {
        await WriteConfigAsync(ProfileConfig("a"));
        using var source = CreateUnwatched();
        var events = new List<AwsConfigSnapshot>();
        source.Changed += (_, s) => events.Add(s);

        var first = await source.ReloadAsync(Ct);
        var second = await source.ReloadAsync(Ct);
        await WriteConfigAsync(ProfileConfig("a", "b"));
        var third = await source.ReloadAsync(Ct);

        Assert.Same(first, second);
        Assert.Equal(2, events.Count);
        Assert.Equal(["a", "b"], third.Profiles.Select(p => p.Name));
    }

    [Fact]
    public async Task Whitespace_and_comment_edits_do_not_raise_changed()
    {
        await WriteConfigAsync("[profile a]\nregion = x");
        using var source = CreateUnwatched();
        await source.ReloadAsync(Ct);
        var raised = 0;
        source.Changed += (_, _) => raised++;

        await WriteConfigAsync("[profile a]\nregion = x\n\n");
        await source.ReloadAsync(Ct);

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Debounce_collapses_several_writes_into_one_reload_and_event()
    {
        await WriteConfigAsync(ProfileConfig("v1"));
        using var source = CreateUnwatched();
        await source.ReloadAsync(Ct);
        var events = new List<AwsConfigSnapshot>();
        source.Changed += (_, s) => events.Add(s);
        var readsBefore = source.ReloadCount;

        await WriteConfigAsync(ProfileConfig("v2"));
        source.NotifyFileSystemEvent();
        _time.Advance(TimeSpan.FromMilliseconds(100));
        await WriteConfigAsync(ProfileConfig("v3"));
        source.NotifyFileSystemEvent();
        _time.Advance(TimeSpan.FromMilliseconds(100));
        await WriteConfigAsync(ProfileConfig("v4"));
        source.NotifyFileSystemEvent();
        source.NotifyFileSystemEvent();

        _time.Advance(Debounce - TimeSpan.FromMilliseconds(1));
        Assert.Equal(readsBefore, source.ReloadCount);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        await source.LastWatcherReload.WaitAsync(WatchTimeout, Ct);

        Assert.Equal(readsBefore + 1, source.ReloadCount);
        var snapshot = Assert.Single(events);
        Assert.Equal(["v4"], snapshot.Profiles.Select(p => p.Name));
        Assert.Same(snapshot, source.Current);
    }

    [Fact]
    public async Task Debounced_reload_without_content_change_raises_nothing()
    {
        await WriteConfigAsync(ProfileConfig("a"));
        using var source = CreateUnwatched();
        await source.ReloadAsync(Ct);
        var raised = 0;
        source.Changed += (_, _) => raised++;

        source.NotifyFileSystemEvent();
        _time.Advance(Debounce);
        await source.LastWatcherReload.WaitAsync(WatchTimeout, Ct);

        Assert.Equal(2, source.ReloadCount);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Subscriber_exception_does_not_escape_the_watcher_path()
    {
        using var source = CreateUnwatched();
        source.Changed += (_, _) => throw new InvalidOperationException("subscriber failed");
        await WriteConfigAsync(ProfileConfig("a"));

        source.NotifyFileSystemEvent();
        _time.Advance(Debounce);
        await source.LastWatcherReload.WaitAsync(WatchTimeout, Ct);

        Assert.True(source.LastWatcherReload.IsCompletedSuccessfully);
        Assert.Equal(["a"], source.Current.Profiles.Select(p => p.Name));
    }

    [Fact]
    public async Task Unreadable_file_becomes_an_error_diagnostic()
    {
        // A folder where the file should be cannot be opened as a file on any platform.
        Directory.CreateDirectory(Paths.ConfigFile);
        await File.WriteAllTextAsync(Paths.CredentialsFile, "[ci]\nregion = x", Ct);
        using var source = CreateUnwatched();

        var snapshot = await source.ReloadAsync(Ct);

        var error = Assert.Single(snapshot.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(Paths.ConfigFile, error.File);
        Assert.Equal(["ci"], snapshot.Profiles.Select(p => p.Name));
    }

    [Fact]
    public async Task Bom_encoded_file_is_read()
    {
        await File.WriteAllBytesAsync(Paths.ConfigFile, [0xEF, 0xBB, 0xBF, .. "[default]\r\nregion = x\r\n"u8], Ct);
        using var source = CreateUnwatched();

        var snapshot = await source.ReloadAsync(Ct);

        Assert.Equal("x", Assert.Single(snapshot.Profiles).Region);
        Assert.Empty(snapshot.Diagnostics);
    }

    [Fact]
    public async Task Dispose_stops_and_later_calls_are_safe()
    {
        using var source = CreateUnwatched();
        var raised = 0;
        source.Changed += (_, _) => raised++;
        await WriteConfigAsync(ProfileConfig("a"));
        source.NotifyFileSystemEvent();

        source.Dispose();
        source.Dispose();
        source.NotifyFileSystemEvent();
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(0, raised);
        Assert.Equal(0, source.ReloadCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => source.ReloadAsync(Ct));
    }

    [Fact]
    public void Constructor_with_missing_folders_does_not_throw()
    {
        var deep = Path.Join(_dir.Path, "a", "b", "c");
        using var source = new AwsConfigFileSource(Path.Join(deep, "config"), Path.Join(deep, "credentials"), _time, Debounce);

        Assert.Empty(source.Current.Profiles);
    }

    // End-to-end tests with the real file-system watcher and clock. Timing varies by platform, so they wait for the
    // expected snapshot with a generous timeout instead of counting events.
    [Fact]
    public async Task Watcher_picks_up_in_place_write()
    {
        using var source = new AwsConfigFileSource(Paths, TimeProvider.System, TimeSpan.FromMilliseconds(50));
        await source.ReloadAsync(Ct);
        var seen = WaitForProfile(source, "written");

        await WriteConfigAsync(ProfileConfig("written"));

        await seen.WaitAsync(WatchTimeout, Ct);
    }

    [Fact]
    public async Task Watcher_picks_up_save_by_rename()
    {
        await WriteConfigAsync(ProfileConfig("before"));
        using var source = new AwsConfigFileSource(Paths, TimeProvider.System, TimeSpan.FromMilliseconds(50));
        await source.ReloadAsync(Ct);
        var seen = WaitForProfile(source, "after");

        var temp = Path.Join(_dir.Path, "config.tmp~");
        await File.WriteAllTextAsync(temp, ProfileConfig("after"), Ct);
        File.Move(temp, Paths.ConfigFile, overwrite: true);

        await seen.WaitAsync(WatchTimeout, Ct);
    }

    [Fact]
    public async Task Watcher_handles_folder_created_after_start()
    {
        var awsDir = Path.Join(_dir.Path, "home", ".aws");
        var paths = new AwsConfigFilePaths(Path.Join(awsDir, "config"), Path.Join(awsDir, "credentials"));
        using var source = new AwsConfigFileSource(paths, TimeProvider.System, TimeSpan.FromMilliseconds(50));
        await source.ReloadAsync(Ct);
        var seen = WaitForProfile(source, "late");

        Directory.CreateDirectory(awsDir);
        await Task.Delay(200, Ct); // let the folder watcher re-arm on the new folder before the file appears
        await File.WriteAllTextAsync(paths.CredentialsFile, "[late]\nregion = x", Ct);

        await seen.WaitAsync(WatchTimeout, Ct);
    }

    [Fact]
    public async Task Oversized_config_file_becomes_an_error_diagnostic()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(Paths.ConfigFile, new string('x', (4 * 1024 * 1024) + 1), Ct);
        using var source = CreateUnwatched();

        var snapshot = await source.ReloadAsync(Ct);

        var error = Assert.Single(snapshot.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(Paths.ConfigFile, error.File);
    }

    [Fact]
    public async Task Locked_file_retries_then_reports_error_diagnostic()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(Paths.ConfigFile, "[default]\nregion = us-east-1", Ct);
        await using var exclusive = new FileStream(Paths.ConfigFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var source = CreateUnwatched();

        var snapshot = await source.ReloadAsync(Ct);

        var error = Assert.Single(snapshot.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(Paths.ConfigFile, error.File);
    }

    private static Task WaitForProfile(AwsConfigFileSource source, string name)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Changed += (_, s) =>
        {
            if (s.Find(name) is not null)
            {
                tcs.TrySetResult();
            }
        };
        return tcs.Task;
    }
}
