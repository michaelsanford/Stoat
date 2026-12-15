using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Diagnostics;

namespace Stoat.App.Tests.ViewModels;

public sealed class CrashNoticeViewModelTests
{
    private readonly FakeCrashReportStore _store = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly FakeBrowserLauncher _browser = new();
    private readonly FakeFolderLauncher _folders = new();

    private CrashNoticeViewModel Create() => new(_store, _clipboard, _browser, _folders);

    [Fact]
    public async Task Hidden_when_there_is_no_unseen_report()
    {
        var vm = Create();
        await vm.LoadAsync();

        Assert.False(vm.IsVisible);
        Assert.Null(vm.Report);
    }

    [Fact]
    public async Task Offers_the_newest_unseen_report()
    {
        _store.Add("Old");
        var newest = _store.Add("New");
        var vm = Create();

        await vm.LoadAsync();

        Assert.True(vm.IsVisible);
        Assert.Same(newest, vm.Report);
        Assert.Equal(2, vm.UnseenCount);
        Assert.Contains("2 reports", vm.Detail, StringComparison.Ordinal);
        Assert.Contains("Nothing was sent", vm.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("—", vm.Detail, StringComparison.Ordinal);
        Assert.Equal("Stoat closed unexpectedly", CrashNoticeViewModel.Lead);
    }

    [Fact]
    public async Task Copy_puts_the_report_on_the_clipboard_and_marks_it_seen()
    {
        var report = _store.Add(text: "Stoat crash report\nKind: Fatal\nSummary: X\n");
        var vm = Create();
        await vm.LoadAsync();

        await vm.CopyReportCommand.ExecuteAsync(null);

        Assert.Equal(report.Text, _clipboard.Text);
        Assert.Equal("Copied", vm.CopyLabel);
        Assert.True(vm.IsVisible);
        Assert.Empty(_store.FindUnseen());
    }

    [Fact]
    public async Task A_failed_copy_says_so()
    {
        _store.Add(text: "Stoat crash report\n");
        _clipboard.Fails = true;
        var vm = Create();
        await vm.LoadAsync();

        await vm.CopyReportCommand.ExecuteAsync(null);

        Assert.Equal("Copy failed", vm.CopyLabel);
    }

    [Fact]
    public async Task Report_on_github_opens_a_prefilled_issue_and_marks_it_seen()
    {
        _store.Add("System.InvalidOperationException in Stoat.App.Sample.Run");
        var vm = Create();
        await vm.LoadAsync();

        await vm.ReportOnGitHubCommand.ExecuteAsync(null);

        var uri = Assert.Single(_browser.Opened);
        Assert.StartsWith(GitHubIssueLink.NewIssueUrl + "?title=Crash%3A%20System.InvalidOperationException", uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("&body=", uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.False(vm.HasActionError);
        Assert.Equal(1, _store.MarkSeenCalls);
    }

    [Fact]
    public async Task Browser_failure_is_shown()
    {
        _store.Add();
        _browser.Result = false;
        var vm = Create();
        await vm.LoadAsync();

        await vm.ReportOnGitHubCommand.ExecuteAsync(null);

        Assert.True(vm.HasActionError);
        Assert.Contains("Copy the report", vm.ActionError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_folder_opens_the_store_folder_and_marks_it_seen()
    {
        _store.Add();
        var vm = Create();
        await vm.LoadAsync();

        await vm.OpenFolderCommand.ExecuteAsync(null);

        Assert.Equal([_store.Directory], _folders.Opened);
        Assert.Empty(_store.FindUnseen());
    }

    [Fact]
    public async Task Dismiss_hides_the_banner_and_marks_it_seen()
    {
        _store.Add();
        var vm = Create();
        await vm.LoadAsync();

        await vm.DismissCommand.ExecuteAsync(null);

        Assert.False(vm.IsVisible);
        Assert.Empty(_store.FindUnseen());

        var again = Create();
        await again.LoadAsync();
        Assert.False(again.IsVisible);
    }

    [Fact]
    public async Task Palette_command_opens_the_crash_folder_without_marking_anything_seen()
    {
        var ui = new QueueDispatcher();
        using var h = new TestHarness(ui);
        h.Crashes.Add();
        await h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        ui.Drain();

        h.Main.OpenCommandPaletteCommand.Execute(null);
        h.Main.Palette.Query = "crash reports";
        h.Main.Palette.Activate();

        Assert.Equal([h.Crashes.Directory], h.Folders.Opened);
        Assert.Equal(0, h.Crashes.MarkSeenCalls);
    }

    [Fact]
    public async Task Store_and_launcher_io_errors_degrade_safely()
    {
        var failingStore = new FailingCrashReportStore();
        var failingFolders = new FailingFolderLauncher();
        var failingBrowser = new FailingBrowserLauncher();
        var vm = new CrashNoticeViewModel(failingStore, _clipboard, failingBrowser, failingFolders);

        // LoadAsync swallows IOException from FindUnseen.
        await vm.LoadAsync();
        Assert.False(vm.IsVisible);

        // Now surface a report, then fail MarkSeen, OpenFolder, and ReportOnGitHub.
        failingStore.Report = new CrashReportFile("crash-1.txt", CrashKind.Fatal, "Boom", "Stoat crash report\nKind: Fatal\nSummary: Boom\n");
        await vm.LoadAsync();
        Assert.True(vm.IsVisible);

        await vm.OpenFolderCommand.ExecuteAsync(null);
        Assert.True(vm.HasActionError);

        await vm.ReportOnGitHubCommand.ExecuteAsync(null);
        Assert.True(vm.HasActionError);
        Assert.Contains("Copy the report", vm.ActionError, StringComparison.Ordinal);
    }

    private sealed class FailingCrashReportStore : ICrashReportStore
    {
        public string Directory => "failing-dir";

        public CrashReportFile? Report { get; set; }

        public string? Write(CrashReport report) => null;

        public IReadOnlyList<CrashReportFile> FindUnseen() =>
            Report is { } r ? [r] : throw new IOException("disk error");

        public void MarkSeen() => throw new UnauthorizedAccessException("read-only");
    }

    private sealed class FailingFolderLauncher : Stoat.App.Services.IFolderLauncher
    {
        public Task<bool> OpenAsync(string path) => throw new IOException("cannot open");
    }

    private sealed class FailingBrowserLauncher : Stoat.App.Services.IBrowserLauncher
    {
        public Task<bool> OpenAsync(Uri uri) => throw new InvalidOperationException("no browser");
    }
}
