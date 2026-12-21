using System.Collections.Concurrent;
using System.Reflection;
using Amazon;
using Amazon.DSQL;
using Amazon.DSQL.Model;
using Amazon.Runtime;
using Stoat.Core.Auth;
using Stoat.Data.Clusters;

namespace Stoat.Data.Tests;

/// <summary>A minimal <see cref="IAmazonDSQL"/> built with <see cref="DispatchProxy"/>: only the calls the catalog makes.</summary>
public class FakeDsql : DispatchProxy
{
    public Func<ListClustersRequest, ListClustersResponse> List { get; set; } = _ => new ListClustersResponse();

    public Func<GetClusterRequest, GetClusterResponse> Get { get; set; } = r => new GetClusterResponse { Identifier = r.Identifier };

    public Func<GetClusterRequest, Task<GetClusterResponse>>? GetTask { get; set; }

    public ConcurrentQueue<string?> ListTokens { get; } = new();

    public int Disposed { get; private set; }

    public int MaxConcurrentGets { get; private set; }

    private readonly Lock _gate = new();
    private int _concurrentGets;

    public static (IAmazonDSQL Client, FakeDsql Fake) Create()
    {
        var client = DispatchProxy.Create<IAmazonDSQL, FakeDsql>();
        return (client, (FakeDsql)client);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(IAmazonDSQL.ListClustersAsync):
                var list = (ListClustersRequest)args![0]!;
                ListTokens.Enqueue(list.NextToken);
                return Run(() => List(list));
            case nameof(IAmazonDSQL.GetClusterAsync):
                return GetAsync((GetClusterRequest)args![0]!);
            case nameof(IDisposable.Dispose):
                Disposed++;
                return null;
            default:
                throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private static async Task<T> Run<T>(Func<T> f)
    {
        await Task.CompletedTask;
        return f();
    }

    private async Task<GetClusterResponse> GetAsync(GetClusterRequest request)
    {
        var now = Interlocked.Increment(ref _concurrentGets);
        lock (_gate)
        {
            MaxConcurrentGets = Math.Max(MaxConcurrentGets, now);
        }

        try
        {
            if (GetTask is not null)
            {
                return await GetTask(request);
            }

            await Task.Delay(5);
            return Get(request);
        }
        finally
        {
            Interlocked.Decrement(ref _concurrentGets);
        }
    }
}

public sealed class DsqlClusterCatalogTests
{
    private const string Region = "us-east-1";
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string C = "cccccccccccccccccccccccccc";
    private const string D = "dddddddddddddddddddddddddd";
    private const string Z = "zzzzzzzzzzzzzzzzzzzzzzzzzz";

    private readonly FakeResolver _resolver = new();
    private readonly ListLogger<DsqlClusterCatalog> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Arn(string id, string region = Region) => $"arn:aws:dsql:{region}:111122223333:cluster/{id}";

    private static ClusterSummary Summary(string id) => new() { Identifier = id, Arn = Arn(id) };

    private DsqlClusterCatalog Catalog(IAmazonDSQL client, List<(AWSCredentials, RegionEndpoint)>? created = null) =>
        new(_resolver, _logger, (credentials, region) =>
        {
            created?.Add((credentials, region));
            return client;
        });

    [Fact]
    public async Task ListsEveryPage()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = r => r.NextToken switch
        {
            null => new ListClustersResponse { Clusters = [Summary(A), Summary(B)], NextToken = "p2" },
            "p2" => new ListClustersResponse { Clusters = [Summary(C)], NextToken = "p3" },
            _ => new ListClustersResponse { Clusters = [Summary(D)] },
        };
        using var catalog = Catalog(client);

        var clusters = await catalog.ListAsync("dev", Region, Ct);

        Assert.Equal([A, B, C, D], clusters.Select(c => c.Id));
        Assert.Equal([null, "p2", "p3"], fake.ListTokens);
    }

    [Fact]
    public async Task MergesGetClusterDetailsAndNameTag()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = _ => new ListClustersResponse { Clusters = [Summary(A), Summary(B)] };
        fake.Get = r => r.Identifier == A
            ? new GetClusterResponse
            {
                Identifier = A,
                Arn = Arn(A),
                Status = ClusterStatus.ACTIVE,
                Endpoint = "a.dsql.us-east-1.on.aws",
                Tags = new Dictionary<string, string> { ["Name"] = "orders", ["team"] = "data" },
                MultiRegionProperties = new MultiRegionProperties { Clusters = [Arn(A), Arn(Z, "us-east-2")], WitnessRegion = "us-west-2" },
            }
            : new GetClusterResponse { Identifier = B, Arn = Arn(B), Status = ClusterStatus.CREATING };
        using var catalog = Catalog(client);

        var clusters = await catalog.ListAsync("dev", Region, Ct);

        var a = clusters[0];
        Assert.Equal("orders", a.Name);
        Assert.Equal("ACTIVE", a.Status);
        Assert.Equal("a.dsql.us-east-1.on.aws", a.Endpoint);
        Assert.Equal(Region, a.Region);
        Assert.Equal([Arn(Z, "us-east-2")], a.MultiRegionPeers);

        var b = clusters[1];
        Assert.Null(b.Name);
        Assert.Null(b.Endpoint);
        Assert.Equal("CREATING", b.Status);
        Assert.Empty(b.MultiRegionPeers);
    }

    [Fact]
    public async Task GetClusterRunsWithBoundedParallelism()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = _ => new ListClustersResponse { Clusters = [.. Enumerable.Range(0, 20).Select(i => Summary($"c{i:D25}"))] };
        using var catalog = Catalog(client);

        var clusters = await catalog.ListAsync("dev", Region, Ct);

        Assert.Equal(20, clusters.Count);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"c{i:D25}"), clusters.Select(c => c.Id));
        Assert.InRange(fake.MaxConcurrentGets, 1, 4);
    }

    [Fact]
    public async Task ListDeniedNamesTheIamAction()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = _ => throw new AccessDeniedException("User is not authorized to perform: dsql:ListClusters");
        using var catalog = Catalog(client);

        var ex = await Assert.ThrowsAsync<AuthException>(() => catalog.ListAsync("dev", Region, Ct));

        Assert.Equal(AuthFailureKind.AccessDenied, ex.Kind);
        Assert.Equal("dsql:ListClusters", ex.Code);
    }

    [Fact]
    public async Task GetClusterDeniedStillListsTheCluster()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = _ => new ListClustersResponse { Clusters = [Summary(A)] };
        fake.Get = _ => throw new AccessDeniedException("no");
        using var catalog = Catalog(client);

        var cluster = Assert.Single(await catalog.ListAsync("dev", Region, Ct));

        Assert.Equal(DsqlClusterCatalog.UnknownStatus, cluster.Status);
        Assert.Equal(Arn(A), cluster.Arn);
    }

    [Fact]
    public async Task ClusterDeletedDuringListingIsDropped()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = _ => new ListClustersResponse { Clusters = [Summary(A), Summary(B)] };
        fake.Get = r => r.Identifier == A ? throw new ResourceNotFoundException("gone") : new GetClusterResponse { Identifier = B };
        using var catalog = Catalog(client);

        Assert.Equal(B, Assert.Single(await catalog.ListAsync("dev", Region, Ct)).Id);
    }

    [Fact]
    public async Task OtherGetClusterFailuresAreMapped()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = _ => new ListClustersResponse { Clusters = [Summary(A)] };
        fake.Get = _ => throw new AmazonDSQLException("bad", ErrorType.Sender, "UnrecognizedClientException", "rid", System.Net.HttpStatusCode.BadRequest);
        using var catalog = Catalog(client);

        var ex = await Assert.ThrowsAsync<AuthException>(() => catalog.ListAsync("dev", Region, Ct));

        Assert.Equal("UnrecognizedClientException", ex.Code);
    }

    [Fact]
    public async Task ReusesTheClientUntilCredentialsChange()
    {
        var (client, _) = FakeDsql.Create();
        var created = new List<(AWSCredentials, RegionEndpoint)>();
        using var catalog = Catalog(client, created);

        await catalog.ListAsync("dev", Region, Ct);
        await catalog.ListAsync("dev", Region, Ct);
        Assert.Single(created);
        Assert.Equal(RegionEndpoint.USEast1, created[0].Item2);

        await catalog.ListAsync("dev", "eu-west-1", Ct);
        Assert.Equal(2, created.Count);

        _resolver.Credentials = new BasicAWSCredentials("test-access-key-2", "test-secret-key-2");
        await catalog.ListAsync("dev", Region, Ct);
        Assert.Equal(3, created.Count);
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        var (client, fake) = FakeDsql.Create();
        using var cts = new CancellationTokenSource();
        fake.List = _ =>
        {
            cts.Cancel();
            return new ListClustersResponse { Clusters = [Summary(A)] };
        };
        using var catalog = Catalog(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ListAsync("dev", Region, cts.Token));
    }

    [Fact]
    public async Task RepeatedNextTokenStopsPaginationLoop()
    {
        var (client, fake) = FakeDsql.Create();
        fake.List = r => r.NextToken switch
        {
            null => new ListClustersResponse { Clusters = [Summary(A)], NextToken = "same" },
            "same" => new ListClustersResponse { Clusters = [Summary(B)], NextToken = "same" },
            _ => new ListClustersResponse(),
        };
        using var catalog = Catalog(client);

        var clusters = await catalog.ListAsync("dev", Region, Ct);

        Assert.Equal([A, B], clusters.Select(c => c.Id));
        Assert.Equal([null, "same"], fake.ListTokens);
    }

    [Fact]
    public async Task CredentialRotationDefersDisposalUntilInFlightCallFinishes()
    {
        var (client1, fake1) = FakeDsql.Create();
        var (client2, _) = FakeDsql.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fake1.List = _ => new ListClustersResponse { Clusters = [Summary(A)] };
        fake1.GetTask = async r =>
        {
            started.TrySetResult();
            await release.Task;
            return new GetClusterResponse { Identifier = r.Identifier };
        };

        var created = 0;
        using var catalog = new DsqlClusterCatalog(_resolver, _logger, (_, _) => Interlocked.Increment(ref created) == 1 ? client1 : client2);

        var inflight = catalog.ListAsync("dev", Region, Ct);
        await started.Task;

        // Swap credentials while client1 still has an active lease.
        _resolver.Credentials = new BasicAWSCredentials("test-access-key-2", "test-secret-key-2");
        await catalog.ListAsync("dev", Region, Ct);
        Assert.Equal(0, fake1.Disposed);

        release.SetResult();
        await inflight;
        Assert.Equal(1, fake1.Disposed);
    }

    [Fact]
    public async Task DisposeDefersUntilInFlightCallFinishesAndIsIdempotent()
    {
        var (client, fake) = FakeDsql.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fake.List = _ => new ListClustersResponse { Clusters = [Summary(A)] };
        fake.GetTask = async r =>
        {
            started.TrySetResult();
            await release.Task;
            return new GetClusterResponse { Identifier = r.Identifier };
        };

        using var catalog = Catalog(client);
        var inflight = catalog.ListAsync("dev", Region, Ct);
        await started.Task;

        catalog.Dispose();
        catalog.Dispose();
        Assert.Equal(0, fake.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.ListAsync("dev", Region, Ct));

        release.SetResult();
        await inflight;
        Assert.Equal(1, fake.Disposed);
    }
}
