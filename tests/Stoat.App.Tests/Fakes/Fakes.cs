using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;

namespace Stoat.App.Tests.Fakes;

/// <summary>Runs posted work inline, for view-model tests without a UI thread.</summary>
internal sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>A clock the test moves by hand. Timers never fire on their own; tests call Tick.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public int TimersCreated { get; private set; }

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        TimersCreated++;
        return new NoopTimer();
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeAwsConfigSource(AwsConfigSnapshot initial) : IAwsConfigSource
{
    public AwsConfigSnapshot Current { get; private set; } = initial;

    public AwsConfigSnapshot? NextReload { get; set; }

    public int ReloadCount { get; private set; }

    public event EventHandler<AwsConfigSnapshot>? Changed;

    /// <summary>Simulates the file watcher: raised from the thread pool like the real source.</summary>
    public void RaiseChanged(AwsConfigSnapshot snapshot)
    {
        Current = snapshot;
        Changed?.Invoke(this, snapshot);
    }

    public Task<AwsConfigSnapshot> ReloadAsync(CancellationToken cancellationToken = default)
    {
        ReloadCount++;
        Current = NextReload ?? Current;
        return Task.FromResult(Current);
    }

    public void Dispose()
    {
    }
}

/// <summary>Cluster lists per "profile/region"; a gate holds the call open to observe the loading state.</summary>
internal sealed class FakeClusterCatalog : IClusterCatalog
{
    public Dictionary<string, IReadOnlyList<ClusterInfo>> Clusters { get; } = [];

    public Dictionary<string, Exception> Failures { get; } = [];

    public TaskCompletionSource? Gate { get; set; }

    public List<(string Profile, string Region)> Calls { get; } = [];

    public async Task<IReadOnlyList<ClusterInfo>> ListAsync(string profileName, string region, CancellationToken cancellationToken)
    {
        lock (Calls)
        {
            Calls.Add((profileName, region));
        }

        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        var key = $"{profileName}/{region}";
        if (Failures.TryGetValue(key, out var ex))
        {
            throw ex;
        }

        return Clusters.TryGetValue(key, out var list) ? list : [];
    }
}

internal sealed class FakeConnectionStore : IConnectionStore
{
    public List<ConnectionProfile> Saved { get; } = [];

    public int SaveCount { get; private set; }

    public Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConnectionProfile>>([.. Saved]);

    public Task SaveAsync(IReadOnlyList<ConnectionProfile> connections, CancellationToken cancellationToken = default)
    {
        SaveCount++;
        Saved.Clear();
        Saved.AddRange(connections);
        return Task.CompletedTask;
    }
}

internal sealed class FakeConnectionValidator : IConnectionValidator
{
    public Func<ConnectionProfile, IReadOnlyList<ConnectionProfile>, IReadOnlyList<FieldError>> Rule { get; set; } = (_, _) => [];

    public int Calls { get; private set; }

    public IReadOnlyList<FieldError> Validate(ConnectionProfile candidate, IReadOnlyList<ConnectionProfile> others)
    {
        Calls++;
        return Rule(candidate, others);
    }
}

/// <summary>Reports the given stages, waiting on a gate before each when set, then returns the result.</summary>
internal sealed class FakeConnectionTester : IConnectionTester
{
    public ConnectionTestStage[] Stages { get; set; } =
        [ConnectionTestStage.ResolvingCredentials, ConnectionTestStage.GeneratingToken, ConnectionTestStage.Connecting, ConnectionTestStage.Querying];

    public ConnectionTestResult Result { get; set; } = new(true, TimeSpan.FromMilliseconds(38), null, null, null, "PostgreSQL 16");

    public Exception? Throw { get; set; }

    public Func<ConnectionTestStage, Task>? BeforeStage { get; set; }

    public Task? Hold { get; set; }

    public ConnectionProfile? LastTested { get; private set; }

    public async Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
    {
        LastTested = connection;
        foreach (var stage in Stages)
        {
            if (BeforeStage is { } before)
            {
                await before(stage).WaitAsync(cancellationToken);
            }

            progress?.Report(stage);
        }

        if (Hold is { } hold)
        {
            await hold.WaitAsync(cancellationToken);
        }

        return Throw is { } ex ? throw ex : Result;
    }
}

internal sealed class FakeTokenSession(ConnectionProfile connection) : ITokenSession
{
    public ConnectionProfile Connection { get; } = connection;

    public TokenStatus Status { get; private set; } = new(TokenState.None, null, null);

    public int RefreshCount { get; private set; }

    public int GetTokenCount { get; private set; }

    public bool Disposed { get; private set; }

    public Exception? RefreshFailure { get; set; }

    /// <summary>What <see cref="GetTokenAsync"/> throws; tests never get a real token.</summary>
    public Exception TokenFailure { get; set; } = new AuthException(AuthFailureKind.Unknown, "Test", "No tokens in tests.");

    public event EventHandler<TokenStatus>? StatusChanged;

    public void Set(TokenStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, status);
    }

    public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        GetTokenCount++;
        return Task.FromException<AuthToken>(TokenFailure);
    }

    public Task RefreshNowAsync(CancellationToken cancellationToken)
    {
        RefreshCount++;
        return RefreshFailure is { } ex ? Task.FromException(ex) : Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeTokenSessionFactory : ITokenSessionFactory
{
    public List<FakeTokenSession> Created { get; } = [];

    /// <summary>Runs on each new session before it is returned.</summary>
    public Action<FakeTokenSession>? Configure { get; set; }

    public FakeTokenSession? Last => Created.Count == 0 ? null : Created[^1];

    public ITokenSession Create(ConnectionProfile connection)
    {
        var s = new FakeTokenSession(connection);
        Configure?.Invoke(s);
        Created.Add(s);
        return s;
    }
}

/// <summary>Shows the device code through the prompt, then waits for the test to finish the sign-in.</summary>
internal sealed class FakeSsoSignIn(Func<ISsoSignInPrompt> prompt) : ISsoSignIn
{
    public TaskCompletionSource Completion { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Profiles { get; } = [];

    public async Task SignInAsync(string profileName, CancellationToken cancellationToken)
    {
        Profiles.Add(profileName);
        prompt().Show(new SsoVerification(profileName, "WDJB-MJHT", "https://device.sso.us-east-1.amazonaws.com/", "https://device.sso.us-east-1.amazonaws.com/?user_code=WDJB-MJHT"));
        await Completion.Task.WaitAsync(cancellationToken);
    }
}

internal sealed class FakeBrowserLauncher : IBrowserLauncher
{
    public List<Uri> Opened { get; } = [];

    public bool Result { get; set; } = true;

    public Task<bool> OpenAsync(Uri uri)
    {
        Opened.Add(uri);
        return Task.FromResult(Result);
    }
}

internal sealed class FakeClipboard : ITextClipboard
{
    public string? Text { get; private set; }

    public Task SetTextAsync(string text)
    {
        Text = text;
        return Task.CompletedTask;
    }
}
