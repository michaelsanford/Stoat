using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Aws;
using Stoat.Core.Clusters;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.Tests.Fakes;

/// <summary>Runs posted work inline, for view-model tests without a UI thread.</summary>
internal sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>
/// Queues posted work until the test drains it on its own thread, so background loads never change view models
/// while a test is reading them.
/// </summary>
internal sealed class QueueDispatcher : IUiDispatcher
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _queue = new();

    public void Post(Action action) => _queue.Enqueue(action);

    /// <summary>Runs everything queued so far, and anything that queues meanwhile.</summary>
    public void Drain()
    {
        while (_queue.TryDequeue(out var action))
        {
            action();
        }
    }

    /// <summary>Drains until <paramref name="condition"/> holds, or fails after five seconds.</summary>
    public async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Drain();
            if (condition())
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(5);
        }
    }
}

/// <summary>A clock the test moves by hand. Timers never fire on their own; tests call Tick.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly List<OneShotTimer> _oneShots = [];

    public DateTimeOffset Now { get; set; } = start;

    public int TimersCreated { get; private set; }

    /// <summary>One-shot timers (such as <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>) still waiting.</summary>
    public int PendingOneShots
    {
        get
        {
            lock (_oneShots)
            {
                return _oneShots.Count;
            }
        }
    }

    public override DateTimeOffset GetUtcNow() => Now;

    /// <summary>Timestamps follow <see cref="Now"/>, so elapsed times move only when the test advances the clock.</summary>
    public override long GetTimestamp() => Now.UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Moves the clock on and fires the one-shot timers that are now due. Periodic timers never fire.</summary>
    public void Advance(TimeSpan by)
    {
        Now += by;
        List<OneShotTimer> due;
        lock (_oneShots)
        {
            due = [.. _oneShots.Where(t => t.DueAt <= Now)];
            foreach (var t in due)
            {
                _oneShots.Remove(t);
            }
        }

        foreach (var t in due)
        {
            t.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        TimersCreated++;
        if (period != Timeout.InfiniteTimeSpan || dueTime == Timeout.InfiniteTimeSpan)
        {
            return new NoopTimer();
        }

        var timer = new OneShotTimer(this, callback, state, Now + dueTime);
        Add(timer);
        return timer;
    }

    private void Add(OneShotTimer timer)
    {
        lock (_oneShots)
        {
            _oneShots.Add(timer);
        }
    }

    private void Remove(OneShotTimer timer)
    {
        lock (_oneShots)
        {
            _oneShots.Remove(timer);
        }
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OneShotTimer(ManualTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
    {
        public DateTimeOffset DueAt { get; private set; } = dueAt;

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            owner.Remove(this);
            if (dueTime != Timeout.InfiniteTimeSpan && period == Timeout.InfiniteTimeSpan)
            {
                DueAt = owner.Now + dueTime;
                owner.Add(this);
            }

            return true;
        }

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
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

    /// <summary>When set, loading throws it (a locked or unreadable file).</summary>
    public Exception? LoadFailure { get; set; }

    /// <summary>When set, each save waits for it before writing.</summary>
    public TaskCompletionSource? SaveGate { get; set; }

    /// <summary>Every list written, in order.</summary>
    public List<IReadOnlyList<ConnectionProfile>> Writes { get; } = [];

    public Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default) =>
        LoadFailure is { } failure
            ? Task.FromException<IReadOnlyList<ConnectionProfile>>(failure)
            : Task.FromResult<IReadOnlyList<ConnectionProfile>>([.. Saved]);

    public async Task SaveAsync(IReadOnlyList<ConnectionProfile> connections, CancellationToken cancellationToken = default)
    {
        if (SaveGate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        lock (Saved)
        {
            SaveCount++;
            Writes.Add([.. connections]);
            Saved.Clear();
            Saved.AddRange(connections);
        }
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

    public string? LastPassword { get; private set; }

    public Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken) =>
        TestAsync(connection, password: null, progress, cancellationToken);

    public async Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, string? password, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
    {
        LastTested = connection;
        LastPassword = password;
        var stages = connection.IsLocalPostgres
            ? new[] { ConnectionTestStage.Connecting, ConnectionTestStage.Querying }
            : Stages;
        foreach (var stage in stages)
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

/// <summary>Configurable Docker discovery fake for view-model and UI tests.</summary>
internal sealed class FakeDockerPostgresDiscovery : IDockerPostgresDiscovery
{
    public DockerDiscoveryResult Result { get; set; } = new(DockerDiscoveryStatus.NotInstalled, []);

    public Exception? Throw { get; set; }

    public int Calls { get; private set; }

    public Task<DockerDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return Throw is { } ex ? Task.FromException<DockerDiscoveryResult>(ex) : Task.FromResult(Result);
    }
}

/// <summary>Controllable local PostgreSQL session fake for auth banner and status bar tests.</summary>
internal sealed class FakeLocalPasswordSession(ConnectionProfile connection, ILocalPasswordStore store) : ILocalPasswordSession
{
    public ConnectionProfile Connection { get; } = connection;

    public TokenStatus Status { get; private set; } = new(TokenState.None, null, null);

    public string? ProvidedPassword { get; private set; }

    public int ProvideCount { get; private set; }

    public event EventHandler<TokenStatus>? StatusChanged;

    public void Set(TokenStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, status);
    }

    public string? ResolvePassword() => store.GetPassword(Connection.Id);

    public void ReportPasswordRequired(AuthException failure) => Set(new TokenStatus(TokenState.PasswordRequired, null, failure));

    public void ReportConnected() => Set(new TokenStatus(TokenState.Valid, null, null));

    public void ProvidePassword(string password)
    {
        ProvidedPassword = password;
        ProvideCount++;
        store.SetPassword(Connection.Id, password);
        Set(new TokenStatus(TokenState.None, null, null));
    }

    public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) =>
        ResolvePassword() is { Length: > 0 } pw
            ? Task.FromResult(new AuthToken(pw, DateTimeOffset.UtcNow, DateTimeOffset.MaxValue))
            : Task.FromException<AuthToken>(new AuthException(AuthFailureKind.PasswordRequired, "PasswordRequired", "Password required."));

    public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

    /// <summary>When true, copies fail as a locked platform clipboard does.</summary>
    public bool Fails { get; set; }

    public Task<bool> SetTextAsync(string text)
    {
        if (Fails)
        {
            return Task.FromResult(false);
        }

        Text = text;
        return Task.FromResult(true);
    }
}

/// <summary>
/// A catalogue the test writes: <c>sales</c> with <c>orders</c> and <c>customers</c>, an empty <c>public</c>, and an
/// <c>audit</c> schema the role cannot read. Loads can be held with <see cref="Gate"/> or failed per key.
/// </summary>
internal sealed class FakeIntrospectorFactory : ISchemaIntrospectorFactory
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

    public List<SchemaSummary> Schemas { get; } = [new("audit", 3, false), new("public", 0, true), new("sales", 2, true)];

    public Dictionary<string, List<TableSummary>> Tables { get; } = new(StringComparer.Ordinal)
    {
        ["public"] = [],
        ["sales"] = [new("sales", "customers", TableKind.Table, 18204), new("sales", "orders", TableKind.Table, 62410)],
    };

    public Dictionary<string, Dictionary<string, TableDetail>> Details { get; } = new(StringComparer.Ordinal)
    {
        ["public"] = new(StringComparer.Ordinal),
        ["sales"] = new(StringComparer.Ordinal)
        {
            ["customers"] = new TableDetail(
                [new("id", 1, "uuid", false, true, false, null), new("email", 2, "text", false, false, true, null)],
                [new("customers_pkey", ["id"], true, true, "btree_index (id)")]),
            ["orders"] = new TableDetail(
                [
                    new("id", 1, "uuid", false, true, false, null),
                    new("customer_id", 2, "uuid", false, false, false, new ForeignKeyTarget("sales", "customers", "id")),
                    new("note", 3, "text", true, false, false, null),
                ],
                [
                    new("orders_pkey", ["id"], true, true, "btree_index (id)"),
                    new("orders_customer_idx", ["customer_id"], false, false, "btree_index (customer_id)"),
                ]),
        },
    };

    /// <summary>Failures by call key: <c>schemas</c>, <c>tables:audit</c>, <c>detail:sales</c>, <c>tables:*</c>.</summary>
    public Dictionary<string, Exception> Failures { get; } = new(StringComparer.Ordinal);

    /// <summary>When set, every load waits for it.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public int Created { get; private set; }

    public static IntrospectionException PermissionDenied(string schema) =>
        new("42501", $"permission denied for schema {schema}", $"GRANT USAGE ON SCHEMA {schema} TO stoat_reader;", null);

    public int Calls(string key)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(key);
        }
    }

    public ISchemaIntrospector Create(ITokenSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Created++;
        return new Introspector(this, session.Connection);
    }

    private async Task Enter(string key, CancellationToken cancellationToken)
    {
        TaskCompletionSource? gate;
        Exception? failure;
        lock (_gate)
        {
            _calls[key] = _calls.GetValueOrDefault(key) + 1;
            gate = Gate;
            failure = Failures.GetValueOrDefault(key);
        }

        if (gate is not null)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    private sealed class Introspector(FakeIntrospectorFactory owner, ConnectionProfile connection) : ISchemaIntrospector
    {
        public ConnectionProfile Connection { get; } = connection;

        public async Task<IReadOnlyList<SchemaSummary>> ListSchemasAsync(CancellationToken cancellationToken)
        {
            await owner.Enter("schemas", cancellationToken);
            return [.. owner.Schemas];
        }

        public async Task<IReadOnlyList<TableSummary>> ListTablesAsync(string? schema, CancellationToken cancellationToken)
        {
            await owner.Enter("tables:" + (schema ?? "*"), cancellationToken);
            if (schema is null)
            {
                return [.. owner.Tables.Values.SelectMany(t => t)];
            }

            if (owner.Schemas.FirstOrDefault(s => s.Name == schema) is { HasUsage: false })
            {
                throw PermissionDenied(schema);
            }

            return [.. owner.Tables.GetValueOrDefault(schema) ?? []];
        }

        public async Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken)
        {
            await owner.Enter("detail:" + schema, cancellationToken);
            return new SchemaDetail(schema, owner.Details.GetValueOrDefault(schema) ?? new Dictionary<string, TableDetail>(StringComparer.Ordinal));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Records saves; <see cref="NextPath"/> null stands for a cancelled file picker.</summary>
internal sealed class FakeSqlFileSaver : ISqlFileSaver
{
    public List<(string Path, string Text)> Saved { get; } = [];

    public string? NextPath { get; set; } = "C:/acme/query.sql";

    public Exception? Failure { get; set; }

    public Task<string?> SaveAsync(string suggestedName, string? existingPath, string text)
    {
        if (Failure is { } failure)
        {
            return Task.FromException<string?>(failure);
        }

        var path = existingPath ?? NextPath;
        if (path is not null)
        {
            Saved.Add((path, text));
        }

        return Task.FromResult(path);
    }
}
