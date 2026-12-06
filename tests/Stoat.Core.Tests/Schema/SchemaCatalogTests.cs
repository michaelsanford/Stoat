using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.Core.Tests.Schema;

public sealed class SchemaCatalogTests : IAsyncDisposable
{
    private static readonly ConnectionProfile Connection =
        ConnectionProfile.CreateDefault(EnvironmentKind.Dev, "acme-dev", "ca-central-1", "kfabtwlpgqi2nnpfzrd7xmr4ma", "orders-dev");

    private readonly FakeIntrospector _introspector = new();
    private readonly SchemaCatalog _catalog = new(Connection);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _catalog.DisposeAsync();

    [Fact]
    public async Task Without_an_introspector_loads_fail_with_a_not_connected_error()
    {
        Assert.False(_catalog.CanLoad);
        var ex = await Assert.ThrowsAsync<IntrospectionException>(() => _catalog.GetSchemasAsync(Ct));
        Assert.Equal("Not connected to orders-dev.", ex.Message);
        Assert.Null(ex.SqlState);
    }

    [Fact]
    public async Task Items_load_once_and_then_come_from_the_cache()
    {
        _catalog.Attach(_introspector);

        var first = await _catalog.GetSchemasAsync(Ct);
        var second = await _catalog.GetSchemasAsync(Ct);
        await _catalog.GetTablesAsync("sales", Ct);
        await _catalog.GetTablesAsync("sales", Ct);
        await _catalog.GetSchemaDetailAsync("sales", Ct);

        Assert.Same(first, second);
        Assert.Equal(1, _introspector.Calls("schemas"));
        Assert.Equal(1, _introspector.Calls("tables:sales"));
        Assert.Equal(1, _introspector.Calls("detail:sales"));
        Assert.Equal(["orders", "customers"], _catalog.TablesOf("sales")!.Select(t => t.Name));
        Assert.Equal("uuid", _catalog.DetailOf("sales", "orders")!.Columns[0].DataType);
    }

    [Fact]
    public async Task Concurrent_requests_share_one_round_trip()
    {
        _catalog.Attach(_introspector);
        _introspector.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var a = _catalog.GetTablesAsync("sales", Ct);
        var b = _catalog.GetTablesAsync("sales", Ct);
        Assert.True(_catalog.IsLoading(SchemaCatalog.TablesKey("sales")));
        _introspector.Gate.SetResult();

        Assert.Same(await a, await b);
        Assert.Equal(1, _introspector.Calls("tables:sales"));
        Assert.False(_catalog.IsLoading(SchemaCatalog.TablesKey("sales")));
    }

    [Fact]
    public async Task A_caller_giving_up_does_not_cancel_the_load_for_others()
    {
        _catalog.Attach(_introspector);
        _introspector.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var impatient = new CancellationTokenSource();

        var gaveUp = _catalog.GetSchemasAsync(impatient.Token);
        var waits = _catalog.GetSchemasAsync(Ct);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gaveUp);

        _introspector.Gate.SetResult();
        Assert.Equal(2, (await waits).Count);
    }

    [Fact]
    public async Task Failures_are_not_cached_so_a_retry_runs_again()
    {
        _catalog.Attach(_introspector);
        _introspector.Failure = new IntrospectionException("42501", "permission denied for schema audit", "GRANT USAGE ON SCHEMA audit TO stoat_reader;", null);

        var ex = await Assert.ThrowsAsync<IntrospectionException>(() => _catalog.GetTablesAsync("audit", Ct));
        Assert.True(ex.IsPermissionDenied);
        Assert.Equal("42501 insufficient_privilege", ex.Code);
        Assert.Null(_catalog.TablesOf("audit"));
        Assert.False(_catalog.IsLoading(SchemaCatalog.TablesKey("audit")));

        _introspector.Failure = null;
        await _catalog.GetTablesAsync("audit", Ct);
        Assert.Equal(2, _introspector.Calls("tables:audit"));
    }

    [Fact]
    public async Task Loading_every_table_fills_each_schema_including_empty_ones()
    {
        _catalog.Attach(_introspector);
        await _catalog.GetSchemasAsync(Ct);

        await _catalog.LoadAllTablesAsync(Ct);

        Assert.Equal(["orders", "customers"], _catalog.TablesOf("sales")!.Select(t => t.Name));
        Assert.Empty(_catalog.TablesOf("public")!);
        Assert.Equal(1, _introspector.Calls("tables:*"));
    }

    [Fact]
    public async Task Refresh_reloads_what_is_cached_and_keeps_old_values_until_new_ones_arrive()
    {
        _catalog.Attach(_introspector);
        await _catalog.GetSchemasAsync(Ct);
        await _catalog.GetTablesAsync("sales", Ct);
        var before = _catalog.TablesOf("sales");

        _introspector.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _introspector.ExtraTable = "order_items";
        var refresh = _catalog.RefreshAsync(Ct);
        Assert.Same(before, _catalog.TablesOf("sales"));

        _introspector.Gate.SetResult();
        await refresh;
        Assert.Equal(["orders", "customers", "order_items"], _catalog.TablesOf("sales")!.Select(t => t.Name));
        Assert.Equal(2, _introspector.Calls("schemas"));
        Assert.Equal(0, _introspector.Calls("detail:sales"));
    }

    [Fact]
    public async Task Switching_introspector_keeps_the_cache_cancels_loads_and_disposes_the_old_one()
    {
        _catalog.Attach(_introspector);
        await _catalog.GetSchemasAsync(Ct);
        _introspector.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _catalog.GetTablesAsync("sales", Ct);

        var next = new FakeIntrospector();
        _catalog.Attach(next);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.NotNull(_catalog.Schemas);
        Assert.Null(_catalog.TablesOf("sales"));
        Assert.True(_introspector.Disposed);
        await _catalog.GetTablesAsync("sales", Ct);
        Assert.Equal(1, next.Calls("tables:sales"));
    }

    [Fact]
    public async Task Invalidate_drops_everything_and_raises_changed()
    {
        _catalog.Attach(_introspector);
        await _catalog.GetSchemasAsync(Ct);
        var raised = 0;
        _catalog.Changed += (_, _) => raised++;

        _catalog.Invalidate();

        Assert.Null(_catalog.Schemas);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task Invalidate_discards_in_flight_stale_load()
    {
        _introspector.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _introspector.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalog.Attach(_introspector);

        var staleLoad = _catalog.GetSchemasAsync(Ct);
        await _introspector.Entered.Task.WaitAsync(Ct);
        _catalog.Invalidate();
        _introspector.Gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staleLoad);
        Assert.Null(_catalog.Schemas);
    }

    [Fact]
    public async Task Load_all_tables_clears_tables_from_emptied_schema()
    {
        _catalog.Attach(_introspector);
        await _catalog.GetSchemasAsync(Ct);
        await _catalog.LoadAllTablesAsync(Ct);
        Assert.NotEmpty(_catalog.TablesOf("sales")!);

        _introspector.ReturnEmptySales = true;
        await _catalog.LoadAllTablesAsync(Ct);
        Assert.Empty(_catalog.TablesOf("sales")!);
    }

    private sealed class FakeIntrospector : ISchemaIntrospector
    {
        private readonly Dictionary<string, int> _calls = [];

        public ConnectionProfile Connection => SchemaCatalogTests.Connection;

        public TaskCompletionSource? Entered { get; set; }

        public TaskCompletionSource? Gate { get; set; }

        public Exception? Failure { get; set; }

        public string? ExtraTable { get; set; }

        public bool ReturnEmptySales { get; set; }

        public bool Disposed { get; private set; }

        public int Calls(string key)
        {
            lock (_calls)
            {
                return _calls.GetValueOrDefault(key);
            }
        }

        public async Task<IReadOnlyList<SchemaSummary>> ListSchemasAsync(CancellationToken cancellationToken)
        {
            await Enter("schemas", cancellationToken);
            return [new("public", 0, true), new("sales", 2, true)];
        }

        public async Task<IReadOnlyList<TableSummary>> ListTablesAsync(string? schema, CancellationToken cancellationToken)
        {
            await Enter("tables:" + (schema ?? "*"), cancellationToken);
            List<TableSummary> sales = [new("sales", "orders", TableKind.Table, 62410), new("sales", "customers", TableKind.Table, 18204)];
            if (ExtraTable is { } extra)
            {
                sales.Add(new("sales", extra, TableKind.Table, null));
            }

            return !ReturnEmptySales && schema is null or "sales" ? sales : [];
        }

        public async Task<SchemaDetail> GetSchemaDetailAsync(string schema, CancellationToken cancellationToken)
        {
            await Enter("detail:" + schema, cancellationToken);
            var orders = new TableDetail([new("id", 1, "uuid", false, true, false, null)], []);
            return new SchemaDetail(schema, new Dictionary<string, TableDetail>(StringComparer.Ordinal) { ["orders"] = orders });
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private async Task Enter(string key, CancellationToken cancellationToken)
        {
            lock (_calls)
            {
                _calls[key] = _calls.GetValueOrDefault(key) + 1;
            }

            Entered?.TrySetResult();

            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (Failure is { } failure)
            {
                throw failure;
            }
        }
    }
}
