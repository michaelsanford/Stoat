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
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<StoredConnection> Connections { get; set; } = [];
}

/// <summary>One saved connection on disk: metadata only.</summary>
internal sealed class StoredConnection
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public EnvironmentKind Environment { get; set; }

    public string? AwsProfile { get; set; }

    public string? Region { get; set; }

    public string? ClusterId { get; set; }

    public string? Endpoint { get; set; }

    public DbRoleKind RoleKind { get; set; }

    public string? CustomRole { get; set; }

    public TimeSpan TokenLifetime { get; set; }

    public bool ReadOnly { get; set; }

    public bool ConfirmWrites { get; set; }

    public static StoredConnection From(ConnectionProfile profile) => new()
    {
        Id = profile.Id,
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
    };

    /// <exception cref="JsonException">A required field is missing.</exception>
    public ConnectionProfile ToProfile()
    {
        if (Id == Guid.Empty || Name is null || AwsProfile is null || Region is null || ClusterId is null)
        {
            throw new JsonException("A saved connection is missing a required field.");
        }

        return new ConnectionProfile
        {
            Id = Id,
            Name = Name,
            Environment = Environment,
            AwsProfile = AwsProfile,
            Region = Region,
            ClusterId = ClusterId,
            Endpoint = Endpoint,
            RoleKind = RoleKind,
            CustomRole = CustomRole,
            TokenLifetime = TokenLifetime == TimeSpan.Zero ? ConnectionProfile.DefaultTokenLifetime : TokenLifetime,
            ReadOnly = ReadOnly,
            ConfirmWrites = ConfirmWrites,
        };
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
internal sealed partial class ConnectionsJsonContext : JsonSerializerContext;
