using System.Diagnostics;
using Avalonia.Threading;
using Stoat.Core.Diagnostics;

namespace Stoat.App.Services;

/// <summary>
/// Wires the process-wide exception hooks to a <see cref="CrashRecorder"/>. Reports stay on disk; nothing is sent.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="AppDomain.UnhandledException"/>: the process is ending. Writes a fatal report (non-fatal if the
/// runtime says it is not terminating).</item>
/// <item><see cref="TaskScheduler.UnobservedTaskException"/>: a faulted task nobody awaited, found by the finaliser.
/// .NET does not crash for these, and the app's state is not affected by a task that is already gone, so the
/// exception is marked observed and a non-fatal report is written (capped per run; cancellations are ignored).
/// Non-fatal reports are never offered on the next start.</item>
/// <item>Avalonia's <see cref="Dispatcher.UnhandledException"/>: an exception escaped a UI callback. Writes a fatal
/// report and leaves it unhandled, so the app closes: after an unknown failure in a UI handler the view models may be
/// half-updated, and carrying on could run a statement against the wrong connection or lose a write guard. The same
/// exception then reaches the app-domain hook and is not written twice.</item>
/// </list>
/// </remarks>
public sealed class CrashHooks
{
    private readonly CrashRecorder _recorder;

    internal CrashHooks(CrashRecorder recorder) => _recorder = recorder;

    /// <summary>Subscribes the app-domain and task-scheduler hooks. Call as early in <c>Main</c> as possible.</summary>
    public static CrashHooks Install(CrashRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        var hooks = new CrashHooks(recorder);
        AppDomain.CurrentDomain.UnhandledException += hooks.OnUnhandled;
        TaskScheduler.UnobservedTaskException += hooks.OnUnobservedTask;
        return hooks;
    }

    /// <summary>Subscribes the UI-thread hook; call once Avalonia's platform is set up.</summary>
    public void WatchUiThread() => Dispatcher.UIThread.UnhandledException += OnUiThreadException;

    internal void HandleUnhandled(object? exceptionObject, bool isTerminating)
    {
        var exception = exceptionObject as Exception
            ?? new InvalidOperationException("A non-exception object was thrown.");
        _recorder.Record(exception, isTerminating ? CrashKind.Fatal : CrashKind.NonFatal, "Unhandled exception");
    }

    internal void HandleUnobservedTask(UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        if (e.Exception.Flatten().InnerExceptions.All(ex => ex is OperationCanceledException))
        {
            return;
        }

        Trace.TraceWarning("Unobserved task exception: {0}", e.Exception.InnerException?.GetType().FullName);
        _recorder.Record(e.Exception, CrashKind.NonFatal, "Unobserved task exception");
    }

    internal void HandleUiThreadException(Exception exception) =>
        _recorder.Record(exception, CrashKind.Fatal, "UI thread");

    private void OnUnhandled(object? sender, UnhandledExceptionEventArgs e) =>
        HandleUnhandled(e.ExceptionObject, e.IsTerminating);

    private void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e) =>
        HandleUnobservedTask(e);

    private void OnUiThreadException(object? sender, DispatcherUnhandledExceptionEventArgs e) =>
        HandleUiThreadException(e.Exception);
}
