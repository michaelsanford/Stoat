using Microsoft.Extensions.Logging;
using Stoat.Core.Connections;

namespace Stoat.Core.Auth;

/// <summary>
/// The token lifecycle for one connection. Tokens live in memory only.
/// </summary>
/// <remarks>
/// <para>Rules:</para>
/// <list type="bullet">
/// <item>Nothing is generated until the first <see cref="GetTokenAsync"/>. Concurrent callers share one in-flight generation;
/// a caller's cancellation token abandons only that caller's wait, never the shared generation.</item>
/// <item>A silent refresh starts at expiry minus <see cref="TokenSessionOptions.RefreshLead"/> (default T-60 s).</item>
/// <item><see cref="TokenState.Refreshing"/> is reported only when a token has existed before (scheduled refresh, retry,
/// "Refresh now", or regeneration after expiry). The very first generation goes straight from
/// <see cref="TokenState.None"/> to <see cref="TokenState.Valid"/> so the status bar does not flicker on connect.
/// If the first generation fails the state stays <see cref="TokenState.None"/> with <see cref="TokenStatus.LastError"/> set.</item>
/// <item>If a refresh fails while the old token is still valid, the old token keeps being served, the state becomes
/// <see cref="TokenState.Expiring"/> and refresh is retried after <see cref="TokenSessionOptions.RetryDelays"/>
/// until it succeeds or the token expires, which yields <see cref="TokenState.Expired"/>.</item>
/// <item>An <see cref="AuthException"/> of kind <see cref="AuthFailureKind.SsoExpired"/> yields
/// <see cref="TokenState.SsoExpired"/> and stops all automatic attempts. A still-valid token keeps being served; once it
/// expires <see cref="GetTokenAsync"/> fails fast with the SSO error. Call <see cref="RefreshNowAsync"/> after sign-in.</item>
/// <item><see cref="StatusChanged"/> fires on a thread-pool thread, in order, only when the status actually changes,
/// and never after disposal.</item>
/// </list>
/// </remarks>
public sealed class TokenSession : ITokenSession
{
    private static readonly TokenStatus Initial = new(TokenState.None, null, null);
    private static readonly TimeSpan MaxTimerDueTime = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly IAuthTokenProvider _provider;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TokenSessionOptions _options;
    private readonly TimeSpan[] _retryDelays;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;

    private TokenStatus _status = Initial;
    private AuthToken? _token;
    private Task<AuthToken>? _inflight;
    private ITimer? _refreshTimer;
    private ITimer? _expiryTimer;
    private int _retryAttempt;
    private Task _eventTail = Task.CompletedTask;
    private volatile bool _disposed;

    public TokenSession(
        ConnectionProfile connection,
        IAuthTokenProvider provider,
        TimeProvider timeProvider,
        ILogger logger,
        TokenSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        options ??= TokenSessionOptions.Default;
        options.Validate();
        Connection = connection;
        _provider = provider;
        _time = timeProvider;
        _logger = logger;
        _options = options;
        _retryDelays = [.. options.RetryDelays];
        _disposeToken = _disposeCts.Token;
    }

    public ConnectionProfile Connection { get; }

    public TokenStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public event EventHandler<TokenStatus>? StatusChanged;

    public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<AuthToken>(cancellationToken);
        }

        Task<AuthToken> generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_token is { } token && token.ExpiresAt - _time.GetUtcNow() > _options.SafetyMargin)
            {
                return Task.FromResult(token);
            }

            if (_status is { State: TokenState.SsoExpired, LastError: { } ssoError })
            {
                return Task.FromException<AuthToken>(ssoError);
            }

            generation = StartGenerationLocked();
        }

        return generation.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Regenerates now, clearing <see cref="TokenState.SsoExpired"/> and the retry backoff. Joins a generation that is
    /// already in flight rather than starting a second one.
    /// </summary>
    /// <exception cref="AuthException">Generation failed; <see cref="Status"/> reflects the failure.</exception>
    public Task RefreshNowAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Task<AuthToken> generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _retryAttempt = 0;
            generation = StartGenerationLocked();
        }

        return generation.WaitAsync(cancellationToken);
    }

    /// <summary>Cancels timers and in-flight generation. Pending callers fail; no event fires afterwards.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            CancelTimer(ref _refreshTimer);
            CancelTimer(ref _expiryTimer);
        }

        try
        {
            _disposeCts.Cancel();
        }
        finally
        {
            _disposeCts.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Completes when no generation is in flight and every queued event has been raised. For tests.</summary>
    internal async Task WhenIdleAsync()
    {
        while (true)
        {
            Task? inflight;
            Task tail;
            lock (_gate)
            {
                inflight = _inflight;
                tail = _eventTail;
            }

            if (inflight is not null)
            {
                await inflight.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
            }

            await tail.ConfigureAwait(false);
            lock (_gate)
            {
                if (_inflight is null && ReferenceEquals(_eventTail, tail))
                {
                    return;
                }
            }
        }
    }

    private Task<AuthToken> StartGenerationLocked()
    {
        if (_inflight is { } existing)
        {
            return existing;
        }

        CancelTimer(ref _refreshTimer);
        if (_status.State != TokenState.None)
        {
            SetStatusLocked(_status with { State = TokenState.Refreshing });
        }

        // Task.Run keeps the provider call, and the completion that re-enters the lock, off this thread.
        var task = Task.Run(RunGenerationAsync, CancellationToken.None);
        _inflight = task;
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private async Task<AuthToken> RunGenerationAsync()
    {
        AuthToken token;
        try
        {
            token = await _provider.GenerateAsync(Connection, _disposeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var error = ex as AuthException
                ?? new AuthException(AuthFailureKind.Unknown, ex.GetType().Name, "Auth token generation failed.", ex);
            TokenState state;
            lock (_gate)
            {
                _inflight = null;
                ObjectDisposedException.ThrowIf(_disposed, this);
                state = OnFailureLocked(error);
            }

            TokenSessionLog.GenerationFailed(_logger, Connection.Id, error.Kind, error.Code, state);
            if (ReferenceEquals(error, ex))
            {
                throw;
            }

            throw error;
        }

        lock (_gate)
        {
            _inflight = null;
            ObjectDisposedException.ThrowIf(_disposed, this);
            OnSuccessLocked(token);
        }

        TokenSessionLog.Generated(_logger, Connection.Id, token.ExpiresAt);
        return token;
    }

    private void OnSuccessLocked(AuthToken token)
    {
        _token = token;
        _retryAttempt = 0;
        var remaining = token.ExpiresAt - _time.GetUtcNow();
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        // Short-lived tokens (lifetime under the lead) refresh at half-life instead; never spin on a zero delay.
        var refreshIn = remaining - _options.RefreshLead;
        if (refreshIn <= TimeSpan.Zero)
        {
            refreshIn = remaining / 2;
        }

        if (refreshIn < TimeSpan.FromSeconds(1))
        {
            refreshIn = TimeSpan.FromSeconds(1);
        }

        ScheduleRefreshLocked(refreshIn);
        CancelTimer(ref _expiryTimer);
        _expiryTimer = _time.CreateTimer(static s => ((TokenSession)s!).OnExpiryTimer(), this, ClampTimerDue(remaining), Timeout.InfiniteTimeSpan);
        SetStatusLocked(new TokenStatus(TokenState.Valid, token.ExpiresAt, null));
    }

    private TokenState OnFailureLocked(AuthException error)
    {
        var expiresAt = _token?.ExpiresAt;
        TokenState state;
        if (error.Kind == AuthFailureKind.SsoExpired)
        {
            CancelTimer(ref _refreshTimer);
            state = TokenState.SsoExpired;
        }
        else if (_token is { } token && token.ExpiresAt > _time.GetUtcNow())
        {
            var delay = _retryDelays[Math.Min(_retryAttempt, _retryDelays.Length - 1)];
            _retryAttempt++;
            if (_time.GetUtcNow() + delay < token.ExpiresAt)
            {
                ScheduleRefreshLocked(delay);
            }

            state = TokenState.Expiring;
        }
        else
        {
            state = _token is null ? TokenState.None : TokenState.Expired;
        }

        SetStatusLocked(new TokenStatus(state, expiresAt, error));
        return state;
    }

    private void ScheduleRefreshLocked(TimeSpan dueIn)
    {
        CancelTimer(ref _refreshTimer);
        _refreshTimer = _time.CreateTimer(static s => ((TokenSession)s!).OnRefreshTimer(), this, ClampTimerDue(dueIn), Timeout.InfiniteTimeSpan);
    }

    private static TimeSpan ClampTimerDue(TimeSpan dueIn) =>
        dueIn < TimeSpan.Zero ? TimeSpan.Zero
        : dueIn > MaxTimerDueTime ? MaxTimerDueTime
        : dueIn;

    private void OnRefreshTimer()
    {
        lock (_gate)
        {
            if (_disposed || _inflight is not null || _status.State is TokenState.SsoExpired or TokenState.Expired)
            {
                return;
            }

            StartGenerationLocked();
        }
    }

    private void OnExpiryTimer()
    {
        lock (_gate)
        {
            if (_disposed
                || _token is not { } token
                || _time.GetUtcNow() < token.ExpiresAt
                || _status.State is TokenState.SsoExpired or TokenState.Expired)
            {
                return;
            }

            CancelTimer(ref _refreshTimer);
            SetStatusLocked(new TokenStatus(TokenState.Expired, token.ExpiresAt, _status.LastError));
        }

        TokenSessionLog.Expired(_logger, Connection.Id);
    }

    private void SetStatusLocked(TokenStatus status)
    {
        if (_status == status)
        {
            return;
        }

        _status = status;
        if (_disposed)
        {
            return;
        }

        // Chained continuations keep events in order and off the caller's thread.
        _eventTail = _eventTail.ContinueWith(
            static (_, state) =>
            {
                var (session, next) = ((TokenSession, TokenStatus))state!;
                session.Raise(next);
            },
            (this, status),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private void Raise(TokenStatus status)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            StatusChanged?.Invoke(this, status);
        }
        catch (Exception ex)
        {
            TokenSessionLog.HandlerFailed(_logger, ex, Connection.Id);
        }
    }

    private static void CancelTimer(ref ITimer? timer)
    {
        timer?.Dispose();
        timer = null;
    }
}
