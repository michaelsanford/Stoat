using Stoat.Core.Connections;

namespace Stoat.Core.Auth;

/// <summary>
/// A DSQL auth token held in memory only. <see cref="ToString"/> never reveals the value, so accidental
/// logging or string interpolation cannot leak it.
/// </summary>
public sealed class AuthToken
{
    public AuthToken(string value, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        Value = value;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    /// <summary>The token. Pass only to the database driver as the password.</summary>
    public string Value { get; }

    public DateTimeOffset IssuedAt { get; }

    public DateTimeOffset ExpiresAt { get; }

    public TimeSpan RemainingAt(DateTimeOffset now) => ExpiresAt - now;

    public override string ToString() => $"AuthToken(expires {ExpiresAt:O})";
}

/// <summary>Why token generation or credential resolution failed.</summary>
public enum AuthFailureKind
{
    /// <summary>The AWS profile is missing or cannot produce credentials.</summary>
    ProfileNotFound,

    /// <summary>The SSO session expired or was never started: offer "Sign in with AWS SSO".</summary>
    SsoExpired,

    /// <summary>The caller lacks <c>dsql:DbConnect</c> / <c>dsql:DbConnectAdmin</c> or another IAM action.</summary>
    AccessDenied,

    /// <summary>Network or endpoint problem reaching AWS.</summary>
    Network,

    /// <summary>A credential_process or assume-role step failed.</summary>
    CredentialSource,

    /// <summary>A local PostgreSQL server requires a password that was not supplied or was rejected.</summary>
    PasswordRequired,

    Unknown,
}

/// <summary>Credential or token failure with a specific code for the UI. Messages never include secrets.</summary>
public sealed class AuthException : Exception
{
    public AuthException(AuthFailureKind kind, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Code = code;
    }

    public AuthException()
        : this(AuthFailureKind.Unknown, "Unknown", "Authentication failed.")
    {
    }

    public AuthException(string message)
        : this(AuthFailureKind.Unknown, "Unknown", message)
    {
    }

    public AuthException(string message, Exception innerException)
        : this(AuthFailureKind.Unknown, "Unknown", message, innerException)
    {
    }

    public AuthFailureKind Kind { get; }

    /// <summary>The real code: SDK error code, IAM action or SQLSTATE.</summary>
    public string Code { get; }
}

/// <summary>Generates DSQL auth tokens for a connection using the AWS SDK credential chain for its profile.</summary>
public interface IAuthTokenProvider
{
    /// <summary>Generates a fresh auth token for <paramref name="connection"/>.</summary>
    /// <exception cref="AuthException">Credentials or signing failed.</exception>
    Task<AuthToken> GenerateAsync(ConnectionProfile connection, CancellationToken cancellationToken);
}

/// <summary>Device or browser sign-in prompt raised by the SDK during SSO login.</summary>
public sealed record SsoVerification(string ProfileName, string? UserCode, string VerificationUri, string? VerificationUriComplete);

/// <summary>Shows SSO sign-in to the user (inline banner, opens the browser). Implemented by the UI.</summary>
public interface ISsoSignInPrompt
{
    void Show(SsoVerification verification);

    void Hide();
}

/// <summary>Starts an interactive SSO sign-in for a profile through the SDK.</summary>
public interface ISsoSignIn
{
    /// <summary>Runs the SDK SSO flow; completes when credentials are available again.</summary>
    Task SignInAsync(string profileName, CancellationToken cancellationToken);
}

/// <summary>Token state shown in the status bar and the auth banner.</summary>
public enum TokenState
{
    /// <summary>No token yet (not connected).</summary>
    None,

    /// <summary>Token valid and not near expiry.</summary>
    Valid,

    /// <summary>Silent refresh is in progress.</summary>
    Refreshing,

    /// <summary>Silent refresh failed and the token is near expiry: show the warning banner with countdown.</summary>
    Expiring,

    /// <summary>The token expired and could not be refreshed.</summary>
    Expired,

    /// <summary>SSO session expired: pause new queries, offer sign-in, keep tabs and results.</summary>
    SsoExpired,

    /// <summary>Local PostgreSQL requires a password before opening connections.</summary>
    PasswordRequired,
}

/// <summary>Snapshot of a connection's token state for the UI. Never carries the token value.</summary>
public sealed record TokenStatus(TokenState State, DateTimeOffset? ExpiresAt, AuthException? LastError);

/// <summary>
/// The token lifecycle for one connection: generates on first use, refreshes silently before expiry
/// (default T-60 s), and reports state for the status bar and banner. Tokens stay in memory only.
/// </summary>
public interface ITokenSession : IAsyncDisposable
{
    ConnectionProfile Connection { get; }

    TokenStatus Status { get; }

    /// <summary>Raised on a thread-pool thread whenever <see cref="Status"/> changes.</summary>
    event EventHandler<TokenStatus>? StatusChanged;

    /// <summary>A token valid for at least the safety margin, generating one if needed.</summary>
    /// <exception cref="AuthException">Generation failed; <see cref="Status"/> reflects the failure.</exception>
    Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken);

    /// <summary>"Refresh now": regenerates immediately.</summary>
    Task RefreshNowAsync(CancellationToken cancellationToken);
}

/// <summary>Session-only, in-memory password storage for local PostgreSQL connections. Never writes to disk.</summary>
public interface ILocalPasswordStore
{
    string? GetPassword(Guid connectionId);

    void SetPassword(Guid connectionId, string? password);

    void Remove(Guid connectionId);
}

/// <summary>
/// Credential session for a local PostgreSQL connection. Uses in-memory session passwords and <c>PGPASSWORD</c>/<c>.pgpass</c>
/// fallback without timers or AWS tokens.
/// </summary>
public interface ILocalPasswordSession : ITokenSession
{
    /// <summary>Returns the in-memory session password if set, otherwise checks <c>PGPASSWORD</c>/<c>.pgpass</c>.</summary>
    string? ResolvePassword();

    /// <summary>Records that the server refused login or demanded a password.</summary>
    void ReportPasswordRequired(AuthException failure);

    /// <summary>Records that a connection succeeded.</summary>
    void ReportConnected();

    /// <summary>Stores a new session password in memory and clears any pending password-required state.</summary>
    void ProvidePassword(string password);
}

/// <summary>Creates token sessions; one per active connection.</summary>
public interface ITokenSessionFactory
{
    ITokenSession Create(ConnectionProfile connection);
}
