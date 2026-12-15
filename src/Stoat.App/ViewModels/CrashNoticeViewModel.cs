using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Diagnostics;

namespace Stoat.App.ViewModels;

/// <summary>
/// The "Stoat closed unexpectedly" banner shown on the start after a crash. Offers the newest unseen report: open its
/// folder, copy it, or open a prefilled GitHub issue the user reviews before submitting. Nothing is sent by Stoat.
/// Any action, or Dismiss, marks the reports seen so the banner does not come back for them.
/// </summary>
public sealed partial class CrashNoticeViewModel : ObservableObject
{
    private readonly ICrashReportStore _store;
    private readonly ITextClipboard _clipboard;
    private readonly IBrowserLauncher _browser;
    private readonly IFolderLauncher _folders;

    public CrashNoticeViewModel(ICrashReportStore store, ITextClipboard clipboard, IBrowserLauncher browser, IFolderLauncher folders)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(folders);
        _store = store;
        _clipboard = clipboard;
        _browser = browser;
        _folders = folders;
    }

    /// <summary>The report on offer: the newest unseen fatal one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    public partial CrashReportFile? Report { get; private set; }

    [ObservableProperty]
    public partial bool IsVisible { get; private set; }

    /// <summary>How many unseen reports there were when the banner was loaded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    public partial int UnseenCount { get; private set; }

    [ObservableProperty]
    public partial string CopyLabel { get; private set; } = "Copy report";

    /// <summary>Set when the platform refused to open the browser or the folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    public partial string? ActionError { get; private set; }

    public bool HasActionError => ActionError is not null;

    public static string Lead => "Stoat closed unexpectedly";

    public string Detail
    {
        get
        {
            if (Report is null)
            {
                return string.Empty;
            }

            var more = UnseenCount > 1
                ? string.Create(CultureInfo.InvariantCulture, $" ({UnseenCount} reports since you last looked)")
                : string.Empty;
            return $"A crash report with no SQL, results or credentials was saved on this computer{more}. Nothing was sent.";
        }
    }

    /// <summary>Looks for unseen reports off the UI thread; shows the banner when there is one.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var unseen = await Task.Run(_store.FindUnseen).ConfigureAwait(true);
            UnseenCount = unseen.Count;
            Report = unseen.Count > 0 ? unseen[0] : null;
            IsVisible = Report is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceWarning("Could not scan crash reports: {0}", ex.GetType().Name);
            UnseenCount = 0;
            Report = null;
            IsVisible = false;
        }
    }

    /// <summary>Opens the crash reports folder without touching the banner; for the command palette.</summary>
    public async Task<bool> OpenFolderOnlyAsync()
    {
        var opened = false;
        try
        {
            opened = await _folders.OpenAsync(_store.Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            opened = false;
        }

        ActionError = opened ? null : "Could not open the folder. It is " + _store.Directory;
        return opened;
    }

    [RelayCommand]
    private async Task OpenFolder()
    {
        await MarkSeenAsync();
        await OpenFolderOnlyAsync();
    }

    [RelayCommand]
    private async Task CopyReport()
    {
        if (Report is not { } report)
        {
            return;
        }

        await MarkSeenAsync();
        CopyLabel = await _clipboard.SetTextAsync(report.Text) ? "Copied" : "Copy failed";
        _ = TransientText.RevertAfterAsync(TimeProvider.System, () =>
        {
            if (CopyLabel is "Copied" or "Copy failed")
            {
                CopyLabel = "Copy report";
            }
        });
    }

    [RelayCommand]
    private async Task ReportOnGitHub()
    {
        if (Report is not { } report)
        {
            return;
        }

        await MarkSeenAsync();
        var uri = GitHubIssueLink.ForReport(report.Summary, report.Text, report.FileName);
        var opened = false;
        try
        {
            opened = await _browser.OpenAsync(uri);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            opened = false;
        }

        ActionError = opened ? null : "Could not open the browser. Copy the report and open an issue yourself.";
    }

    [RelayCommand]
    private async Task Dismiss()
    {
        IsVisible = false;
        await MarkSeenAsync();
    }

    private async Task MarkSeenAsync()
    {
        try
        {
            await Task.Run(_store.MarkSeen).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not mark crash reports seen: {0}", ex.GetType().Name);
        }
    }
}
