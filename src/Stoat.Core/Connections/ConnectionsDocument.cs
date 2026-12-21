using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stoat.Core.Connections;

/// <summary>
/// On-disk shape of <c>connections.json</c>. Kept separate from <see cref="ConnectionProfile"/> so the file format
/// changes only on purpose and computed members (<see cref="ConnectionProfile.Host"/>) never reach disk.
/// It has no field for any credential, and a test guards that.
/// </summary>
internal sealed class ConnectionsDocument
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<StoredConnection> Connections { get; set; } = [];
}

/// <summary>
/// The file read loosely: each connection stays raw JSON, so one record this version cannot read (a newer enum value,
/// a missing field) is skipped rather than costing every other connection.
/// </summary>
internal sealed class RawConnectionsDocument
{
    public int SchemaVersion { get; set; } = ConnectionsDocument.CurrentSchemaVersion;

    public List<JsonElement>? Connections { get; set; }
}

/// <summary>One saved connection on disk: metadata only.</summary>
internal sealed class StoredConnection
{
    public Guid Id { get; set; }

    public ConnectionKind Kind { get; set; } = ConnectionKind.Dsql;

    public string? Name { get; set; }

    public EnvironmentKind Environment { get; set; }

    public string? AwsProfile { get; set; }

    public string? Region { get; set; }

    public string? ClusterId { get; set; }

    public string? Endpoint { get; set; }

    public int? Port { get; set; }

    public string? Database { get; set; }

    public string? Username { get; set; }

    public DbRoleKind RoleKind { get; set; }

    public string? CustomRole { get; set; }

    public TimeSpan TokenLifetime { get; set; }

    public bool ReadOnly { get; set; }

    public bool ConfirmWrites { get; set; }

    public bool AutoSsoSignIn { get; set; } = true;

    public static StoredConnection From(ConnectionProfile profile) =>
        profile.IsLocalPostgres
            ? new StoredConnection
            {
                Id = profile.Id,
                Kind = ConnectionKind.LocalPostgres,
                Name = profile.Name,
                Environment = profile.Environment,
                Endpoint = profile.Endpoint,
                Port = profile.Port,
                Database = profile.Database,
                Username = profile.Username,
                ReadOnly = profile.ReadOnly,
                ConfirmWrites = profile.ConfirmWrites,
                AutoSsoSignIn = false,
            }
            : new StoredConnection
            {
                Id = profile.Id,
                Kind = ConnectionKind.Dsql,
                Name = profile.Name,
                Environment = profile.Environment,
                AwsProfile = profile.AwsProfile,
                Region = profile.Region,
                ClusterId = profile.ClusterId,
                Endpoint = profile.Endpoint,
                RoleKind = profile.RoleKind,
                CustomRole = profile.CustomRole,
                TokenLifetime = profile.TokenLifetime,
                ReadOnly = profile.ReadOnly,
                ConfirmWrites = profile.ConfirmWrites,
                AutoSsoSignIn = profile.AutoSsoSignIn,
            };

    /// <summary>Converts this persisted connection record into a validated <see cref="ConnectionProfile"/>.</summary>
    /// <exception cref="JsonException">A required field is missing or invalid.</exception>
    public ConnectionProfile ToProfile()
    {
        if (Id == Guid.Empty
            || string.IsNullOrWhiteSpace(Name)
            || !Enum.IsDefined(Environment)
            || !Enum.IsDefined(Kind))
        {
            throw new JsonException("A saved connection is missing or has an invalid required field.");
        }

        if (HasUnsafeText(Name))
        {
            throw new JsonException("A saved connection contains invalid characters.");
        }

        if (Kind == ConnectionKind.LocalPostgres)
        {
            if (string.IsNullOrWhiteSpace(Endpoint)
                || !IsSafeLocalEndpoint(Endpoint)
                || Port is not (>= 1 and <= ConnectionValidator.MaxPort)
                || string.IsNullOrWhiteSpace(Database)
                || string.IsNullOrWhiteSpace(Username))
            {
                throw new JsonException("A saved local PostgreSQL connection is missing or has an invalid required field.");
            }

            if (HasUnsafeText(Database) || HasUnsafeText(Username))
            {
                throw new JsonException("A saved connection contains invalid characters.");
            }

            return new ConnectionProfile
            {
                Id = Id,
                Kind = ConnectionKind.LocalPostgres,
                Name = Name,
                Environment = Environment,
                Endpoint = Endpoint,
                Port = Port.Value,
                Database = Database,
                Username = Username,
                ReadOnly = ReadOnly,
                ConfirmWrites = ConfirmWrites,
                AutoSsoSignIn = false,
            };
        }

        if (string.IsNullOrWhiteSpace(AwsProfile)
            || string.IsNullOrWhiteSpace(Region)
            || string.IsNullOrWhiteSpace(ClusterId)
            || !Enum.IsDefined(RoleKind))
        {
            throw new JsonException("A saved connection is missing or has an invalid required field.");
        }

        if (HasUnsafeText(AwsProfile) || HasUnsafeText(Region) || HasUnsafeText(ClusterId)
            || (Endpoint is not null && !IsSafeEndpoint(Endpoint))
            || (CustomRole is not null && HasUnsafeText(CustomRole)))
        {
            throw new JsonException("A saved connection contains invalid characters.");
        }

        var lifetime = TokenLifetime == TimeSpan.Zero
            ? ConnectionProfile.DefaultTokenLifetime
            : TokenLifetime < ConnectionValidator.MinTokenLifetime ? ConnectionValidator.MinTokenLifetime
            : TokenLifetime > ConnectionProfile.MaxTokenLifetime ? ConnectionProfile.MaxTokenLifetime
            : TokenLifetime;

        return new ConnectionProfile
        {
            Id = Id,
            Kind = ConnectionKind.Dsql,
            Name = Name,
            Environment = Environment,
            AwsProfile = AwsProfile,
            Region = Region,
            ClusterId = ClusterId,
            Endpoint = Endpoint,
            RoleKind = RoleKind,
            CustomRole = CustomRole,
            TokenLifetime = lifetime,
            ReadOnly = ReadOnly,
            ConfirmWrites = ConfirmWrites,
            AutoSsoSignIn = AutoSsoSignIn,
        };
    }

    private static bool HasUnsafeText(string value)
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

    private static bool IsSafeEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return true;
        }

        foreach (var ch in endpoint)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is ',' or ':' or '/' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeLocalEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        var hasColon = false;
        foreach (var ch in endpoint)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is ',' or '/' or '\\' or '[' or ']' or '%')
            {
                return false;
            }

            if (ch == ':')
            {
                hasColon = true;
            }
        }

        return !hasColon || (IPAddress.TryParse(endpoint, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
    }
}

/// <summary>Source-generated serializer metadata for connections, so they survive trimming.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ConnectionsDocument))]
[JsonSerializable(typeof(RawConnectionsDocument))]
[JsonSerializable(typeof(StoredConnection))]
internal sealed partial class ConnectionsJsonContext : JsonSerializerContext;
