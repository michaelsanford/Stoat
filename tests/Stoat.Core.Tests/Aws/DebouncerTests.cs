using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Aws;

namespace Stoat.Core.Tests.Aws;

public sealed class DebouncerTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(300);
    private readonly FakeTimeProvider _time = new();
    private int _fired;

    private Debouncer Create() => new(_time, Delay, () => Interlocked.Increment(ref _fired));

    [Fact]
    public void Does_not_fire_without_trigger()
    {
        using var debouncer = Create();

        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(0, _fired);
    }

    [Fact]
    public void Fires_once_after_quiet_period()
    {
        using var debouncer = Create();

        debouncer.Trigger();
        _time.Advance(Delay - TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, _fired);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, _fired);

        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, _fired);
    }

    [Fact]
    public void Burst_of_triggers_collapses_into_one_call()
    {
        using var debouncer = Create();

        for (var i = 0; i < 10; i++)
        {
            debouncer.Trigger();
            _time.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(0, _fired);
        _time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(1, _fired);
    }

    [Fact]
    public void Separate_bursts_fire_separately()
    {
        using var debouncer = Create();

        debouncer.Trigger();
        _time.Advance(Delay);
        debouncer.Trigger();
        debouncer.Trigger();
        _time.Advance(Delay);

        Assert.Equal(2, _fired);
    }

    [Fact]
    public void Dispose_cancels_pending_call_and_ignores_later_triggers()
    {
        using var debouncer = Create();
        debouncer.Trigger();

        debouncer.Dispose();
        debouncer.Trigger();
        debouncer.Dispose();
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(0, _fired);
    }
}
