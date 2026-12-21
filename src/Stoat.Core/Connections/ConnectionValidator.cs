using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Stoat.Core.Connections;

/// <summary>
/// Field-level validation for the connection form. Each <see cref="FieldError.Field"/> is the
/// <see cref="ConnectionProfile"/> property name (for example <c>nameof(ConnectionProfile.Region)</c>), so the form can
/// place the message under the matching field. Messages are short, literal and in sentence case.
/// </summary>
public static partial class ConnectionValidator
{
    /// <summary>Shortest token lifetime the form accepts.</summary>
    public static readonly TimeSpan MinTokenLifetime = TimeSpan.FromMinutes(1);

    /// <summary>Longest PostgreSQL identifier, in bytes (NAMEDATALEN - 1).</summary>
    public const int MaxIdentifierLength = 63;

    /// <summary>Longest connection or AWS profile name accepted by the form.</summary>
    public const int MaxNameLength = 200;

    /// <summary>Highest valid TCP port.</summary>
    public const int MaxPort = 65535;

    /// <summary>Validates a connection being created or edited.</summary>
    /// <param name="connection">The connection from the form.</param>
    /// <param name="existing">Saved connections; the one with the same <see cref="ConnectionProfile.Id"/> is ignored for uniqueness.</param>
    /// <param name="knownProfiles">AWS profile names from the user's config, or null to skip the existence check.</param>
    /// <returns>Errors in form order; empty when the connection is valid.</returns>
    public static IReadOnlyList<FieldError> Validate(
        ConnectionProfile connection,
        IEnumerable<ConnectionProfile> existing,
        IReadOnlyCollection<string>? knownProfiles = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(existing);
        var errors = new List<FieldError>();

        var name = connection.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors.Add(new(nameof(ConnectionProfile.Name), "Name is required"));
        }
        else if (HasControlChars(name) || name.Length > MaxNameLength)
        {
            errors.Add(new(nameof(ConnectionProfile.Name), "Name must be at most 200 characters with no control characters"));
        }
        else if (existing.Any(c => c.Id != connection.Id && string.Equals(c.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add(new(nameof(ConnectionProfile.Name), "Name is already used by another connection"));
        }

        if (connection.IsLocalPostgres)
        {
            ValidateLocalPostgres(connection, errors);
            return errors;
        }

        if (string.IsNullOrWhiteSpace(connection.AwsProfile))
        {
            errors.Add(new(nameof(ConnectionProfile.AwsProfile), "AWS profile is required"));
        }
        else if (HasControlChars(connection.AwsProfile) || connection.AwsProfile.Length > MaxNameLength)
        {
            errors.Add(new(nameof(ConnectionProfile.AwsProfile), "AWS profile must be at most 200 characters with no control characters"));
        }
        else if (knownProfiles is not null && !knownProfiles.Contains(connection.AwsProfile, StringComparer.Ordinal))
        {
            errors.Add(new(nameof(ConnectionProfile.AwsProfile), $"No AWS profile named {connection.AwsProfile}"));
        }

        if (string.IsNullOrWhiteSpace(connection.Region))
        {
            errors.Add(new(nameof(ConnectionProfile.Region), "Region is required"));
        }
        else if (!RegionPattern().IsMatch(connection.Region))
        {
            errors.Add(new(nameof(ConnectionProfile.Region), "Region must look like ca-central-1"));
        }

        if (string.IsNullOrWhiteSpace(connection.ClusterId))
        {
            errors.Add(new(nameof(ConnectionProfile.ClusterId), "Cluster ID is required"));
        }
        else if (!ClusterIdPattern().IsMatch(connection.ClusterId))
        {
            errors.Add(new(nameof(ConnectionProfile.ClusterId), "Cluster ID must use lowercase letters, digits and hyphens"));
        }

        if (!string.IsNullOrWhiteSpace(connection.Endpoint))
        {
            if (!HostPattern().IsMatch(connection.Endpoint) || IPv4Pattern().IsMatch(connection.Endpoint))
            {
                errors.Add(new(nameof(ConnectionProfile.Endpoint), "Endpoint must be a host name, without scheme or port"));
            }
            else if (!string.IsNullOrWhiteSpace(connection.Region)
                && RegionPattern().IsMatch(connection.Region)
                && !IsDsqlHost(connection.Endpoint, connection.Region))
            {
                errors.Add(new(nameof(ConnectionProfile.Endpoint), $"Endpoint must be an Aurora DSQL host in {connection.Region}, such as id.dsql.{connection.Region}.on.aws"));
            }
        }

        if (connection.RoleKind == DbRoleKind.Custom && ValidateRole(connection.CustomRole) is { } roleError)
        {
            errors.Add(new(nameof(ConnectionProfile.CustomRole), roleError));
        }

        if (connection.TokenLifetime < MinTokenLifetime)
        {
            errors.Add(new(nameof(ConnectionProfile.TokenLifetime), "Token lifetime must be at least 1 minute"));
        }
        else if (connection.TokenLifetime > ConnectionProfile.MaxTokenLifetime)
        {
            errors.Add(new(nameof(ConnectionProfile.TokenLifetime), "Token lifetime must be at most 7 days"));
        }

        return errors;
    }

    private static void ValidateLocalPostgres(ConnectionProfile connection, List<FieldError> errors)
    {
        if (string.IsNullOrWhiteSpace(connection.Endpoint))
        {
            errors.Add(new(nameof(ConnectionProfile.Endpoint), "Host is required"));
        }
        else if (!IsLocalOrPrivateHost(connection.Endpoint))
        {
            errors.Add(new(nameof(ConnectionProfile.Endpoint), "Host must be localhost, a Docker/local hostname (.localhost, .local, .internal) or a private IP address"));
        }

        if (connection.Port is < 1 or > MaxPort)
        {
            errors.Add(new(nameof(ConnectionProfile.Port), "Port must be between 1 and 65535"));
        }

        if (string.IsNullOrWhiteSpace(connection.Database))
        {
            errors.Add(new(nameof(ConnectionProfile.Database), "Database is required"));
        }
        else if (HasControlChars(connection.Database) || Encoding.UTF8.GetByteCount(connection.Database) > MaxIdentifierLength)
        {
            errors.Add(new(nameof(ConnectionProfile.Database), "Database must be at most 63 bytes with no control characters"));
        }

        if (string.IsNullOrWhiteSpace(connection.Username))
        {
            errors.Add(new(nameof(ConnectionProfile.Username), "Username is required"));
        }
        else if (HasControlChars(connection.Username) || Encoding.UTF8.GetByteCount(connection.Username) > MaxIdentifierLength)
        {
            errors.Add(new(nameof(ConnectionProfile.Username), "Username must be at most 63 bytes with no control characters"));
        }
    }

    /// <summary>
    /// True when <paramref name="host"/> is an Aurora DSQL endpoint in <paramref name="region"/>: a public endpoint
    /// (<c>{id}.dsql.{region}.on.aws</c>, or another <c>dsql*</c> label under <c>{region}.on.aws</c>) or a PrivateLink
    /// endpoint under <c>{region}.vpce.amazonaws.com</c>. The auth token is sent to this host, so a tampered or mistyped
    /// endpoint must never receive it.
    /// </summary>
    public static bool IsDsqlHost(string? host, string? region)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(region)
            || !HostPattern().IsMatch(host) || IPv4Pattern().IsMatch(host) || !RegionPattern().IsMatch(region))
        {
            return false;
        }

        var lower = host.ToLowerInvariant();
        string suffix;
        if (lower.EndsWith($".{region}.on.aws", StringComparison.Ordinal))
        {
            suffix = $".{region}.on.aws";
        }
        else if (lower.EndsWith($".{region}.vpce.amazonaws.com", StringComparison.Ordinal))
        {
            suffix = $".{region}.vpce.amazonaws.com";
        }
        else
        {
            return false;
        }

        var labels = lower[..^suffix.Length].Split('.');
        return labels.Length >= 2 && labels.Skip(1).Any(l => l.StartsWith("dsql", StringComparison.Ordinal));
    }

    /// <summary>
    /// True when <paramref name="host"/> is a loopback, Docker/local hostname or private network IP address:
    /// <c>localhost</c>, <c>*.localhost</c>, <c>*.local</c>, <c>*.internal</c> (such as <c>host.docker.internal</c>),
    /// loopback (<c>127.0.0.0/8</c>, <c>::1</c>), RFC 1918 private IPv4 (<c>10.0.0.0/8</c>, <c>172.16.0.0/12</c>,
    /// <c>192.168.0.0/16</c>), or IPv6 ULA (<c>fc00::/7</c>). Public addresses, <c>0.0.0.0</c>, <c>::</c>, and
    /// link-local <c>169.254.0.0/16</c> (cloud metadata) are rejected.
    /// </summary>
    public static bool IsLocalOrPrivateHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return false;
        }

        foreach (var ch in host)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is ',' or '/' or '\\' or '[' or ']' or '%')
            {
                return false;
            }
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork && !IPv4Pattern().IsMatch(host))
            {
                return false;
            }

            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                return bytes[0] == 127
                    || bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168);
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return IPAddress.IsLoopback(ip) || (bytes[0] & 0xFE) == 0xFC;
            }

            return false;
        }

        if (host.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var lower = host.ToLowerInvariant();
        if (string.Equals(lower, "localhost", StringComparison.Ordinal))
        {
            return true;
        }

        if (!HostPattern().IsMatch(lower) || IPv4Pattern().IsMatch(lower))
        {
            return false;
        }

        return lower.EndsWith(".localhost", StringComparison.Ordinal)
            || lower.EndsWith(".local", StringComparison.Ordinal)
            || lower.EndsWith(".internal", StringComparison.Ordinal);
    }

    private static string? ValidateRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return "Role is required for a custom role";
        }

        if (string.Equals(role, ConnectionProfile.AdminRole, StringComparison.OrdinalIgnoreCase))
        {
            return "Choose the admin option to connect as admin";
        }

        if (!IdentifierPattern().IsMatch(role))
        {
            return "Role must be a PostgreSQL identifier: letters, digits, _ or $, starting with a letter or _";
        }

        if (role.StartsWith("pg_", StringComparison.OrdinalIgnoreCase))
        {
            return "Role names starting with pg_ are reserved";
        }

        return null;
    }

    private static bool HasControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    // Partition prefix, one or more words, a number: us-east-1, us-gov-west-1, ap-southeast-2.
    [GeneratedRegex(@"^[a-z]{2}(-[a-z]+)+-[0-9]{1,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegionPattern();

    // A DNS label, since the id becomes the first label of {id}.dsql.{region}.on.aws.
    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClusterIdPattern();

    // Multi-label DNS host name (at least two labels, no IP literals/localhost/ports/paths).
    [GeneratedRegex(@"^(?=.{1,253}\z)[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4Pattern();

    // Unquoted PostgreSQL identifier, ASCII only.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_$]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}
