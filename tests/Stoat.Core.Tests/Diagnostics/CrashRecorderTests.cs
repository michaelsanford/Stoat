using Stoat.Core.Diagnostics;

namespace Stoat.Core.Tests.Diagnostics;

public sealed class CrashRecorderTests
{
    private static readonly CrashEnvironment Environment = new("1.0.0", "TestOS", "X64", ".NET 11", null);

    private static CrashRecorder Recorder(MemoryStore store) => new(store, environment: () => Environment);

    [Fact]
    public void Same_exception_from_two_hooks_is_written_once()
    {
        var store = new MemoryStore();
        var recorder = Recorder(store);
        var ex = new InvalidOperationException("x");

        Assert.NotNull(recorder.Record(ex, CrashKind.Fatal, "UI thread"));
        Assert.Null(recorder.Record(ex, CrashKind.Fatal, "App domain"));
        Assert.Null(recorder.Record(new AggregateException(ex), CrashKind.Fatal, "App domain"));
        Assert.Null(recorder.Record(new TimeoutException("wrapper", ex), CrashKind.Fatal, "App domain"));

        Assert.Single(store.Written);
    }

    [Fact]
    public void Non_fatal_reports_are_capped_per_run_but_fatal_ones_are_not()
    {
        var store = new MemoryStore();
        var recorder = Recorder(store);
        for (var i = 0; i < CrashRecorder.MaxNonFatalPerRun + 2; i++)
        {
            recorder.Record(new TimeoutException(), CrashKind.NonFatal, "task");
        }

        recorder.Record(new TimeoutException(), CrashKind.Fatal, "app domain");

        Assert.Equal(CrashRecorder.MaxNonFatalPerRun, store.Written.Count(r => r.Kind == CrashKind.NonFatal));
        Assert.Single(store.Written, r => r.Kind == CrashKind.Fatal);
    }

    [Fact]
    public void Failing_store_never_throws()
    {
        var recorder = new CrashRecorder(new ThrowingStore(), environment: () => Environment);

        Assert.Null(recorder.Record(new TimeoutException(), CrashKind.Fatal, "x"));
    }

    private sealed class MemoryStore : ICrashReportStore
    {
        public List<CrashReport> Written { get; } = [];

        public string Directory => "memory";

        public string? Write(CrashReport report)
        {
            Written.Add(report);
            return $"crash-{Written.Count}.txt";
        }

        public IReadOnlyList<CrashReportFile> FindUnseen() => [];

        public void MarkSeen()
        {
        }
    }

    private sealed class ThrowingStore : ICrashReportStore
    {
        public string Directory => "nowhere";

        public string? Write(CrashReport report) => throw new IOException("disk full");

        public IReadOnlyList<CrashReportFile> FindUnseen() => [];

        public void MarkSeen()
        {
        }
    }
}
