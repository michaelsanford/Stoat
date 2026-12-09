using Stoat.App.Services;
using Stoat.Core.Diagnostics;

namespace Stoat.App.Tests.Services;

public sealed class CrashHooksTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly CrashEnvironment Env = new("1.0.0", "TestOS", "X64", ".NET 11", null);

    private static (CrashHooks Hooks, RecordingCrashStore Store) Create()
    {
        var store = new RecordingCrashStore();
        var recorder = new CrashRecorder(store, new FakeClock(FixedTime), () => Env);
        return (new CrashHooks(recorder), store);
    }

    [Fact]
    public void HandleUnhandled_records_fatal_non_fatal_and_non_exception_objects()
    {
        var (hooks, store) = Create();

        hooks.HandleUnhandled(new InvalidOperationException("boom"), isTerminating: true);
        hooks.HandleUnhandled("non-exception", isTerminating: false);

        Assert.Equal(2, store.Written.Count);
        Assert.Equal(CrashKind.Fatal, store.Written[0].Kind);
        Assert.Equal(CrashKind.NonFatal, store.Written[1].Kind);
        Assert.Contains("InvalidOperationException", store.Written[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void HandleUnobservedTask_observes_and_ignores_pure_cancellations_while_capping_non_fatal()
    {
        var (hooks, store) = Create();

        var cancelledArgs = new UnobservedTaskExceptionEventArgs(new AggregateException(new OperationCanceledException()));
        hooks.HandleUnobservedTask(cancelledArgs);
        Assert.True(cancelledArgs.Observed);
        Assert.Empty(store.Written);

        for (var i = 0; i < CrashRecorder.MaxNonFatalPerRun + 2; i++)
        {
            var args = new UnobservedTaskExceptionEventArgs(new AggregateException(new TimeoutException()));
            hooks.HandleUnobservedTask(args);
            Assert.True(args.Observed);
        }

        Assert.Equal(CrashRecorder.MaxNonFatalPerRun, store.Written.Count);
        Assert.All(store.Written, r => Assert.Equal(CrashKind.NonFatal, r.Kind));
    }

    [Fact]
    public void HandleUiThreadException_writes_fatal_and_deduplicates_across_unhandled_hook()
    {
        var (hooks, store) = Create();
        var ex = new InvalidOperationException("ui crash");

        hooks.HandleUiThreadException(ex);
        hooks.HandleUnhandled(ex, isTerminating: true);

        var report = Assert.Single(store.Written);
        Assert.Equal(CrashKind.Fatal, report.Kind);
    }

    private sealed class RecordingCrashStore : ICrashReportStore
    {
        public string Directory => "in-memory";

        public List<CrashReport> Written { get; } = [];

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

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
