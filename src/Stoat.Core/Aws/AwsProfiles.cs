namespace Stoat.Core.Aws;

/// <summary>How a profile obtains credentials, shown as a badge in the profile switcher.</summary>
public enum AuthKind
{
    /// <summary>No recognised credential source (e.g. region-only profile).</summary>
    Unknown,

    /// <summary>IAM Identity Center: <c>sso_session</c> or legacy <c>sso_start_url</c>. Badge "SSO".</summary>
    Sso,

    /// <summary>Assume-role: <c>role_arn</c> with <c>source_profile</c> or <c>credential_source</c>. Badge "ROLE".</summary>
    Role,

    /// <summary>External process: <c>credential_process</c>. Badge "PROC".</summary>
    Process,

    /// <summary>Long-lived static access keys. Badge "KEYS", shown as a warning.</summary>
    Keys,

    /// <summary>Web identity token file (<c>web_identity_token_file</c> with <c>role_arn</c>). Shown as "ROLE".</summary>
    WebIdentity,
}

/// <summary>An <c>[sso-session name]</c> block from the config file.</summary>
public sealed record SsoSession(string Name, string? StartUrl, string? Region, string? RegistrationScopes);

/// <summary>
/// A profile merged from <c>~/.aws/config</c> and <c>~/.aws/credentials</c>. Metadata only: secret values
/// (access keys, session tokens) are never read into this model; <see cref="HasStaticKeys"/> records their presence.
/// </summary>
public sealed record AwsProfile
{
    public required string Name { get; init; }

    public required AuthKind Auth { get; init; }

    public string? Region { get; init; }

    /// <summary>Account id when known (<c>sso_account_id</c>, or parsed from <c>role_arn</c>).</summary>
    public string? AccountId { get; init; }

    /// <summary>Role name when known (<c>sso_role_name</c>, or the name part of <c>role_arn</c>).</summary>
    public string? RoleName { get; init; }

    public string? SsoSessionName { get; init; }

    public string? SsoStartUrl { get; init; }

    public string? SsoRegion { get; init; }

    public string? RoleArn { get; init; }

    public string? SourceProfile { get; init; }

    public string? CredentialSource { get; init; }

    /// <summary>True when the profile has an access key id (in either file). The key itself is not retained.</summary>
    public bool HasStaticKeys { get; init; }

    /// <summary>True when the profile appears in the config file.</summary>
    public bool InConfigFile { get; init; }

    /// <summary>True when the profile appears in the credentials file.</summary>
    public bool InCredentialsFile { get; init; }
}

/// <summary>Severity of a problem found while reading the AWS files.</summary>
public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>A problem found while reading the AWS files, with file and line for the UI.</summary>
public sealed record ConfigDiagnostic(DiagnosticSeverity Severity, string File, int Line, string Message);

/// <summary>An immutable view of the AWS config and credentials files at one point in time.</summary>
public sealed record AwsConfigSnapshot(
    IReadOnlyList<AwsProfile> Profiles,
    IReadOnlyDictionary<string, SsoSession> SsoSessions,
    IReadOnlyList<ConfigDiagnostic> Diagnostics,
    string? ConfigFilePath,
    string? CredentialsFilePath)
{
    public static AwsConfigSnapshot Empty { get; } =
        new([], new Dictionary<string, SsoSession>(), [], null, null);

    public AwsProfile? Find(string name) => Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
}

/// <summary>
/// The live AWS configuration: reads the files (honouring <c>AWS_CONFIG_FILE</c> and
/// <c>AWS_SHARED_CREDENTIALS_FILE</c>), watches them and raises <see cref="Changed"/> after a debounce.
/// Raised on a thread-pool thread; UI subscribers marshal to the UI thread themselves.
/// </summary>
public interface IAwsConfigSource : IDisposable
{
    AwsConfigSnapshot Current { get; }

    event EventHandler<AwsConfigSnapshot>? Changed;

    /// <summary>Re-reads both files now ("Re-read ~/.aws files").</summary>
    Task<AwsConfigSnapshot> ReloadAsync(CancellationToken cancellationToken = default);
}
