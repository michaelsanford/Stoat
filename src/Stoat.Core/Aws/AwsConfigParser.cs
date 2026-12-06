namespace Stoat.Core.Aws;

/// <summary>
/// Turns the text of the AWS shared config and credentials files into an <see cref="AwsConfigSnapshot"/>, following
/// the AWS CLI and SDK rules for section names, merging and credential-source precedence. Pure and thread-safe.
/// </summary>
/// <remarks>
/// Secret values (<c>aws_access_key_id</c>, <c>aws_secret_access_key</c>, <c>aws_session_token</c>) are redacted by
/// the tokenizer and never reach the snapshot or its diagnostics; only <see cref="AwsProfile.HasStaticKeys"/>
/// records that keys exist.
/// </remarks>
public static class AwsConfigParser
{
    /// <summary>Name of the default profile.</summary>
    public const string DefaultProfileName = "default";

    /// <summary>Keys whose values are secrets and are never retained.</summary>
    internal static readonly IReadOnlySet<string> SecretKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "aws_access_key_id",
        "aws_secret_access_key",
        "aws_session_token",
    };

    private const string ConfigLabel = "config";
    private const string CredentialsLabel = "credentials";

    // Non-profile sections the AWS CLI itself uses in the config file; ignored without comment.
    private static readonly HashSet<string> KnownNonProfileSections = new(StringComparer.Ordinal) { "plugins", "preview" };

    /// <summary>Parses both files. Either text may be null (file missing). Paths label diagnostics and the snapshot.</summary>
    public static AwsConfigSnapshot Parse(string? configText, string? credentialsText, string? configPath, string? credentialsPath)
    {
        var configFile = configPath ?? ConfigLabel;
        var credentialsFile = credentialsPath ?? CredentialsLabel;
        var diagnostics = new List<ConfigDiagnostic>();

        var configDoc = AwsIniReader.Read(configText, SecretKeys);
        var credentialsDoc = AwsIniReader.Read(credentialsText, SecretKeys);
        AddIssues(diagnostics, configFile, configDoc);
        AddIssues(diagnostics, credentialsFile, credentialsDoc);

        var profiles = new Dictionary<string, RawProfile>(StringComparer.Ordinal);
        var sessions = new Dictionary<string, RawSection>(StringComparer.Ordinal);
        CollectConfig(configDoc, configFile, profiles, sessions, diagnostics);
        CollectCredentials(credentialsDoc, credentialsFile, profiles, diagnostics);

        var ssoSessions = new Dictionary<string, SsoSession>(StringComparer.Ordinal);
        foreach (var (name, section) in sessions)
        {
            var session = new SsoSession(
                name,
                section.Get("sso_start_url"),
                section.Get("sso_region"),
                section.Get("sso_registration_scopes"));
            if (session.StartUrl is null)
            {
                diagnostics.Add(Warn(section.Header, $"sso-session '{name}' has no sso_start_url."));
            }

            if (session.Region is null)
            {
                diagnostics.Add(Warn(section.Header, $"sso-session '{name}' has no sso_region."));
            }

            ssoSessions.Add(name, session);
        }

        var ordered = profiles.Values
            .OrderBy(p => p.Name == DefaultProfileName ? 0 : 1)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        var result = new List<AwsProfile>(ordered.Count);
        foreach (var raw in ordered)
        {
            result.Add(Build(raw, ssoSessions, profiles, diagnostics));
        }

        return new AwsConfigSnapshot(result, ssoSessions, diagnostics, configPath, credentialsPath);
    }

    private static void AddIssues(List<ConfigDiagnostic> diagnostics, string file, IniDocument doc)
    {
        foreach (var issue in doc.Issues)
        {
            diagnostics.Add(new ConfigDiagnostic(DiagnosticSeverity.Warning, file, issue.Line, issue.Message));
        }
    }

    private static void CollectConfig(
        IniDocument doc,
        string file,
        Dictionary<string, RawProfile> profiles,
        Dictionary<string, RawSection> sessions,
        List<ConfigDiagnostic> diagnostics)
    {
        // [profile default] takes precedence over [default] wherever each appears, so apply [default] first.
        var deferred = new List<(string Name, IniSection Section)>();
        foreach (var section in doc.Sections)
        {
            var header = section.Header;
            var at = new Location(file, section.Line);
            if (header == DefaultProfileName)
            {
                Merge(profiles, DefaultProfileName, section, file, inConfig: true);
            }
            else if (TrySplitPrefix(header, "profile", out var rest))
            {
                var name = Unquote(rest);
                if (name.Length == 0 || name.Any(char.IsWhiteSpace))
                {
                    diagnostics.Add(Warn(at, "Profile section has an invalid name; it is ignored."));
                    continue;
                }

                deferred.Add((name, section));
            }
            else if (TrySplitPrefix(header, "sso-session", out rest))
            {
                var name = Unquote(rest);
                if (name.Length == 0 || name.Any(char.IsWhiteSpace))
                {
                    diagnostics.Add(Warn(at, "sso-session section has an invalid name; it is ignored."));
                    continue;
                }

                if (!sessions.TryGetValue(name, out var raw))
                {
                    raw = new RawSection(at);
                    sessions.Add(name, raw);
                }

                raw.Apply(section, file);
            }
            else if (TrySplitPrefix(header, "services", out _) || KnownNonProfileSections.Contains(header))
            {
                // Service endpoint overrides and CLI settings: not used by Stoat.
            }
            else
            {
                diagnostics.Add(new ConfigDiagnostic(
                    DiagnosticSeverity.Info,
                    file,
                    section.Line,
                    $"Section [{header}] is not a profile in the config file; use [profile {header}]. It is ignored."));
            }
        }

        foreach (var (name, section) in deferred)
        {
            Merge(profiles, name, section, file, inConfig: true);
        }
    }

    private static void CollectCredentials(
        IniDocument doc,
        string file,
        Dictionary<string, RawProfile> profiles,
        List<ConfigDiagnostic> diagnostics)
    {
        foreach (var section in doc.Sections)
        {
            if (TrySplitPrefix(section.Header, "profile", out _))
            {
                diagnostics.Add(Warn(
                    new Location(file, section.Line),
                    "The credentials file names profiles without the 'profile' prefix; this section is ignored."));
                continue;
            }

            Merge(profiles, section.Header, section, file, inConfig: false);
        }
    }

    private static void Merge(Dictionary<string, RawProfile> profiles, string name, IniSection section, string file, bool inConfig)
    {
        if (!profiles.TryGetValue(name, out var raw))
        {
            raw = new RawProfile(name, new Location(file, section.Line));
            profiles.Add(name, raw);
        }

        if (inConfig)
        {
            raw.InConfig = true;
        }
        else
        {
            raw.InCredentials = true;
        }

        raw.Apply(section, file);
    }

    private static AwsProfile Build(
        RawProfile raw,
        Dictionary<string, SsoSession> sessions,
        Dictionary<string, RawProfile> profiles,
        List<ConfigDiagnostic> diagnostics)
    {
        var roleArn = raw.Get("role_arn");
        var sourceProfile = raw.Get("source_profile");
        var credentialSource = raw.Get("credential_source");
        var ssoSessionName = raw.Get("sso_session");
        var legacyStartUrl = raw.Get("sso_start_url");
        var hasKeys = raw.Get("aws_access_key_id") is not null;

        var auth = roleArn is not null && raw.Get("web_identity_token_file") is not null ? AuthKind.WebIdentity
            : roleArn is not null ? AuthKind.Role
            : ssoSessionName is not null || legacyStartUrl is not null ? AuthKind.Sso
            : raw.Get("credential_process") is not null ? AuthKind.Process
            : hasKeys ? AuthKind.Keys
            : AuthKind.Unknown;

        string? accountId = null;
        string? roleName = null;
        string? ssoStartUrl = null;
        string? ssoRegion = null;

        if (auth is AuthKind.Role or AuthKind.WebIdentity)
        {
            if (TryParseRoleArn(roleArn!, out var account, out var name))
            {
                accountId = account;
                roleName = name;
            }
            else
            {
                diagnostics.Add(Warn(raw.LocationOf("role_arn"), $"Profile '{raw.Name}' has a role_arn that is not an IAM role ARN."));
            }

            if (auth == AuthKind.Role)
            {
                CheckRoleSource(raw, sourceProfile, credentialSource, profiles, diagnostics);
            }
        }
        else if (auth == AuthKind.Sso)
        {
            accountId = raw.Get("sso_account_id");
            roleName = raw.Get("sso_role_name");
            if (ssoSessionName is not null)
            {
                if (sessions.TryGetValue(ssoSessionName, out var session))
                {
                    ssoStartUrl = session.StartUrl;
                    ssoRegion = session.Region;
                    if (legacyStartUrl is not null && session.StartUrl is not null &&
                        !string.Equals(legacyStartUrl, session.StartUrl, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Warn(
                            raw.LocationOf("sso_start_url"),
                            $"Profile '{raw.Name}' has an sso_start_url that differs from sso-session '{ssoSessionName}'."));
                    }
                }
                else
                {
                    ssoStartUrl = legacyStartUrl;
                    ssoRegion = raw.Get("sso_region");
                    diagnostics.Add(Warn(
                        raw.LocationOf("sso_session"),
                        $"Profile '{raw.Name}' refers to sso-session '{ssoSessionName}', which is not defined."));
                }
            }
            else
            {
                ssoStartUrl = legacyStartUrl;
                ssoRegion = raw.Get("sso_region");
                if (ssoRegion is null)
                {
                    diagnostics.Add(Warn(raw.Header, $"SSO profile '{raw.Name}' has no sso_region."));
                }
            }

            if (accountId is null || roleName is null)
            {
                diagnostics.Add(Warn(raw.Header, $"SSO profile '{raw.Name}' needs both sso_account_id and sso_role_name."));
            }
        }

        return new AwsProfile
        {
            Name = raw.Name,
            Auth = auth,
            Region = raw.Get("region"),
            AccountId = accountId,
            RoleName = roleName,
            SsoSessionName = ssoSessionName,
            SsoStartUrl = ssoStartUrl,
            SsoRegion = ssoRegion,
            RoleArn = roleArn,
            SourceProfile = sourceProfile,
            CredentialSource = credentialSource,
            HasStaticKeys = hasKeys,
            InConfigFile = raw.InConfig,
            InCredentialsFile = raw.InCredentials,
        };
    }

    private static void CheckRoleSource(
        RawProfile raw,
        string? sourceProfile,
        string? credentialSource,
        Dictionary<string, RawProfile> profiles,
        List<ConfigDiagnostic> diagnostics)
    {
        if (sourceProfile is null)
        {
            if (credentialSource is null)
            {
                diagnostics.Add(Warn(
                    raw.LocationOf("role_arn"),
                    $"Role profile '{raw.Name}' needs source_profile or credential_source."));
            }

            return;
        }

        if (credentialSource is not null)
        {
            diagnostics.Add(Warn(
                raw.LocationOf("credential_source"),
                $"Role profile '{raw.Name}' sets both source_profile and credential_source; use one."));
        }

        if (!profiles.ContainsKey(sourceProfile))
        {
            diagnostics.Add(Warn(
                raw.LocationOf("source_profile"),
                $"Role profile '{raw.Name}' uses source_profile '{sourceProfile}', which does not exist."));
            return;
        }

        // Follow the chain as the SDK does: it continues through profiles that themselves assume a role, and a
        // profile may name itself as its source only when it also has static keys.
        var chain = new List<string> { raw.Name };
        var visited = new HashSet<string>(StringComparer.Ordinal) { raw.Name };
        var current = raw;
        while (current.Get("source_profile") is { } next && profiles.TryGetValue(next, out var nextProfile))
        {
            if (visited.Contains(next))
            {
                if (next == current.Name && current.Get("aws_access_key_id") is not null)
                {
                    return;
                }

                chain.Add(next);
                diagnostics.Add(Warn(
                    raw.LocationOf("source_profile"),
                    $"Role profile '{raw.Name}' has a source_profile cycle: {string.Join(" -> ", chain)}."));
                return;
            }

            visited.Add(next);
            chain.Add(next);
            if (nextProfile.Get("role_arn") is null)
            {
                return;
            }

            current = nextProfile;
        }
    }

    /// <summary>Parses <c>arn:&lt;partition&gt;:iam::&lt;account&gt;:role/&lt;path/&gt;name</c>.</summary>
    internal static bool TryParseRoleArn(string arn, out string? accountId, out string? roleName)
    {
        accountId = null;
        roleName = null;
        var parts = arn.Split(':', 6);
        if (parts.Length != 6 || parts[0] != "arn" || parts[1].Length == 0 || parts[2] != "iam" || parts[3].Length != 0 ||
            parts[4].Length != 12 || !parts[4].All(char.IsAsciiDigit) || !parts[5].StartsWith("role/", StringComparison.Ordinal))
        {
            return false;
        }

        var name = parts[5][(parts[5].LastIndexOf('/') + 1)..];
        if (name.Length == 0)
        {
            return false;
        }

        accountId = parts[4];
        roleName = name;
        return true;
    }

    /// <summary>True when <paramref name="header"/> is <paramref name="prefix"/> alone or followed by whitespace.</summary>
    private static bool TrySplitPrefix(string header, string prefix, out string rest)
    {
        rest = string.Empty;
        if (!header.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (header.Length == prefix.Length)
        {
            return true;
        }

        if (!char.IsWhiteSpace(header[prefix.Length]))
        {
            return false;
        }

        rest = header[prefix.Length..].Trim();
        return true;
    }

    private static string Unquote(string name) =>
        name.Length >= 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1].Trim() : name;

    private static ConfigDiagnostic Warn(Location at, string message) =>
        new(DiagnosticSeverity.Warning, at.File, at.Line, message);

    private readonly record struct Location(string File, int Line);

    private readonly record struct Located(string Value, Location At);

    /// <summary>Values merged from one or more sections; later values win.</summary>
    private class RawSection(Location header)
    {
        private readonly Dictionary<string, Located> _values = new(StringComparer.Ordinal);

        public Location Header { get; } = header;

        public void Apply(IniSection section, string file)
        {
            foreach (var property in section.Properties.Values)
            {
                _values[property.Key] = new Located(property.Value, new Location(file, property.Line));
            }
        }

        /// <summary>The trimmed value, or null when absent or empty.</summary>
        public string? Get(string key) =>
            _values.TryGetValue(key, out var v) && v.Value.Length > 0 ? v.Value : null;

        public Location LocationOf(string key) => _values.TryGetValue(key, out var v) ? v.At : Header;
    }

    private sealed class RawProfile(string name, Location header) : RawSection(header)
    {
        public string Name { get; } = name;

        public bool InConfig { get; set; }

        public bool InCredentials { get; set; }
    }
}
