namespace Stoat.Core.Connections;

/// <summary>Metadata discovered for a running local Docker PostgreSQL container. Password stays in memory only and is omitted from <see cref="ToString"/>.</summary>
public sealed record DockerPostgresContainer(
    string ContainerId,
    string ContainerName,
    string Image,
    string Host,
    int Port,
    string Database,
    string Username,
    bool TrustAuth,
    string? Password = null)
{
    public override string ToString() =>
        $"DockerPostgresContainer {{ ContainerId = {ContainerId}, ContainerName = {ContainerName}, Image = {Image}, Host = {Host}, Port = {Port}, Database = {Database}, Username = {Username}, TrustAuth = {TrustAuth} }}";
}

/// <summary>Outcome of querying the local Docker CLI for running PostgreSQL containers.</summary>
public enum DockerDiscoveryStatus
{
    Available,
    NotInstalled,
    DaemonUnavailable,
    Failed,
}

/// <summary>Result of discovering running local Docker PostgreSQL containers.</summary>
public sealed record DockerDiscoveryResult(
    DockerDiscoveryStatus Status,
    IReadOnlyList<DockerPostgresContainer> Containers,
    string? Message = null);

/// <summary>Discovers running local Docker PostgreSQL containers to pre-fill the connection form.</summary>
public interface IDockerPostgresDiscovery
{
    Task<DockerDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken);
}

/// <summary>Inert discovery used by the designer and headless runs.</summary>
public sealed class NullDockerPostgresDiscovery : IDockerPostgresDiscovery
{
    public static NullDockerPostgresDiscovery Instance { get; } = new();

    private NullDockerPostgresDiscovery()
    {
    }

    public Task<DockerDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new DockerDiscoveryResult(DockerDiscoveryStatus.NotInstalled, []));
}
