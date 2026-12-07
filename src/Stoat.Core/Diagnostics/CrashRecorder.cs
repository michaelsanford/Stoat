namespace Stoat.Core.Diagnostics;

/// <summary>
/// Turns exceptions from the process-wide hooks into reports on disk. Synchronous and never throws, because it runs
/// while the process is dying. The same exception reaching two hooks (the UI thread, then the app domain) is
/// written once, and non-fatal reports are capped per run so a noisy fault cannot rotate a real crash away.
/// </summary>
public sealed class CrashRecorder
{
    /// <summary>Most non-fatal reports written in one run.</summary>
    public const int MaxNonFatalPerRun = 3;

    private readonly ICrashReportStore _store;
    private readonly TimeProvider _time;
    private readonly Func<CrashEnvironment> _environment;
    private readonly Func<Exception, string?>? _codeOf;
    private readonly Lock _gate = new();
    private readonly List<WeakReference<Exception>> _recorded = [];
    private int _nonFatal;

    /// <summary>Creates a crash recorder.</summary>
    /// <param name="store">Where reports go.</param>
    /// <param name="time">The clock for report timestamps.</param>
    /// <param name="environment">Machine facts; read once per report.</param>
    /// <param name="codeOf">Error codes for exception types Core cannot see (AWS SDK).</param>
    public CrashRecorder(ICrashReportStore store, TimeProvider? time = null, Func<CrashEnvironment>? environment = null, Func<Exception, string?>? codeOf = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _time = time ?? TimeProvider.System;
        _environment = environment ?? CrashEnvironment.Current;
        _codeOf = codeOf;
    }

    /// <summary>Writes a report unless this exception (or one inside it) was already recorded.</summary>
    /// <returns>The report's path, or null when skipped or not written.</returns>
    public string? Record(Exception exception, CrashKind kind, string source)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_gate)
        {
            if (AlreadyRecorded(exception))
            {
                return null;
            }

            if (kind == CrashKind.NonFatal && _nonFatal >= MaxNonFatalPerRun)
            {
                return null;
            }

            _recorded.Add(new WeakReference<Exception>(exception));
            if (kind == CrashKind.NonFatal)
            {
                _nonFatal++;
            }

#pragma warning disable CA1031 // A crash in the crash path must not hide the original one.
            try
            {
                var report = CrashReportBuilder.Build(exception, kind, source, _time.GetUtcNow(), _environment(), _codeOf);
                return _store.Write(report);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
#pragma warning restore CA1031
        }
    }

    private bool AlreadyRecorded(Exception exception)
    {
        for (var i = _recorded.Count - 1; i >= 0; i--)
        {
            if (!_recorded[i].TryGetTarget(out var earlier))
            {
                _recorded.RemoveAt(i);
                continue;
            }

            if (Contains(exception, earlier, 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Contains(Exception outer, Exception target, int depth)
    {
        if (ReferenceEquals(outer, target))
        {
            return true;
        }

        if (depth > 8)
        {
            return false;
        }

        return outer is AggregateException aggregate
            ? aggregate.InnerExceptions.Any(e => Contains(e, target, depth + 1))
            : outer.InnerException is { } inner && Contains(inner, target, depth + 1);
    }
}
