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
