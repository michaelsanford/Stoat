using Stoat.Core.Connections;

namespace Stoat.App.Services;

/// <summary>
/// Field names used in <see cref="FieldError.Field"/> by the connection form. They match the
/// <see cref="ConnectionProfile"/> property names so a validator can report against the model directly.
/// </summary>
public static class ConnectionFields
{
    public const string Name = nameof(ConnectionProfile.Name);
    public const string Environment = nameof(ConnectionProfile.Environment);
    public const string AwsProfile = nameof(ConnectionProfile.AwsProfile);
    public const string Region = nameof(ConnectionProfile.Region);
    public const string ClusterId = nameof(ConnectionProfile.ClusterId);
    public const string Endpoint = nameof(ConnectionProfile.Endpoint);
    public const string Port = nameof(ConnectionProfile.Port);
    public const string Database = nameof(ConnectionProfile.Database);
    public const string Username = nameof(ConnectionProfile.Username);
    public const string CustomRole = nameof(ConnectionProfile.CustomRole);
    public const string TokenLifetime = nameof(ConnectionProfile.TokenLifetime);
}

/// <summary>Validates a connection before Test and Save. Errors name a field from <see cref="ConnectionFields"/>.</summary>
public interface IConnectionValidator
{
    /// <summary>Validates a connection profile against the rules and other saved connections.</summary>
    /// <param name="candidate">The connection being created or edited.</param>
    /// <param name="others">Every other saved connection, for name uniqueness.</param>
    /// <returns>Field errors; empty when the connection is valid.</returns>
    IReadOnlyList<FieldError> Validate(ConnectionProfile candidate, IReadOnlyList<ConnectionProfile> others);
}
