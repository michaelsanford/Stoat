namespace Stoat.Core.Clusters;

/// <summary>A DSQL cluster visible to a profile in a region.</summary>
public sealed record ClusterInfo(
    string Id,
    string Arn,
    string Region,
    string Status,
    string? Endpoint,
    string? Name,
    IReadOnlyList<string> MultiRegionPeers);

/// <summary>Lists DSQL clusters for a profile and region via the AWS SDK.</summary>
public interface IClusterCatalog
{
    /// <summary>Lists visible DSQL clusters for <paramref name="profileName"/> in <paramref name="region"/>.</summary>
    /// <exception cref="Auth.AuthException">Credentials failed or access was denied.</exception>
    Task<IReadOnlyList<ClusterInfo>> ListAsync(string profileName, string region, CancellationToken cancellationToken);
}
