using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Core.Tests.Auth;

public sealed class TokenSessionTests : IAsyncDisposable
{
    private static readonly ConnectionProfile Connection =
        ConnectionProfile.CreateDefault(EnvironmentKind.Dev, "dev-sso", "us-east-1", "abcdefghijklmnopqrstuvwxyz", "dev");

    private readonly FakeTimeProvider _time = new();
    private readonly FakeTokenProvider _provider;
    private readonly ConcurrentQueue<TokenStatus> _events = new();
    private TokenSession _session;

    public TokenSessionTests()
    {
        _provider = new FakeTokenProvider(_time);
        _session = CreateSession();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TokenState[] States => [.. _events.Select(e => e.State)];

    public async ValueTask DisposeAsync() => await _session.DisposeAsync();

    [Fact]
    public async Task Nothing_is_generated_until_first_use()
    {
        _time.Advance(TimeSpan.FromHours(1));
        await _session.WhenIdleAsync();

        Assert.Equal(0, _provider.Calls);
        Assert.Equal(new TokenStatus(TokenState.None, null, null), _session.Status);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task First_generation_goes_straight_from_none_to_valid()
    {
        var token = await _session.GetTokenAsync(Ct);
        await _session.WhenIdleAsync();

        Assert.Equal(1, _provider.Calls);
        Assert.Equal(new TokenStatus(TokenState.Valid, token.ExpiresAt, null), _session.Status);
        Assert.Equal([TokenState.Valid], States);
    }

    [Fact]
    public async Task Valid_token_is_reused_and_events_fire_only_on_change()
    {
        var first = await _session.GetTokenAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(5));
        var second = await _session.GetTokenAsync(Ct);
        var third = await _session.GetTokenAsync(Ct);
        await _session.WhenIdleAsync();

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Equal(1, _provider.Calls);
        Assert.Single(_events);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_generation()
    {
        var pending = _provider.ThenPending();

        var callers = Enumerable.Range(0, 5).Select(_ => _session.GetTokenAsync(Ct)).ToArray();
        await WaitUntil(() => _provider.Calls == 1);
        pending.SetResult(_provider.Issue());
        var tokens = await Task.WhenAll(callers);

        Assert.Equal(1, _provider.Calls);
        Assert.All(tokens, t => Assert.Same(tokens[0], t));
    }

    [Fact]
    public async Task Refresh_starts_sixty_seconds_before_expiry()
    {
        var first = await _session.GetTokenAsync(Ct);

        await AdvanceAsync(TimeSpan.FromMinutes(14) - TimeSpan.FromSeconds(1));
        Assert.Equal(1, _provider.Calls);

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _provider.Calls);
        var second = await _session.GetTokenAsync(Ct);
        Assert.NotSame(first, second);
        Assert.Equal(new TokenStatus(TokenState.Valid, second.ExpiresAt, null), _session.Status);
        Assert.Equal([TokenState.Valid, TokenState.Refreshing, TokenState.Valid], States);
    }

    [Fact]
    public async Task Refresh_lead_is_configurable()
    {
        await _session.DisposeAsync();
        _session = CreateSession(new TokenSessionOptions { RefreshLead = TimeSpan.FromMinutes(2) });
        await _session.GetTokenAsync(Ct);

        await AdvanceAsync(TimeSpan.FromMinutes(13) - TimeSpan.FromSeconds(1));
        Assert.Equal(1, _provider.Calls);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _provider.Calls);
    }

    [Fact]
    public async Task Refresh_failure_sets_expiring_and_keeps_serving_the_old_token()
    {
        var first = await _session.GetTokenAsync(Ct);
        _provider.ThenFail(AuthFailureKind.Network, "RequestTimeout");

        await AdvanceAsync(TimeSpan.FromMinutes(14));

        var status = _session.Status;
        Assert.Equal(TokenState.Expiring, status.State);
        Assert.Equal(first.ExpiresAt, status.ExpiresAt);
        Assert.Equal("RequestTimeout", status.LastError?.Code);
        Assert.Same(first, await _session.GetTokenAsync(Ct));
        Assert.Equal(2, _provider.Calls);
    }

    [Fact]
    public async Task Failed_refresh_retries_with_backoff_then_recovers()
    {
        await _session.GetTokenAsync(Ct);
        _provider.ThenFail();
        _provider.ThenFail();
        _provider.ThenFail();

        await AdvanceAsync(TimeSpan.FromMinutes(14));
        Assert.Equal(2, _provider.Calls);

        await AdvanceAsync(TimeSpan.FromSeconds(4.9));
        Assert.Equal(2, _provider.Calls);
        await AdvanceAsync(TimeSpan.FromSeconds(0.1));
        Assert.Equal(3, _provider.Calls);

        await AdvanceAsync(TimeSpan.FromSeconds(14.9));
        Assert.Equal(3, _provider.Calls);
        await AdvanceAsync(TimeSpan.FromSeconds(0.1));
        Assert.Equal(4, _provider.Calls);

        await AdvanceAsync(TimeSpan.FromSeconds(29.9));
        Assert.Equal(4, _provider.Calls);
        await AdvanceAsync(TimeSpan.FromSeconds(0.1));
        Assert.Equal(5, _provider.Calls);

        var status = _session.Status;
        Assert.Equal(TokenState.Valid, status.State);
        Assert.Null(status.LastError);
        Assert.Equal(
            [
                TokenState.Valid,
                TokenState.Refreshing, TokenState.Expiring,
                TokenState.Refreshing, TokenState.Expiring,
                TokenState.Refreshing, TokenState.Expiring,
                TokenState.Refreshing, TokenState.Valid,
            ],
            States);
    }

    [Fact]
    public async Task Token_expires_when_every_retry_fails()
    {
        var first = await _session.GetTokenAsync(Ct);
        for (var i = 0; i < 4; i++)
        {
            _provider.ThenFail();
        }

        await AdvanceAsync(TimeSpan.FromMinutes(14));
        await AdvanceAsync(TimeSpan.FromSeconds(5));
        await AdvanceAsync(TimeSpan.FromSeconds(15));
        await AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(5, _provider.Calls);
        Assert.Equal(TokenState.Expiring, _session.Status.State);

        // The next retry would land after expiry, so none is scheduled.
        await AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TokenState.Expired, _session.Status.State);
        Assert.Equal(first.ExpiresAt, _session.Status.ExpiresAt);
        Assert.NotNull(_session.Status.LastError);
        await AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(5, _provider.Calls);

        // Next use regenerates.
        var fresh = await _session.GetTokenAsync(Ct);
        await _session.WhenIdleAsync();
        Assert.NotSame(first, fresh);
        Assert.Equal(TokenState.Valid, _session.Status.State);
        Assert.Equal([TokenState.Expired, TokenState.Refreshing, TokenState.Valid], States[^3..]);
    }

    [Fact]
    public async Task Sso_expiry_stops_retries_until_refresh_now()
    {
        var first = await _session.GetTokenAsync(Ct);
        _provider.ThenFail(AuthFailureKind.SsoExpired, "UnauthorizedException");

        await AdvanceAsync(TimeSpan.FromMinutes(14));
        Assert.Equal(TokenState.SsoExpired, _session.Status.State);
        Assert.Equal(AuthFailureKind.SsoExpired, _session.Status.LastError?.Kind);

        // Still-valid token keeps being served, without new attempts.
        await AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Same(first, await _session.GetTokenAsync(Ct));
        Assert.Equal(2, _provider.Calls);

        // After expiry the state stays SsoExpired and callers fail fast.
        await AdvanceAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(TokenState.SsoExpired, _session.Status.State);
        var ex = await Assert.ThrowsAsync<AuthException>(() => _session.GetTokenAsync(Ct));
        Assert.Equal(AuthFailureKind.SsoExpired, ex.Kind);
        Assert.Equal(2, _provider.Calls);

        // After sign-in.
        await _session.RefreshNowAsync(Ct);
        await _session.WhenIdleAsync();
        Assert.Equal(3, _provider.Calls);
        Assert.Equal(TokenState.Valid, _session.Status.State);
        Assert.Null(_session.Status.LastError);
    }

    [Fact]
    public async Task First_generation_failure_keeps_state_none_with_the_error()
    {
        _provider.ThenFail(AuthFailureKind.AccessDenied, "dsql:DbConnectAdmin");

        var ex = await Assert.ThrowsAsync<AuthException>(() => _session.GetTokenAsync(Ct));
        await _session.WhenIdleAsync();

        Assert.Equal("dsql:DbConnectAdmin", ex.Code);
        Assert.Equal(TokenState.None, _session.Status.State);
        Assert.Same(ex, _session.Status.LastError);

        await _session.GetTokenAsync(Ct);
        await _session.WhenIdleAsync();
        Assert.Equal(new TokenStatus(TokenState.Valid, _session.Status.ExpiresAt, null), _session.Status);
    }

    [Fact]
    public async Task Non_auth_exceptions_are_wrapped_without_their_message()
    {
        _provider.Then(_ => Task.FromException<AuthToken>(new InvalidOperationException("boom")));

        var ex = await Assert.ThrowsAsync<AuthException>(() => _session.GetTokenAsync(Ct));

        Assert.Equal(AuthFailureKind.Unknown, ex.Kind);
        Assert.Equal(nameof(InvalidOperationException), ex.Code);
        Assert.DoesNotContain("boom", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_now_regenerates_a_valid_token()
    {
        var first = await _session.GetTokenAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(1));

        await _session.RefreshNowAsync(Ct);
        await _session.WhenIdleAsync();

        Assert.Equal(2, _provider.Calls);
        Assert.NotSame(first, await _session.GetTokenAsync(Ct));
        Assert.Equal([TokenState.Valid, TokenState.Refreshing, TokenState.Valid], States);
    }

    [Fact]
    public async Task Caller_cancellation_abandons_only_that_wait()
    {
        var pending = _provider.ThenPending();
        using var cts = new CancellationTokenSource();

        var cancelled = _session.GetTokenAsync(cts.Token);
        var other = _session.GetTokenAsync(Ct);
        await WaitUntil(() => _provider.Calls == 1);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(_provider.Tokens[0].IsCancellationRequested);
        pending.SetResult(_provider.Issue());
        await other;
        Assert.Equal(1, _provider.Calls);
    }

    [Fact]
    public async Task Already_cancelled_caller_starts_nothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _session.GetTokenAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _session.RefreshNowAsync(cts.Token));
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public async Task Dispose_cancels_in_flight_generation_and_rejects_new_calls()
    {
        _provider.ThenPending();
        var waiting = _session.GetTokenAsync(Ct);
        await WaitUntil(() => _provider.Calls == 1);

        await _session.DisposeAsync();

        Assert.True(_provider.Tokens[0].IsCancellationRequested);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting);
        Assert.Throws<ObjectDisposedException>(() => { _ = _session.GetTokenAsync(Ct); });
        Assert.Throws<ObjectDisposedException>(() => { _ = _session.RefreshNowAsync(Ct); });
        await _session.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_cancels_timers()
    {
        await _session.GetTokenAsync(Ct);
        await _session.DisposeAsync();

        _time.Advance(TimeSpan.FromHours(1));
        await _session.WhenIdleAsync();

        Assert.Equal(1, _provider.Calls);
    }

    [Fact]
    public async Task No_events_after_dispose()
    {
        await _session.GetTokenAsync(Ct);
        var pending = _provider.ThenPending();
        _time.Advance(TimeSpan.FromMinutes(14));
        await WaitUntil(() => _events.Count == 2);

        await _session.DisposeAsync();
        pending.TrySetResult(_provider.Issue());
        _time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(100, Ct);

        Assert.Equal([TokenState.Valid, TokenState.Refreshing], States);
    }

    [Fact]
    public async Task A_throwing_handler_does_not_break_the_session()
    {
        _session.StatusChanged += (_, _) => throw new InvalidOperationException("handler");

        await _session.GetTokenAsync(Ct);
        await _session.RefreshNowAsync(Ct);
        await _session.WhenIdleAsync();

        Assert.Equal(TokenState.Valid, _session.Status.State);
        Assert.Equal(3, _events.Count);
    }

    [Fact]
    public void Factory_creates_sessions_for_the_connection()
    {
        var factory = new TokenSessionFactory(_provider, _time, NullLogger.Instance);

        var session = factory.Create(Connection);

        Assert.Same(Connection, session.Connection);
        Assert.Equal(TokenState.None, session.Status.State);
    }

    [Fact]
    public void Options_reject_empty_retry_delays()
    {
        Assert.Throws<ArgumentException>(() => new TokenSessionFactory(_provider, options: new TokenSessionOptions { RetryDelays = [] }));
    }

    [Fact]
    public async Task Retry_delays_are_copied_at_construction()
    {
        var delays = new List<TimeSpan> { TimeSpan.FromSeconds(5) };
        await using var session = CreateSession(new TokenSessionOptions { RetryDelays = delays });
        delays.Clear();

        await session.GetTokenAsync(Ct);
        _provider.ThenFail(AuthFailureKind.Network, "Timeout");
        _time.Advance(TimeSpan.FromMinutes(14));
        await session.WhenIdleAsync();

        Assert.Equal(TokenState.Expiring, session.Status.State);
    }

    [Fact]
    public async Task Short_lived_token_refreshes_at_half_life_and_clamps_minimum_delay()
    {
        _provider.Lifetime = TimeSpan.FromSeconds(30);
        await _session.GetTokenAsync(Ct);
        await _session.WhenIdleAsync();

        await AdvanceAsync(TimeSpan.FromSeconds(14));
        Assert.Equal(1, _provider.Calls);

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _provider.Calls);

        // Ultra-short lifetime (< 2 s) clamps refresh timer to at least 1 s instead of hot-spinning.
        _provider.Lifetime = TimeSpan.FromMilliseconds(500);
        await _session.RefreshNowAsync(Ct);
        await _session.WhenIdleAsync();
        Assert.Equal(3, _provider.Calls);

        // Already-expired token from provider clamps timer due time without throwing.
        _provider.Lifetime = TimeSpan.FromSeconds(-5);
        await _session.RefreshNowAsync(Ct);
        await _session.WhenIdleAsync();
        Assert.Equal(4, _provider.Calls);
    }

    [Fact]
    public async Task Repeating_identical_status_does_not_emit_duplicate_events()
    {
        var error = new AuthException(AuthFailureKind.Network, "Timeout", "timed out");
        _provider.Then(_ => Task.FromException<AuthToken>(error));
        _provider.Then(_ => Task.FromException<AuthToken>(error));

        await Assert.ThrowsAsync<AuthException>(() => _session.GetTokenAsync(Ct));
        await _session.WhenIdleAsync();
        await Assert.ThrowsAsync<AuthException>(() => _session.GetTokenAsync(Ct));
        await _session.WhenIdleAsync();

        Assert.Single(_events);
        Assert.Equal(TokenState.None, _session.Status.State);
    }

    private TokenSession CreateSession(TokenSessionOptions? options = null)
    {
        var session = new TokenSession(Connection, _provider, _time, NullLogger.Instance, options);
        session.StatusChanged += (_, s) => _events.Enqueue(s);
        return session;
    }

    private async Task AdvanceAsync(TimeSpan by)
    {
        _time.Advance(by);
        await _session.WhenIdleAsync();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within 5 s.");
            await Task.Delay(5, Ct);
        }
    }
}
