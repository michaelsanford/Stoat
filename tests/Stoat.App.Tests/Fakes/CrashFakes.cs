using Stoat.App.Services;
using Stoat.Core.Diagnostics;

namespace Stoat.App.Tests.Fakes;

/// <summary>Records folders the view model asked to open.</summary>
internal sealed class FakeFolderLauncher : IFolderLauncher
{
    public List<string> Opened { get; } = [];

    public bool Result { get; set; } = true;

    public Task<bool> OpenAsync(string path)
    {
        Opened.Add(path);
        return Task.FromResult(Result);
    }
}

/// <summary>Crash reports in memory. <see cref="Add"/> puts an unseen fatal report on offer.</summary>
internal sealed class FakeCrashReportStore : ICrashReportStore
{
    private readonly Lock _gate = new();
    private readonly List<(CrashReportFile File, bool Seen)> _reports = [];

    public string Directory => Path.Combine("fake", "crashes");

    public int MarkSeenCalls { get; private set; }

    public CrashReportFile Add(string summary = "System.InvalidOperationException in Stoat.App.Sample.Run", string? text = null)
    {
        var name = $"crash-20261205-1400{_reports.Count:00}.txt";
        var file = new CrashReportFile(
            Path.Combine(Directory, name),
            CrashKind.Fatal,
            summary,
            text ?? $"{CrashReportBuilder.Heading}\nKind: Fatal\nSummary: {summary}\n");
        lock (_gate)
        {
            _reports.Add((file, false));
        }

        return file;
    }

    public string? Write(CrashReport report) => null;

    public IReadOnlyList<CrashReportFile> FindUnseen()
    {
        lock (_gate)
        {
            return _reports.Where(r => !r.Seen).Select(r => r.File).Reverse().ToList();
        }
    }

    public void MarkSeen()
    {
        lock (_gate)
        {
            MarkSeenCalls++;
            for (var i = 0; i < _reports.Count; i++)
            {
                _reports[i] = (_reports[i].File, true);
            }
        }
    }
}
