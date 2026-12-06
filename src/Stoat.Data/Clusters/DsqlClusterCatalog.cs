using Amazon;
using Amazon.DSQL;
using Amazon.DSQL.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Core.Clusters;
using Stoat.Data.Aws;

namespace Stoat.Data.Clusters;

/// <summary>
/// Lists DSQL clusters with the AWS SDK: <c>ListClusters</c> (all pages), then <c>GetCluster</c> per cluster with
/// bounded parallelism for status, endpoint, tags and multi-region peers. One SDK client is kept per profile and
/// region and replaced when the resolver hands out new credentials (after <see cref="IAwsCredentialResolver.Invalidate"/>).
/// </summary>
/// <remarks>
/// When <c>GetCluster</c> is denied for a cluster (the identity has <c>dsql:ListClusters</c> but not
/// <c>dsql:GetCluster</c>), the cluster is still listed with status <see cref="UnknownStatus"/> and no endpoint, so the
/// UI can derive it. A cluster deleted between the two calls is dropped.
/// </remarks>
public sealed class DsqlClusterCatalog : IClusterCatalog, IDisposable
{
    public const string ListClustersAction = "dsql:ListClusters";
    public const string GetClusterAction = "dsql:GetCluster";
    public const string NameTag = "Name";
    public const string UnknownStatus = "UNKNOWN";

    private const int MaxParallelGetCluster = 4;

    private readonly IAwsCredentialResolver _resolver;
    private readonly Func<AWSCredentials, RegionEndpoint, IAmazonDSQL> _clientFactory;
    private readonly ILogger<DsqlClusterCatalog> _logger;
    private readonly Dictionary<(string Profile, string Region), ClientEntry> _clients = [];
    private readonly Lock _clientLock = new();
    private volatile bool _disposed;

    public DsqlClusterCatalog(IAwsCredentialResolver resolver, ILogger<DsqlClusterCatalog> logger)
        : this(resolver, logger, static (credentials, region) => new AmazonDSQLClient(credentials, region))
    {
    }

    /// <summary>Creates a cluster catalog using a custom <see cref="IAmazonDSQL"/> client factory.</summary>
    /// <param name="resolver">Credential resolver.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="clientFactory">Creates an SDK client for credentials and region. Tests pass a fake.</param>
    public DsqlClusterCatalog(IAwsCredentialResolver resolver, ILogger<DsqlClusterCatalog> logger, Func<AWSCredentials, RegionEndpoint, IAmazonDSQL> clientFactory)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clientFactory);
        _resolver = resolver;
        _logger = logger;
        _clientFactory = clientFactory;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClusterInfo>> ListAsync(string profileName, string region, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var credentials = await _resolver.ResolveAsync(profileName, cancellationToken).ConfigureAwait(false);
        var isSso = AwsCredentialsHelper.FindSsoCredentials(credentials) is not null;
        using var lease = AcquireClient(profileName, region, credentials);
        var client = lease.Client;

        Log.ListingClusters(_logger, profileName, region);

        List<ClusterSummary> summaries;
        try
        {
            summaries = await ListAllAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Fail(ex, profileName, region, ListClustersAction, isSso);
        }

        var results = new ClusterInfo?[summaries.Count];
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, summaries.Count),
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelGetCluster, CancellationToken = cancellationToken },
                async (i, ct) => results[i] = await DescribeAsync(client, summaries[i], region, profileName, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Fail(ex, profileName, region, GetClusterAction, isSso);
        }

        var clusters = results.OfType<ClusterInfo>().ToList();
        Log.ClustersListed(_logger, clusters.Count, profileName, region);
        return clusters;
    }

    public void Dispose()
    {
        List<ClientEntry> toDispose = [];
        lock (_clientLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _clients.Values)
            {
                entry.Retired = true;
                if (entry.ActiveCount == 0)
                {
                    toDispose.Add(entry);
                }
            }

            _clients.Clear();
        }

        foreach (var entry in toDispose)
        {
            entry.Client.Dispose();
        }
    }

    private static async Task<List<ClusterSummary>> ListAllAsync(IAmazonDSQL client, CancellationToken cancellationToken)
    {
        var all = new List<ClusterSummary>();
        string? next = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var response = await client.ListClustersAsync(new ListClustersRequest { NextToken = next }, cancellationToken).ConfigureAwait(false);
            if (response.Clusters is { } page)
            {
                all.AddRange(page.Where(c => !string.IsNullOrEmpty(c.Identifier)));
            }

            next = string.IsNullOrEmpty(response.NextToken) ? null : response.NextToken;

            // Defensive: a repeated token would loop forever.
            if (next is not null && !seenTokens.Add(next))
            {
                break;
            }
        }
        while (next is not null);

        return all;
    }

    private async Task<ClusterInfo?> DescribeAsync(IAmazonDSQL client, ClusterSummary summary, string region, string profileName, CancellationToken cancellationToken)
    {
        try
        {
            var cluster = await client.GetClusterAsync(new GetClusterRequest { Identifier = summary.Identifier }, cancellationToken).ConfigureAwait(false);
            return ToClusterInfo(summary, cluster, region);
        }
        catch (Exception ex) when (ex is AccessDeniedException or AmazonServiceException { ErrorCode: "AccessDenied" or "AccessDeniedException" })
        {
            Log.GetClusterDenied(_logger, GetClusterAction, summary.Identifier, profileName);
            return new ClusterInfo(summary.Identifier, summary.Arn ?? string.Empty, region, UnknownStatus, null, null, []);
        }
        catch (ResourceNotFoundException)
        {
            Log.ClusterGone(_logger, summary.Identifier);
            return null;
        }
    }

    internal static ClusterInfo ToClusterInfo(ClusterSummary summary, GetClusterResponse cluster, string region)
    {
        var arn = cluster.Arn ?? summary.Arn ?? string.Empty;
        string? name = null;
        if (cluster.Tags is { } tags && tags.TryGetValue(NameTag, out var tagged) && !string.IsNullOrWhiteSpace(tagged))
        {
            name = tagged;
        }

        var peers = cluster.MultiRegionProperties?.Clusters?
            .Where(p => !string.IsNullOrEmpty(p) && !string.Equals(p, arn, StringComparison.Ordinal))
            .ToList() ?? [];

        return new ClusterInfo(
            cluster.Identifier ?? summary.Identifier,
            arn,
            region,
            cluster.Status?.Value ?? UnknownStatus,
            string.IsNullOrWhiteSpace(cluster.Endpoint) ? null : cluster.Endpoint,
            name,
            peers);
    }

    private AuthException Fail(Exception ex, string profileName, string region, string action, bool isSso)
    {
        var mapped = AwsErrorMapper.Map(ex, profileName, action, isSso);
        Log.ClustersFailed(_logger, profileName, region, mapped.Kind, mapped.Code);
        return mapped;
    }

    private ClientLease AcquireClient(string profileName, string region, AWSCredentials credentials)
    {
        var key = (profileName, region);
        ClientEntry? toDispose = null;
        ClientEntry entry;
        lock (_clientLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_clients.TryGetValue(key, out var existing))
            {
                if (ReferenceEquals(existing.Credentials, credentials))
                {
                    existing.ActiveCount++;
                    return new ClientLease(this, existing);
                }

                // Credentials were re-resolved (files changed or SSO sign-in); retire the old client once in-flight calls drain.
                existing.Retired = true;
                if (existing.ActiveCount == 0)
                {
                    toDispose = existing;
                }
            }

            entry = new ClientEntry(credentials, _clientFactory(credentials, RegionEndpoint.GetBySystemName(region)));
            entry.ActiveCount++;
            _clients[key] = entry;
        }

        toDispose?.Client.Dispose();
        return new ClientLease(this, entry);
    }

    private void ReleaseClient(ClientEntry entry)
    {
        var disposeNow = false;
        lock (_clientLock)
        {
            entry.ActiveCount--;
            if (entry.Retired && entry.ActiveCount == 0)
            {
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            entry.Client.Dispose();
        }
    }

    private sealed class ClientEntry(AWSCredentials credentials, IAmazonDSQL client)
    {
        public AWSCredentials Credentials { get; } = credentials;
        public IAmazonDSQL Client { get; } = client;
        public int ActiveCount { get; set; }
        public bool Retired { get; set; }
    }

    private readonly struct ClientLease(DsqlClusterCatalog owner, ClientEntry entry) : IDisposable
    {
        public IAmazonDSQL Client => entry.Client;

        public void Dispose() => owner.ReleaseClient(entry);
    }
}
