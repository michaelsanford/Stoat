namespace Stoat.Core.Aws;

/// <summary>
/// Trailing-edge debounce: <see cref="Trigger"/> (re)starts a quiet period, and the callback runs once when the
/// period passes with no further triggers. The callback runs on a timer thread and must not throw.
/// </summary>
internal sealed class Debouncer : IDisposable
{
    private readonly ITimer _timer;
    private readonly TimeSpan _delay;
    private readonly Lock _lock = new();
    private bool _disposed;

    public Debouncer(TimeProvider timeProvider, TimeSpan delay, Action callback)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        _delay = delay;
        _timer = timeProvider.CreateTimer(_ => callback(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Starts or restarts the quiet period.</summary>
    public void Trigger()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _timer.Change(_delay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Dispose();
        }
    }
}
