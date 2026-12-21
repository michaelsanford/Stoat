using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.Core.Tests.Schema;

public sealed class SchemaCatalogsTests : IDisposable
{
    private static readonly ConnectionProfile Dev =
        ConnectionProfile.CreateDefault(EnvironmentKind.Dev, "acme-dev", "ca-central-1", "kfabtwlpgqi2nnpfzrd7xmr4ma", "orders-dev");

    private readonly SchemaCatalogs _catalogs = new();

    public void Dispose() => _catalogs.Dispose();

    [Fact]
    public void The_same_connection_gets_the_same_catalog()
    {
        var a = _catalogs.Get(Dev);
        var b = _catalogs.Get(Dev with { Name = "renamed", Environment = EnvironmentKind.Staging });

        Assert.Same(a, b);
        Assert.Same(a, _catalogs.Find(Dev.Id));
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("region")]
    [InlineData("cluster")]
    [InlineData("role")]
    public void A_connection_pointed_elsewhere_gets_a_fresh_catalog(string change)
    {
        var old = _catalogs.Get(Dev);
        var retired = 0;
        _catalogs.Changed += (s, _) => retired += ReferenceEquals(s, old) ? 1 : 0;

        var edited = change switch
        {
            "profile" => Dev with { AwsProfile = "acme-other" },
            "region" => Dev with { Region = "us-east-1" },
            "cluster" => Dev with { ClusterId = "abcdefghijklmnopqrstuvwxyz" },
            _ => Dev with { RoleKind = DbRoleKind.Custom, CustomRole = "reader" },
        };
        var fresh = _catalogs.Get(edited);

        Assert.NotSame(old, fresh);
        Assert.Equal(1, retired);
        Assert.False(old.CanLoad);
    }

    [Theory]
    [InlineData("port")]
    [InlineData("database")]
    [InlineData("user")]
    public void A_local_connection_with_different_port_database_or_user_gets_a_fresh_catalog(string change)
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5432, "appdb", "postgres", "Local");
        var old = _catalogs.Get(local);
        var edited = change switch
        {
            "port" => local with { Port = 5433 },
            "database" => local with { Database = "otherdb" },
            _ => local with { Username = "reader" },
        };

        var fresh = _catalogs.Get(edited);
        Assert.NotSame(old, fresh);
    }

    [Fact]
    public void Peeking_with_a_stale_copy_never_replaces_the_live_catalog()
    {
        var edited = Dev with { RoleKind = DbRoleKind.Custom, CustomRole = "reader" };
        var live = _catalogs.Get(edited);

        Assert.Null(_catalogs.Peek(Dev));
        Assert.Null(_catalogs.Peek(null));
        Assert.Same(live, _catalogs.Find(Dev.Id));
        Assert.Same(live, _catalogs.Peek(edited with { Name = "renamed" }));
    }

    [Fact]
    public void Removing_a_connection_drops_its_catalog()
    {
        _catalogs.Get(Dev);

        _catalogs.Remove(Dev.Id);

        Assert.Null(_catalogs.Find(Dev.Id));
    }

    [Fact]
    public async Task A_retired_catalog_disposes_introspectors_attached_later_and_cancels_loads()
    {
        var old = _catalogs.Get(Dev);
        _catalogs.Remove(Dev.Id);
        var introspector = new NullIntrospector();

        old.Attach(introspector);

        await Task.Delay(1, TestContext.Current.CancellationToken);
        Assert.True(introspector.Disposed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old.GetSchemasAsync(TestContext.Current.CancellationToken));
    }

    private sealed class NullIntrospector : ISchemaIntrospector
    {
        public ConnectionProfile Connection => Dev;

        public bool Disposed { get; private set; }

        public Task<IReadOnlyList<SchemaSummary>> ListSchemasAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SchemaSummary>>([]);

        public Task<IReadOnlyList<TableSummary>> ListTablesAsync(string? schema, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TableSummary>>([]);

        public Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken) =>
            Task.FromResult(new SchemaDetail(schema, new Dictionary<string, TableDetail>()));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
