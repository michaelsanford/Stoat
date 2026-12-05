using System.Collections.Concurrent;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Aws;

namespace Stoat.Data.Tests;

internal static class Profiles
{
    public static ConnectionProfile Create(
        DbRoleKind role = DbRoleKind.Admin,
        string? customRole = null,
        bool readOnly = false,
        TimeSpan? lifetime = null,
        string? endpoint = null) =>
        new()
        {
            Id = Guid.Parse("6f1c2a52-7d0e-4d43-9a43-3f2b8d1c0a11"),
            Name = "orders-dev",
            Environment = EnvironmentKind.Dev,
            AwsProfile = "dev",
            Region = "us-east-1",
            ClusterId = "abcdefghijklmnopqrstuvwxyz",
            Endpoint = endpoint,
            RoleKind = role,
            CustomRole = customRole,
            ReadOnly = readOnly,
            TokenLifetime = lifetime ?? ConnectionProfile.DefaultTokenLifetime,
        };
}

/// <summary>Captures formatted log lines so tests can assert nothing secret is written.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));

    public string AllText => string.Join('\n', Entries.Select(e => e.Message));
}

internal sealed class FakeResolver : IAwsCredentialResolver
{
    public AWSCredentials Credentials { get; set; } = new BasicAWSCredentials("test-access-key", "test-secret-key");

    public Exception? ResolveError { get; set; }

    public Exception? EnsureError { get; set; }

    public int InvalidateCalls { get; private set; }

    public List<(string Profile, bool Interactive)> Calls { get; } = [];

    public Task<AWSCredentials> ResolveAsync(string profileName, CancellationToken cancellationToken) =>
        ResolveAsync(profileName, false, cancellationToken);

    public Task<AWSCredentials> ResolveAsync(string profileName, bool allowInteractiveSignIn, CancellationToken cancellationToken)
    {
        Calls.Add((profileName, allowInteractiveSignIn));
        return ResolveError is null ? Task.FromResult(Credentials) : Task.FromException<AWSCredentials>(ResolveError);
    }

    public Task<AWSCredentials> EnsureCredentialsAsync(string profileName, CancellationToken cancellationToken) =>
        EnsureError is null ? ResolveAsync(profileName, cancellationToken) : Task.FromException<AWSCredentials>(EnsureError);

    public void Invalidate(string? profileName = null) => InvalidateCalls++;
}

internal sealed class FakePrompt : ISsoSignInPrompt
{
    public List<SsoVerification> Shown { get; } = [];

    public int HideCalls { get; private set; }

    public void Show(SsoVerification verification) => Shown.Add(verification);

    public void Hide() => HideCalls++;
}

internal sealed class FakeBrowser : IBrowserLauncher
{
    public List<Uri> Opened { get; } = [];

    public bool Result { get; set; } = true;

    public bool TryOpen(Uri uri)
    {
        Opened.Add(uri);
        return Result;
    }
}

internal sealed class FakeTokenSession(ConnectionProfile connection) : ITokenSession
{
    public ConnectionProfile Connection { get; } = connection;

    public TokenStatus Status { get; } = new(TokenState.None, null, null);

    public event EventHandler<TokenStatus>? StatusChanged
    {
        add { }
        remove { }
    }

    public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AuthToken("session-token-value", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(15)));

    public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// SSO credentials whose refresh is simulated: no network and no SSO cache access. The SDK constructor only builds
/// clients; it does not call AWS.
/// </summary>
internal sealed class SimulatedSsoCredentials(Func<SimulatedSsoCredentials, Task<RefreshingAWSCredentials.CredentialsRefreshState>> refresh)
    : SSOAWSCredentials("111122223333", "us-east-1", "Developer", "https://example.awsapps.com/start")
{
    protected override Task<CredentialsRefreshState> GenerateNewCredentialsAsync() => refresh(this);

    protected override CredentialsRefreshState GenerateNewCredentials() => refresh(this).GetAwaiter().GetResult();

    public static CredentialsRefreshState Fresh() =>
        new(new ImmutableCredentials("test-access-key", "test-secret-key", "test-session-token"), DateTime.UtcNow.AddHours(1));
}
