using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Core.Tests.Auth;

/// <summary>Scriptable token provider: each call runs the next queued behaviour, or issues a token by default.</summary>
internal sealed class FakeTokenProvider(FakeTimeProvider time) : IAuthTokenProvider
{
    private readonly Lock _gate = new();
    private readonly Queue<Func<CancellationToken, Task<AuthToken>>> _script = new();
    private int _calls;
    private int _issued;

    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(15);

    public int Calls => Volatile.Read(ref _calls);

    public List<CancellationToken> Tokens { get; } = [];

    public Task<AuthToken> GenerateAsync(ConnectionProfile connection, CancellationToken cancellationToken)
    {
        Func<CancellationToken, Task<AuthToken>>? next;
        lock (_gate)
        {
            Tokens.Add(cancellationToken);
            _script.TryDequeue(out next);

            // Published last: a test that waits for Calls may then read Tokens without the lock.
            Interlocked.Increment(ref _calls);
        }

        return next is null ? Task.FromResult(Issue()) : next(cancellationToken);
    }

    public AuthToken Issue()
    {
        var now = time.GetUtcNow();
        return new AuthToken($"fake-token-{Interlocked.Increment(ref _issued)}", now, now + Lifetime);
    }

    public void Then(Func<CancellationToken, Task<AuthToken>> behaviour)
    {
        lock (_gate)
        {
            _script.Enqueue(behaviour);
        }
    }

    public void ThenFail(AuthFailureKind kind = AuthFailureKind.Network, string code = "RequestTimeout") =>
        Then(_ => Task.FromException<AuthToken>(new AuthException(kind, code, "Could not reach AWS.")));

    /// <summary>The next call waits on the returned source; it observes the session's cancellation token.</summary>
    public TaskCompletionSource<AuthToken> ThenPending()
    {
        var tcs = new TaskCompletionSource<AuthToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Then(ct =>
        {
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        });
        return tcs;
    }
}
