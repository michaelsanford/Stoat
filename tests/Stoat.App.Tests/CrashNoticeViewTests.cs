using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stoat.App.Themes;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

public sealed class CrashNoticeViewTests
{
    [AvaloniaFact]
    public void Banner_is_hidden_without_an_unseen_report()
    {
        var (window, h) = ShowHarness(StoatThemes.Default);
        using (h)
        {
            try
            {
                Pump(h.Main.Crash.LoadAsync());
                Assert.False(Find<Control>(window, "CrashNotice").IsVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Banner_shows_an_unseen_report_with_four_named_reachable_actions_and_dismiss_hides_it()
    {
        var (window, h) = ShowHarness(StoatThemes.Default, configure: h => h.Crashes.Add());
        using (h)
        {
            try
            {
                Pump(h.Main.Crash.LoadAsync());
                Dispatcher.UIThread.RunJobs();

                var notice = Find<Control>(window, "CrashNotice");
                Assert.True(notice.IsEffectivelyVisible);
                Assert.True(Find<Control>(window, "StatusBar").IsEffectivelyVisible);
                Assert.True(notice.Bounds.Height > 0);

                var view = Assert.IsType<Views.CrashNoticeView>(notice);
                Assert.Equal("Stoat closed unexpectedly", Find<TextBlock>(view, "CrashLeadText").Text);
                foreach (var (name, label) in new[]
                {
                    ("OpenCrashFolderButton", "Open crash reports folder"),
                    ("CopyCrashReportButton", "Copy crash report"),
                    ("ReportOnGitHubButton", "Report on GitHub"),
                    ("DismissCrashButton", "Dismiss crash notice"),
                })
                {
                    var button = Find<Button>(view, name);
                    Assert.Equal(label, AutomationProperties.GetName(button));
                    Assert.True(button.IsEffectivelyVisible, name);
                    Assert.True(button.Focusable && button.IsTabStop, $"{name} is not keyboard reachable");
                }

                Find<Button>(view, "DismissCrashButton").Command!.Execute(null);
                PumpUntil(() => h.Crashes.MarkSeenCalls > 0);
                Assert.False(notice.IsVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }
}
