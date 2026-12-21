using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Stoat.Core.Connections;

namespace Stoat.Core.Auth;

/// <summary>Thread-safe, in-memory password store for local PostgreSQL connections. Nothing is written to disk.</summary>
public sealed class InMemoryLocalPasswordStore : ILocalPasswordStore
{
    private readonly ConcurrentDictionary<Guid, string> _passwords = new();

    public string? GetPassword(Guid connectionId) =>
        _passwords.TryGetValue(connectionId, out var password) && password.Length > 0 ? password : null;

    public void SetPassword(Guid connectionId, string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            _passwords.TryRemove(connectionId, out _);
            return;
        }

        _passwords[connectionId] = password;
    }

    public void Remove(Guid connectionId) => _passwords.TryRemove(connectionId, out _);
}

/// <summary>
/// Resolves local PostgreSQL passwords from <c>PGPASSWORD</c>, <c>PGPASSFILE</c>, or the platform default
/// <c>.pgpass</c> / <c>pgpass.conf</c> file following libpq precedence and Unix permission checks (<c>0600</c>).
/// </summary>
public sealed class PgPassResolver
{
    private const int MaxFileBytes = 1024 * 1024;

    private readonly Func<string, string?> _getEnv;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string?> _readFile;
    private readonly Func<string, bool> _hasSafePermissions;
    private readonly Func<string?> _defaultPath;

    public static PgPassResolver Default { get; } = new();

    public PgPassResolver(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? fileExists = null,
        Func<string, string?>? readFile = null,
        Func<string, bool>? hasSafePermissions = null,
        Func<string?>? defaultPath = null)
    {
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _fileExists = fileExists ?? File.Exists;
        _readFile = readFile ?? ReadFileBounded;
        _hasSafePermissions = hasSafePermissions ?? HasSafeUnixPermissions;
        _defaultPath = defaultPath ?? GetDefaultPgPassPath;
    }

    public string? Resolve(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Resolve(connection.Host, connection.EffectivePort, connection.EffectiveDatabase, connection.DbUser);
    }

    public string? Resolve(string host, int port, string database, string username)
    {
        var envPassword = _getEnv("PGPASSWORD");
        if (!string.IsNullOrEmpty(envPassword))
        {
            return envPassword;
        }

        var path = _getEnv("PGPASSFILE");
        if (string.IsNullOrWhiteSpace(path))
        {
            path = _defaultPath();
        }

        if (string.IsNullOrWhiteSpace(path) || !_fileExists(path) || !_hasSafePermissions(path))
        {
            return null;
        }

        string? content;
        try
        {
            content = _readFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        var portText = port.ToString(CultureInfo.InvariantCulture);
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (TryParseLine(line, out var fHost, out var fPort, out var fDb, out var fUser, out var fPassword)
                && FieldMatches(fHost, host, ignoreCase: true)
                && FieldMatches(fPort, portText, ignoreCase: false)
                && FieldMatches(fDb, database, ignoreCase: false)
                && FieldMatches(fUser, username, ignoreCase: false))
            {
                return fPassword.Length > 0 ? fPassword : null;
            }
        }

        return null;
    }

    private static bool FieldMatches(string pattern, string value, bool ignoreCase) =>
        pattern == "*"
        || string.Equals(pattern, value, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool TryParseLine(
        string line,
        out string host,
        out string port,
        out string database,
        out string username,
        out string password)
    {
        host = port = database = username = password = string.Empty;
        var fields = new List<string>(5);
        var current = new StringBuilder();

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\\' && i + 1 < line.Length && line[i + 1] is ':' or '\\')
            {
                current.Append(line[++i]);
                continue;
            }

            if (ch == ':' && fields.Count < 4)
            {
                fields.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        if (fields.Count != 4)
        {
            return false;
        }

        fields.Add(current.ToString());
        host = fields[0];
        port = fields[1];
        database = fields[2];
        username = fields[3];
        password = fields[4];
        return true;
    }

    private static string? GetDefaultPgPassPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return string.IsNullOrWhiteSpace(appData) ? null : Path.Join(appData, "postgresql", "pgpass.conf");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : Path.Join(home, ".pgpass");
    }

    private static bool HasSafeUnixPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode Forbidden =
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            return (mode & Forbidden) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static string? ReadFileBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFileBytes)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// Credential session for a local PostgreSQL connection. Holds no timers and never touches AWS.
/// </summary>
public sealed class LocalPasswordSession : ILocalPasswordSession
{
    private readonly ILocalPasswordStore _passwords;
    private readonly PgPassResolver _pgPass;
    private readonly Lock _gate = new();
    private TokenStatus _status = new(TokenState.None, null, null);
    private Task _eventTail = Task.CompletedTask;
    private volatile bool _disposed;

    public LocalPasswordSession(ConnectionProfile connection, ILocalPasswordStore passwords, PgPassResolver pgPass)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(passwords);
        ArgumentNullException.ThrowIfNull(pgPass);
        Connection = connection;
        _passwords = passwords;
        _pgPass = pgPass;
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

    public string? ResolvePassword() =>
        _passwords.GetPassword(Connection.Id) ?? _pgPass.Resolve(Connection);

    public void ReportConnected() =>
        SetStatus(new TokenStatus(TokenState.Valid, null, null));

    public void ReportPasswordRequired(AuthException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        SetStatus(new TokenStatus(TokenState.PasswordRequired, null, failure));
    }

    public void ProvidePassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        _passwords.SetPassword(Connection.Id, password);
        SetStatus(new TokenStatus(TokenState.None, null, null));
    }

    public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<AuthToken>(cancellationToken);
        }

        if (ResolvePassword() is { Length: > 0 } password)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new AuthToken(password, now, DateTimeOffset.MaxValue));
        }

        return Task.FromException<AuthToken>(new AuthException(
            AuthFailureKind.PasswordRequired,
            "PasswordRequired",
            $"Server {Connection.Host}:{Connection.EffectivePort} requires a password for user '{Connection.DbUser}'."));
    }

    public async Task RefreshNowAsync(CancellationToken cancellationToken) =>
        _ = await GetTokenAsync(cancellationToken).ConfigureAwait(false);

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        return ValueTask.CompletedTask;
    }

    private void SetStatus(TokenStatus status)
    {
        lock (_gate)
        {
            if (_disposed || _status == status)
            {
                return;
            }

            _status = status;
            _eventTail = _eventTail.ContinueWith(
                static (_, state) =>
                {
                    var (session, next) = ((LocalPasswordSession, TokenStatus))state!;
                    if (!session._disposed)
                    {
                        session.StatusChanged?.Invoke(session, next);
                    }
                },
                (this, status),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }
}
