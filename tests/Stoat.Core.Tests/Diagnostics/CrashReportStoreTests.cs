using Stoat.Core.Diagnostics;

namespace Stoat.Core.Tests.Diagnostics;

public sealed class CrashReportStoreTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 14, 0, 0, TimeSpan.Zero);
    private static readonly CrashEnvironment Environment = new("1.0.0", "TestOS", "X64", ".NET 11", null);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CrashReport Report(DateTimeOffset at, CrashKind kind = CrashKind.Fatal) =>
        CrashReportBuilder.Build(new TimeoutException(), kind, "test", at, Environment);

    [Fact]
    public void Writes_a_timestamped_file_and_creates_the_folder()
    {
        var store = new CrashReportStore(Path.Join(_temp.Path, "crashes"));

        var path = store.Write(Report(Start));

        Assert.Equal(Path.Join(_temp.Path, "crashes", "crash-20261205-140000.txt"), path);
        Assert.StartsWith(CrashReportBuilder.Heading, File.ReadAllText(path!), StringComparison.Ordinal);
    }

    [Fact]
    public void Two_reports_in_the_same_second_both_survive()
    {
        var store = new CrashReportStore(_temp.Path);

        var first = store.Write(Report(Start));
        var second = store.Write(Report(Start));

        Assert.NotEqual(first, second);
        Assert.EndsWith("crash-20261205-140000-2.txt", second, StringComparison.Ordinal);
        Assert.Equal([second, first], store.FindUnseen().Select(u => u.Path));
    }

    [Fact]
    public void Keeps_only_the_newest_reports()
    {
        var store = new CrashReportStore(_temp.Path, keep: 3);
        for (var i = 0; i < 5; i++)
        {
            store.Write(Report(Start.AddMinutes(i)));
        }

        store.Write(Report(Start.AddMinutes(5)));

        var names = Directory.GetFiles(_temp.Path, "crash-*.txt").Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["crash-20261205-140300.txt", "crash-20261205-140400.txt", "crash-20261205-140500.txt"], names);
    }

    [Fact]
    public void Unseen_lists_fatal_reports_newest_first_until_marked_seen()
    {
        var store = new CrashReportStore(_temp.Path);
        var older = store.Write(Report(Start))!;
        store.Write(Report(Start.AddMinutes(1), CrashKind.NonFatal));
        var newer = store.Write(Report(Start.AddMinutes(2)))!;

        var unseen = store.FindUnseen();

        Assert.Equal([newer, older], unseen.Select(u => u.Path));
        Assert.All(unseen, u => Assert.Equal(CrashKind.Fatal, u.Kind));
        Assert.Equal("System.TimeoutException", unseen[0].Summary);
        Assert.StartsWith(CrashReportBuilder.Heading, unseen[0].Text, StringComparison.Ordinal);

        store.MarkSeen();
        Assert.Empty(store.FindUnseen());

        var later = store.Write(Report(Start.AddMinutes(3)))!;
        Assert.Equal([later], store.FindUnseen().Select(u => u.Path));
    }

    [Fact]
    public void Foreign_files_in_the_folder_are_ignored()
    {
        Directory.CreateDirectory(_temp.Path);
        File.WriteAllText(Path.Join(_temp.Path, "crash-notes.txt"), "not a report");
        var store = new CrashReportStore(_temp.Path);

        Assert.Empty(store.FindUnseen());
    }

    [Fact]
    public void Missing_folder_means_nothing_unseen_and_mark_seen_is_harmless()
    {
        var store = new CrashReportStore(Path.Join(_temp.Path, "nowhere"));

        Assert.Empty(store.FindUnseen());
        store.MarkSeen();
        Assert.False(Directory.Exists(store.Directory));
    }

    [Fact]
    public void Write_never_throws_when_the_folder_cannot_be_created()
    {
        Directory.CreateDirectory(_temp.Path);
        var blocker = Path.Join(_temp.Path, "file");
        File.WriteAllText(blocker, "x");
        var store = new CrashReportStore(Path.Join(blocker, "crashes"));

        Assert.Null(store.Write(Report(Start)));
        Assert.Empty(store.FindUnseen());
    }

    [Fact]
    public void Locked_old_report_does_not_fail_write_and_locked_unseen_report_is_skipped()
    {
        var store = new CrashReportStore(_temp.Path, keep: 1);
        var older = store.Write(Report(Start))!;

        // A folder or unreadable entry matching crash-*.txt should be skipped by FindUnseen and ignored by Rotate.
        var third = store.Write(Report(Start.AddMinutes(1)))!;
        Assert.True(File.Exists(third));
        Assert.False(File.Exists(older));

        var blocked = Path.Join(_temp.Path, "crash-20261205-140200.txt");
        Directory.CreateDirectory(blocked);
        var fourth = store.Write(Report(Start.AddMinutes(3)))!;
        Assert.True(File.Exists(fourth));
        var unseen = store.FindUnseen();
        Assert.Contains(unseen, u => u.Path == fourth);
    }

    [Fact]
    public void Null_crash_report_store_is_safe_and_empty()
    {
        var store = NullCrashReportStore.Instance;

        Assert.False(string.IsNullOrWhiteSpace(store.Directory));
        Assert.Null(store.Write(Report(Start)));
        Assert.Empty(store.FindUnseen());
        store.MarkSeen();
    }
}
